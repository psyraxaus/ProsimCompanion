using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Monitoring;

/// <summary>
/// The cruise burn check (<see cref="FuelBurnCheckCore"/>): in the Cruise phase, every
/// stretch of at least twenty minutes between two stamped fuel-log fixes is compared with the
/// plan's burn between the same fixes and recorded as <c>fuel.burn-check</c> — always, so the
/// debrief can use it. With <see cref="InFlightMonitoringOptions.FuelBurnCheckEnabled"/> on,
/// two stretches in a row outside the tolerance make the FO say so, once per flight. Advisory
/// only. The timing shell is thin: <see cref="ProcessTick"/> takes its clock.
/// </summary>
public sealed class FuelBurnCheckMonitor : Core.Hosting.IStartupModule, IDisposable
{
    /// <summary>The event every judged window writes.</summary>
    public const string EventType = "fuel.burn-check";

    /// <summary>The speech tag and styling name of the advisory.</summary>
    public const string AdvisoryTag = "fuel.burn-check";

    /// <summary>Stretches outside the tolerance, one after the other, before the FO speaks.</summary>
    public const int WindowsBeforeAdvisory = 2;

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SpokenTtl = TimeSpan.FromSeconds(60);

    private readonly IOptionsMonitor<SopOptions> _sop;
    private readonly IFlightPhaseSource _flight;
    private readonly FuelLogStore _fuelLog;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FuelBurnCheckMonitor> _logger;
    private readonly ISimClock? _simClock;
    private readonly Persona.StyledSpeechService? _styledSpeech;
    private readonly IDataRefSubscription<double> _flow1;
    private readonly IDataRefSubscription<double> _flow2;
    private readonly object _gate = new();

    private Timer? _timer;
    private string _planName = "";
    private DateTimeOffset? _takeoffUtc;
    private DateTimeOffset? _cruiseSince;
    private int _nextFrom;
    private int _outsideRun;
    private bool _advised;

    public FuelBurnCheckMonitor(
        IOptionsMonitor<SopOptions> sop,
        IFlightPhaseSource flight,
        FuelLogStore fuelLog,
        IProsimDataRefs dataRefs,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<FuelBurnCheckMonitor> logger,
        ISimClock? simClock = null,
        Persona.StyledSpeechService? styledSpeech = null)
    {
        ArgumentNullException.ThrowIfNull(sop);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(fuelLog);
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _sop = sop;
        _flight = flight;
        _fuelLog = fuelLog;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _simClock = simClock;
        _styledSpeech = styledSpeech;
        _flow1 = dataRefs.Subscribe(ProsimDataRefNames.Engine1FuelFlowKgh);
        _flow2 = dataRefs.Subscribe(ProsimDataRefNames.Engine2FuelFlowKgh);
    }

    public void Start() => _timer = new Timer(_ => Tick(), null, Poll, Poll);

    public void Dispose()
    {
        _timer?.Dispose();
        _flow1.Dispose();
        _flow2.Dispose();
    }

    private void Tick()
    {
        try
        {
            // The flight clock: the fuel log's stamps are on it (simulated time when live).
            ProcessTick(_simClock?.UtcNowOrReal ?? DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fuel burn check tick failed");
        }
    }

    /// <summary>One evaluation on the flight clock. Returns the windows judged in this tick
    /// (none outside the Cruise phase), for tests.</summary>
    public IReadOnlyList<FuelBurnWindow> ProcessTick(DateTimeOffset nowUtc)
    {
        var judged = new List<FuelBurnWindow>();
        lock (_gate)
        {
            var log = _fuelLog.Snapshot();
            if (log.PlanKey != _planName || log.TakeoffUtc != _takeoffUtc)
            {
                // Another plan or another takeoff: another flight.
                _planName = log.PlanKey;
                _takeoffUtc = log.TakeoffUtc;
                _cruiseSince = null;
                _nextFrom = 0;
                _outsideRun = 0;
                _advised = false;
            }

            if (!_flight.IsLive || _flight.CurrentPhase != FlightPhase.Cruise)
            {
                // A window is cruise from end to end: a step back into the climb or the
                // start of the descent ends the run, the next cruise starts a new one.
                _cruiseSince = null;
                return judged;
            }

            if (_cruiseSince is not { } since)
            {
                _cruiseSince = nowUtc;
                _nextFrom = Math.Max(_nextFrom, (log.LastHandled?.Index ?? -1) + 1);
                return judged;
            }

            var options = _sop.CurrentValue.Monitoring;
            while (FuelBurnCheckCore.NextWindow(log, _nextFrom, since, options.FuelBurnTolerancePercent) is { } window)
            {
                _nextFrom = window.ToIndex;
                _outsideRun = window.Outside ? _outsideRun + 1 : 0;
                var speak = options.FuelBurnCheckEnabled && !_advised && _outsideRun >= WindowsBeforeAdvisory;
                Record(window, speak);
                judged.Add(window);
                if (speak)
                {
                    _advised = true;
                    _ = SpeakAsync(FuelBurnCheckCore.AdvisoryText(window));
                }
            }
        }

        return judged;
    }

    private void Record(FuelBurnWindow window, bool spoken)
    {
        _logger.LogInformation(
            "Fuel burn check {From}-{To}: {Measured:F0} kg/h against {Planned:F0} planned ({Deviation:+0.0;-0.0;0}%), {Outcome}",
            window.FromFix, window.ToFix, window.MeasuredKgh, window.PlannedKgh, window.DeviationPercent,
            window.Outside ? "outside" : "within");
        _eventLog.Record(EventType, new
        {
            outcome = window.Outside ? "outside" : "within",
            measuredKgh = window.MeasuredKgh,
            plannedKgh = window.PlannedKgh,
            deviationPercent = window.DeviationPercent,
            ff1 = Flow(_flow1),
            ff2 = Flow(_flow2),
            fixes = $"{window.FromFix}-{window.ToFix}",
            minutes = window.Minutes,
            consecutiveOutside = _outsideRun,
            spoken,
        });
    }

    private static double? Flow(IDataRefSubscription<double> flow)
        => flow.RawValue is null || flow.IsStale ? null : Math.Round(flow.Value);

    private async Task SpeakAsync(string text)
    {
        try
        {
            var spoken = text;
            if (_styledSpeech is not null)
            {
                // The styling path checks every number of the line against this text.
                spoken = await _styledSpeech
                    .StyleAsync(text, Persona.PersonaStyleCategory.Advisory, AdvisoryTag)
                    .ConfigureAwait(false);
            }

            await _arbiter.EnqueueAsync(new SpeechRequest(spoken, SpeechPriority.Normal, SpokenTtl, Tag: AdvisoryTag))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fuel burn advisory could not be spoken");
        }
    }
}
