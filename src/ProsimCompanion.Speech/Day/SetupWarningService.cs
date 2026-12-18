using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Day;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Day;

/// <summary>
/// The two set-up warnings (2026-12-19, option <c>prosim.warnMissingSetup</c>, off by
/// default): no SimBrief pilot ID in ProSim, and no duty day open. It writes the flags the
/// web banner shows, says the pilot-ID line once when a plan is in the MCDU with no OFP, and
/// raises the "Shall I start the duty day?" question once. The rules are in
/// <see cref="SetupWarningCore"/>; this is the timer and the wiring.
/// </summary>
/// <summary>Starts the duty day for an accepted "Shall I start the duty day?" offer. A seam
/// so the set-up warning service does not need the whole duty-day service in a test.</summary>
public interface IDutyDayStarter
{
    /// <summary>True when a day was started; false when one is already open.</summary>
    bool StartFromOffer();
}

public sealed class SetupWarningService : Core.Hosting.IStartupModule, IDisposable
{
    public const string NoPilotIdLine =
        "Captain, ProSim has no SimBrief pilot ID, so I cannot load the flight plan from SimBrief. Set it in the ProSim EFB.";

    public const string NoPilotIdTag = "fo.noSimbriefId";
    public const string EventName = "setup.warning";

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);

    private readonly IDataRefSubscription<string?> _pilotId;
    private readonly ConnectionStatusStore _connections;
    private readonly FmsPlanWatcher _fms;
    private readonly OfpStore _ofp;
    private readonly GroundOpsSignals _signals;
    private readonly DayStatusStore _day;
    private readonly AfterDutyQuiet? _afterDuty;
    private readonly IOptionsMonitor<ProsimOptions> _options;
    private readonly SetupWarningStore _store;
    private readonly StartDutyOfferStore _offer;
    private readonly IDutyDayStarter _startDay;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SetupWarningService> _logger;
    private readonly SetupWarningCore _core = new();
    private readonly object _gate = new();
    private Timer? _timer;
    private int _ticking;

    /// <param name="startDay">Starts the duty day for an accepted offer.</param>
    public SetupWarningService(
        IProsimDataRefs dataRefs,
        ConnectionStatusStore connections,
        FmsPlanWatcher fms,
        OfpStore ofp,
        GroundOpsSignals signals,
        DayStatusStore day,
        IOptionsMonitor<ProsimOptions> options,
        SetupWarningStore store,
        StartDutyOfferStore offer,
        IDutyDayStarter startDay,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<SetupWarningService> logger,
        AfterDutyQuiet? afterDuty = null)
    {
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(fms);
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(day);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(startDay);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _pilotId = dataRefs.Subscribe(ProsimDataRefNames.EfbSimbriefId);
        _connections = connections;
        _fms = fms;
        _ofp = ofp;
        _signals = signals;
        _day = day;
        _afterDuty = afterDuty;
        _options = options;
        _store = store;
        _offer = offer;
        _startDay = startDay;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _offer.Answered += OnOfferAnswered;
    }

    public void Start() => _timer = new Timer(_ => TimerTick(), null, TickInterval, TickInterval);

    public void Dispose()
    {
        _timer?.Dispose();
        _offer.Answered -= OnOfferAnswered;
        _pilotId.Dispose();
    }

    private void TimerTick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            ProcessTick(DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            // A timer thread: anything that escapes terminates the process.
            _logger.LogWarning(ex, "Set-up warning tick failed");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    /// <summary>One evaluation. Exposed for tests.</summary>
    public void ProcessTick(DateTimeOffset nowUtc)
    {
        var inputs = new SetupWarningInputs(
            Enabled: _options.CurrentValue.WarnMissingSetup,
            ProsimConnected: _connections.Snapshot().Any(c => c.Key == Subsystems.Prosim && c.Value == ConnectionState.Connected),
            PilotId: _pilotId.Value,
            FmsPlanPresent: FmsPlanRules.IsPlanPresent(_fms.Origin, _fms.Destination),
            OfpLoaded: _ofp.Current is not null,
            BoardingUnderway: _signals.BoardingUnderway,
            DayOpen: _day.Snapshot().View?.Active == true,
            AfterDutyQuiet: _afterDuty?.IsQuiet == true);

        SetupWarningResult result;
        SetupWarningsSnapshot before;
        lock (_gate)
        {
            before = _store.Snapshot();
            result = _core.ProcessTick(inputs, nowUtc);
            _store.Update(_ => result.Flags);
        }

        if (result.Flags.NoSimbriefPilotId != before.NoSimbriefPilotId)
        {
            Report("noSimbriefPilotId", result.Flags.NoSimbriefPilotId, inputs);
        }

        if (result.Flags.NoDutyDay != before.NoDutyDay)
        {
            Report("noDutyDay", result.Flags.NoDutyDay, inputs);
        }

        if (result.SpeakNoPilotId)
        {
            _eventLog.Record(EventName, new { kind = "noSimbriefPilotId", active = true, spoken = true, fmsPlan = true, ofpLoaded = false });
            _ = _arbiter.EnqueueAsync(new SpeechRequest(NoPilotIdLine, SpeechPriority.Normal, Ttl: TimeSpan.FromMinutes(2), Tag: NoPilotIdTag));
        }

        if (result.OfferDutyDay)
        {
            var asked = _offer.Ask(StartDutyPhrases.Prompt);
            _eventLog.Record(EventName, new { kind = "noDutyDay", active = true, offered = asked, ofpLoaded = inputs.OfpLoaded, boarding = inputs.BoardingUnderway });
        }
    }

    private void Report(string kind, bool active, SetupWarningInputs inputs)
    {
        _eventLog.Record(EventName, new { kind, active, ofpLoaded = inputs.OfpLoaded, boarding = inputs.BoardingUnderway, fmsPlan = inputs.FmsPlanPresent });
        if (active)
        {
            _logger.LogWarning("Set-up warning {Kind}: active (OFP loaded {OfpLoaded}, MCDU plan {FmsPlan}, boarding {Boarding})",
                kind, inputs.OfpLoaded, inputs.FmsPlanPresent, inputs.BoardingUnderway);
        }
        else
        {
            _logger.LogInformation("Set-up warning {Kind}: cleared", kind);
        }
    }

    private void OnOfferAnswered(object? sender, (bool Accepted, string Source) answer)
    {
        if (!answer.Accepted)
        {
            return;
        }

        try
        {
            var started = _startDay.StartFromOffer();
            _eventLog.Record(EventName, new { kind = "noDutyDay", active = !started, dayStarted = started, source = answer.Source });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Start of the duty day from the offer failed");
        }
    }
}
