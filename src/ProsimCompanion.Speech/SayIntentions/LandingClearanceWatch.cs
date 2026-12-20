using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>Reads "cleared to land" and "go around" out of an ATC line. Pure.</summary>
public static partial class LandingClearanceLine
{
    [GeneratedRegex(@"\bcleared\s+(?:to\s+)?land\b|\bcleared\s+(?:for\s+)?(?:the\s+)?(?:touch[- ]and[- ]go|low\s+approach|option)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Clearance();

    // "Expect late landing clearance", "not cleared to land", "landing clearance cancelled",
    // "unable to clear you to land" are not the clearance.
    [GeneratedRegex(@"\b(?:expect|not|cancel|cancelled|canceled|unable|negative)\b[^.]*\bland(?:ing)?\b|\bland(?:ing)?\b[^.]*\b(?:cancelled|canceled)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotYet();

    [GeneratedRegex(@"\bgo[- ]?around\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoAroundWords();

    /// <summary>True when ATC cleared us to land (or for a touch-and-go, a low approach, the option).</summary>
    public static bool IsClearedToLand(string? atcText)
        => !string.IsNullOrWhiteSpace(atcText) && Clearance().IsMatch(atcText) && !NotYet().IsMatch(atcText)
            && !GoAroundWords().IsMatch(atcText);

    /// <summary>True when ATC told us to go around: the landing clearance is gone.</summary>
    public static bool IsGoAround(string? atcText)
        => !string.IsNullOrWhiteSpace(atcText) && GoAroundWords().IsMatch(atcText);
}

/// <summary>
/// "The crew is busy with the landing" (rc.21, DC; flight of 2026-12-19: "Destination ATIS
/// now information Juliet." on short final). Two facts, each enough: ATC gave the landing
/// clearance (the ATC text of SayIntentions, held until the landing, a go-around or the next
/// flight), or the aircraft is below 1,000 ft radio height in the descent or on the approach.
/// A notice that is not worth a word then (the ATIS letter) asks <see cref="QuietReason"/>
/// and is dropped, not held: after the landing it is of no use. Without the frequency
/// monitor only the height counts.
/// </summary>
public sealed class LandingClearanceWatch : Core.Hosting.IStartupModule, IDisposable
{
    /// <summary>Below this radio height on the approach the notice is not spoken.</summary>
    public const double QuietBelowFt = 1000;

    public const string ReasonClearance = "landing-clearance";
    public const string ReasonHeight = "below-1000ft";

    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<LandingClearanceWatch> _logger;
    private readonly IFlightPhaseSource? _phase;
    private readonly IFlightDataSource? _flightData;
    private readonly GroundOpsSignals? _signals;
    private readonly SayIntentionsFrequencyMonitor? _monitor;
    private readonly object _gate = new();
    private bool _cleared;

    public LandingClearanceWatch(
        JsonlEventLog eventLog,
        ILogger<LandingClearanceWatch> logger,
        IFlightPhaseSource? phase = null,
        IFlightDataSource? flightData = null,
        GroundOpsSignals? signals = null,
        SayIntentionsFrequencyMonitor? monitor = null)
    {
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _eventLog = eventLog;
        _logger = logger;
        _phase = phase;
        _flightData = flightData;
        _signals = signals;
        _monitor = monitor;
    }

    public void Start()
    {
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved += OnAtcTransmission;
        }

        if (_signals is not null)
        {
            _signals.FlightCycleReset += OnFlightCycleReset;
        }
    }

    public void Dispose()
    {
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved -= OnAtcTransmission;
        }

        if (_signals is not null)
        {
            _signals.FlightCycleReset -= OnFlightCycleReset;
        }
    }

    /// <summary>True from the landing clearance until the flight phase shows that it is used
    /// up or gone: any phase other than descent, approach and landing roll-out (a go-around
    /// climbs; after the roll-out the aircraft taxies).</summary>
    public bool Cleared
    {
        get
        {
            lock (_gate)
            {
                if (_cleared && !HoldsIn(_phase?.CurrentPhase ?? FlightPhase.Unknown))
                {
                    _cleared = false;
                }

                return _cleared;
            }
        }
    }

    /// <summary>Why a notice is not spoken now (<see cref="ReasonClearance"/> or
    /// <see cref="ReasonHeight"/>); null when the crew has time for it.</summary>
    public string? QuietReason()
    {
        if (Cleared)
        {
            return ReasonClearance;
        }

        var phase = _phase?.CurrentPhase ?? FlightPhase.Unknown;
        var data = _flightData?.Sample();
        return data is { IsValid: true, OnGround: false } && data.RadioAltitudeFt < QuietBelowFt
            && phase is FlightPhase.Descent or FlightPhase.Approach or FlightPhase.Unknown
            ? ReasonHeight
            : null;
    }

    /// <summary>One ATC line for this aircraft. Returns true when it changed the state.</summary>
    public bool Observe(string? atcText)
    {
        if (LandingClearanceLine.IsGoAround(atcText))
        {
            return Set(false, "go-around");
        }

        if (!LandingClearanceLine.IsClearedToLand(atcText))
        {
            return false;
        }

        // "Cleared to land" in a phase where no landing follows is not ours to hold.
        var phase = _phase?.CurrentPhase ?? FlightPhase.Unknown;
        return HoldsIn(phase) && Set(true, "atc");
    }

    private static bool HoldsIn(FlightPhase phase)
        => phase is FlightPhase.Descent or FlightPhase.Approach or FlightPhase.LandingRollout or FlightPhase.Unknown;

    private bool Set(bool cleared, string why)
    {
        lock (_gate)
        {
            if (_cleared == cleared)
            {
                return false;
            }

            _cleared = cleared;
        }

        _logger.LogInformation("Landing clearance {State} ({Why})", cleared ? "received" : "gone", why);
        _eventLog.Record("atc.landing-clearance", new
        {
            cleared,
            reason = why,
            phase = (_phase?.CurrentPhase ?? FlightPhase.Unknown).ToString(),
        });
        return true;
    }

    private void OnFlightCycleReset(FlightCycleResetKind _)
    {
        lock (_gate)
        {
            _cleared = false;
        }
    }

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission transmission)
    {
        try
        {
            Observe(transmission.Text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Landing clearance watch failed");
        }
    }
}
