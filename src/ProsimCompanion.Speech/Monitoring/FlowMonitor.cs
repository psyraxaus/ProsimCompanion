using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Monitoring;

/// <summary>
/// Silent-flow anomaly advisories (Prosim2FO semantics): each check watches one "somebody
/// forgot something" condition and speaks it through the arbiter ONCE on the tick it becomes
/// true (edge-triggered), then stays quiet until it resolves; a per-key rate limit stops nags,
/// stamped on SPEAK (not attempt — deliberately different from the callouts placards).
/// Weather extras: icing-conditions advisory, anti-ice-left-on with a sustain dwell so brief
/// warm layers don't trigger it, and a phase-aware ISA-deviation note (once per flight:
/// high climb or cruise, whichever comes first — issue #73; re-armed on the ground only since
/// 2026-12-10). Advisory only — never commands. Active/rate-limit state deliberately persists
/// across phase changes and flights (predecessor behavior; no PhaseChanged subscription). The persona styling layer is
/// not ported yet — the deterministic texts speak directly (they were the fallback anyway).
/// <see cref="ProcessSample"/> takes its clock as a parameter so tests can step rate-limit and
/// dwell windows deterministically.
/// </summary>
public sealed class FlowMonitor : Core.Hosting.IStartupModule, IDisposable, IFlowAdvisoryDecline, IChecklistLineCaution
{
    /// <summary>How long an acknowledged advisory's condition must stay clear before the
    /// advisory may speak again (EGLL→EFHK on rc.13, 2026-12-10: the icing condition went
    /// away for one second and the advisory came back).</summary>
    internal const long AcknowledgedRearmMs = 30_000;

    private const double AdvisoryTtlSec = 10.0;
    private const int PollMs = 1000;

    /// <summary>Altitude (ft) above which a climb ISA note is worth making — below ~FL150 the
    /// deviation is dominated by low-level thermal noise, not the upper-air airmass.</summary>
    private const double IsaClimbMinAltFt = 15_000;

    private readonly IOptionsMonitor<SopOptions> _sop;
    private readonly IOptionsMonitor<SpeechOptions> _speech;
    private readonly ISpeechArbiter _arbiter;
    private readonly IFlightDataSource _source;
    private readonly IFlightPhaseSource _flight;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FlowMonitor> _logger;
    private readonly Persona.StyledSpeechService? _styledSpeech;
    private readonly object _lock = new();

    private readonly HashSet<string> _active = [];
    private readonly Dictionary<string, long> _lastSpoken = [];
    private readonly Dictionary<string, long> _sustainedSince = [];
    private bool _isaAnnouncedThisFlight;

    // The captain's answer to an advisory (2026-12-10): the last advisory spoken and when
    // (wall clock — the answer window is real time, not the sample clock), the advisories that
    // were answered, and since when each answered advisory's condition has been clear.
    private readonly TimeProvider _time;
    private (string Id, DateTimeOffset At)? _lastAdvisory;
    private readonly HashSet<string> _acknowledged = [];
    private bool _icingRemindedThisDeparture;
    private readonly Dictionary<string, long> _clearSince = [];

    private Timer? _timer;
    private int _ticking;

    public FlowMonitor(
        IOptionsMonitor<SopOptions> sop,
        IOptionsMonitor<SpeechOptions> speech,
        ISpeechArbiter arbiter,
        IFlightDataSource source,
        IFlightPhaseSource flight,
        JsonlEventLog eventLog,
        ILogger<FlowMonitor> logger,
        Persona.StyledSpeechService? styledSpeech = null,
        TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        ArgumentNullException.ThrowIfNull(sop);
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _styledSpeech = styledSpeech;
        _sop = sop;
        _speech = speech;
        _arbiter = arbiter;
        _source = source;
        _flight = flight;
        _eventLog = eventLog;
        _logger = logger;
    }

    public void Start() => _timer = new Timer(_ => Tick(), null, PollMs, PollMs);

    public void Dispose() => _timer?.Dispose();

    /// <summary>One evaluation pass — public with an explicit clock for deterministic tests;
    /// the timer supplies <see cref="Environment.TickCount64"/>.</summary>
    public void ProcessSample(FlightDataSnapshot s, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(s);

        // Flight-live gate (issue #114): ProSim pushes plausible data with no MSFS session.
        if (!s.IsValid || !_flight.IsLive)
        {
            return;
        }

        lock (_lock)
        {
            var sop = _sop.CurrentValue;
            var fm = sop.FlowMonitor;
            if (!fm.Enabled)
            {
                return;
            }

            double ceiling = _speech.CurrentValue.SterileCockpitCeilingFt;
            var rateLimitMs = (long)(fm.RateLimitSeconds * 1000);
            var phase = _flight.CurrentPhase;

            var climbing = phase is FlightPhase.InitialClimb or FlightPhase.Climb;
            var descending = phase is FlightPhase.Descent or FlightPhase.Approach;
            var airborne = phase is FlightPhase.InitialClimb or FlightPhase.Climb
                or FlightPhase.Cruise or FlightPhase.Descent or FlightPhase.Approach;

            Check("landingLightsOn", fm.LandingLightsAboveCeiling, rateLimitMs, nowMs, s,
                c => climbing && c.AltitudeFt > ceiling && c.AnyLandingLightOn);

            Check("landingLightsOff", fm.LandingLightsBelowCeiling, rateLimitMs, nowMs, s,
                c => descending && c.AltitudeFt < ceiling && !c.AnyLandingLightOn);

            Check("flapsNotRetracted", fm.FlapsNotRetracted, rateLimitMs, nowMs, s,
                c => climbing && c.AltitudeAglFt > fm.FlapsCleanAboveAglFt && c.FlapHandle > 0);

            Check("gearStillDown", fm.GearStillDown, rateLimitMs, nowMs, s,
                c => climbing && c.AltitudeAglFt > fm.GearUpAboveAglFt && c.GearDown);

            // Deliberately no phase/ground gate (predecessor parity).
            Check("parkingBrakeWithThrust", fm.ParkingBrakeWithThrust, rateLimitMs, nowMs, s,
                c => c.ParkBrakeSet && c.AverageN1Percent > 50);

            // Note: != On means Auto also triggers — masked by the disabled default.
            Check("seatbeltSignsOff", fm.SeatbeltSignsOff, rateLimitMs, nowMs, s,
                c => airborne && c.AltitudeFt < ceiling && c.SeatbeltSignsMode != 1);

            // Raw running booleans on purpose: a spooling engine counts as running.
            Check("beaconOffEngineRunning", fm.BeaconOffEngineRunning, rateLimitMs, nowMs, s,
                c => !airborne && !c.BeaconOn && c.AnyEngineRunningRaw);

            Check("spoilersNotArmed", fm.SpoilersNotArmed, rateLimitMs, nowMs, s,
                c => _flight.CurrentPhase == FlightPhase.Approach && c.GearDown && !c.SpeedbrakeArmed);

            Check("transponderNotSet", fm.TransponderNotSet, rateLimitMs, nowMs, s,
                c => _flight.CurrentPhase is FlightPhase.TakeoffRoll or FlightPhase.InitialClimb
                    && c.XpdrMode != 2);

            RunWeatherChecks(sop.Weather, rateLimitMs, nowMs, s, phase, airborne);
        }
    }

    private void RunWeatherChecks(
        SopWeatherOptions w, long rateLimitMs, long nowMs, FlightDataSnapshot s,
        FlightPhase phase, bool airborne)
    {
        // ONE ISA note per FLIGHT (issue #73: a step climb between cruise segments never
        // re-announced). Only a ground phase re-arms it. Until 2026-12-10 every exit from
        // climb/cruise did, and EGLL→EFHK on rc.13 heard the note three times: at the top of
        // climb, after a false Descent in turbulence, and after a level-off at FL280 in the
        // descent. Unknown (a restart in flight, the session not classified yet) is not the
        // ground. Runs even while the weather block is disabled.
        if (phase != FlightPhase.Unknown && !phase.IsAirborne())
        {
            _isaAnnouncedThisFlight = false;
        }

        if (!w.Enabled)
        {
            return;
        }

        var operating = airborne || phase is FlightPhase.TaxiOut or FlightPhase.TakeoffRoll;

        // Icing checks the ENGINE switches only; "anti-ice left on" includes wing — the
        // asymmetry is deliberate (the icing advisory is about engine anti-ice).
        Check("icingConditions", w.IcingConditions, rateLimitMs, nowMs, s,
            c => operating && IcingWithEngineAntiIceOff(w, c));

        // The reminder before takeoff is once per departure: armed again when the advisory
        // is no longer open (anti-ice on, out of the conditions, or after the flight).
        if (!_active.Contains("icingConditions"))
        {
            _icingRemindedThisDeparture = false;
        }

        var rawLeftOn = airborne && AnyAntiIceOn(s) && s.TatC > w.AntiIceClearC;
        var dwellMet = Dwell("antiIceLeftOn", rawLeftOn, w.AntiIceDwellSeconds, nowMs);
        // dwellMet is frozen in the lambda; the live re-check covers anti-ice + TAT only.
        Check("antiIceLeftOn", w.AntiIceLeftOn, rateLimitMs, nowMs, s,
            c => dwellMet && AnyAntiIceOn(c) && c.TatC > w.AntiIceClearC);

        // ISA bypasses Check(): no edge state, no rate limit, its own once-per-flight latch.
        // Eligible in cruise, or in the high climb (above the thermal-noise floor) so the
        // "expect reduced climb performance" note arrives while it is still actionable.
        var isaEligible = phase == FlightPhase.Cruise
            || (phase == FlightPhase.Climb && s.AltitudeFt >= IsaClimbMinAltFt);
        if (isaEligible && w.IsaDeviation.Enabled && !_isaAnnouncedThisFlight)
        {
            var deviation = s.OatC - IsaTempC(s.AltitudeFt);
            if (Math.Abs(deviation) >= w.IsaDeviationThresholdC)
            {
                _isaAnnouncedThisFlight = true;
                var text = IsaAdvisoryText((int)Math.Round(deviation), phase);
                var priority = ParsePriority(w.IsaDeviation.Priority);
                _eventLog.Record("flow.advisory", new
                {
                    id = "isaDeviation",
                    text,
                    priority = priority.ToString().ToLowerInvariant(),
                    spoken = true,
                });
                _lastAdvisory = ("isaDeviation", _time.GetUtcNow());
                _ = StyleAndEnqueueAsync(
                    "isaDeviation", text, priority,
                    () => _flight.CurrentPhase is FlightPhase.Climb or FlightPhase.Cruise);
            }
        }
    }

    /// <summary>Edge-triggered advisory: speaks on false→true (rate-limited per key, stamp on
    /// speak), clears on true→false. A throwing condition skips the check with state
    /// unchanged; a rate-limited edge still marks the advisory active so it won't retry until
    /// it resolves and re-triggers.</summary>
    private void Check(
        string checkId, FlowCheckSetting fc, long rateLimitMs, long nowMs,
        FlightDataSnapshot s, Func<FlightDataSnapshot, bool> condition)
    {
        if (!fc.Enabled || string.IsNullOrWhiteSpace(fc.Text))
        {
            return;
        }

        bool now;
        try
        {
            now = condition(s);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Flow check {Key} threw", checkId);
            return;
        }

        // Live() closes over the CONDITION, not the pass's snapshot — the arbiter re-checks
        // current state at dequeue (the source memoises, so this is cheap).
        bool Live() => condition(_source.Sample());

        var wasActive = _active.Contains(checkId);

        // An advisory the captain answered stays quiet until its condition has been clear for
        // AcknowledgedRearmMs: no second advisory when the condition flickers.
        if (_acknowledged.Contains(checkId))
        {
            if (now)
            {
                _clearSince.Remove(checkId);
                _active.Add(checkId);
                return;
            }

            if (wasActive)
            {
                _active.Remove(checkId);
                _eventLog.Record("flow.resolved", new { id = checkId });
            }

            if (!_clearSince.TryGetValue(checkId, out var clearSince))
            {
                _clearSince[checkId] = nowMs;
            }
            else if (nowMs - clearSince >= AcknowledgedRearmMs)
            {
                _acknowledged.Remove(checkId);
                _clearSince.Remove(checkId);
            }

            return;
        }

        if (now && !wasActive)
        {
            _active.Add(checkId);
            if (!_lastSpoken.TryGetValue(checkId, out var last) || nowMs - last >= rateLimitMs)
            {
                _lastSpoken[checkId] = nowMs;
                var priority = ParsePriority(fc.Priority);
                _logger.LogInformation("Flow advisory: {Key} \"{Text}\" ({Priority})", checkId, fc.Text, priority);
                _eventLog.Record("flow.advisory", new
                {
                    id = checkId,
                    text = fc.Text,
                    priority = priority.ToString().ToLowerInvariant(),
                    spoken = true,
                });
                _lastAdvisory = (checkId, _time.GetUtcNow());
                _ = StyleAndEnqueueAsync(checkId, fc.Text, priority, Live);
            }
            else
            {
                _logger.LogDebug("Flow advisory {Key} suppressed (rate-limited)", checkId);
                _eventLog.Record("flow.advisory", new { id = checkId, text = fc.Text, spoken = false, reason = "rate-limited" });
            }
        }
        else if (!now && wasActive)
        {
            _active.Remove(checkId);
            _eventLog.Record("flow.resolved", new { id = checkId });
        }
    }

    /// <summary>The captain's decline or acknowledgement of the advisory spoken last ("no
    /// anti-ice", "negative", "noted"): inside <see cref="AdvisoryDecline.AnswerWindow"/> the
    /// FO says "Copied." and the advisory stays quiet until its condition has cleared (for
    /// <see cref="AcknowledgedRearmMs"/>) and come back. One answer per advisory.</summary>
    public string? PendingAdvisory
    {
        get
        {
            lock (_lock)
            {
                return _lastAdvisory is { } last && _time.GetUtcNow() - last.At <= AdvisoryDecline.AnswerWindow
                    ? last.Id
                    : null;
            }
        }
    }

    private static readonly string[] AntiIceSubject = ["engine anti ice", "wing anti ice", "anti ice", "anti icing", "antiice", "ice"];

    /// <summary>What a decline of each advisory may name after its "no" ("no anti ice", "no
    /// landing lights") — one entry per advisory id of <see cref="ProcessSample"/>. An
    /// advisory with no entry (the ISA note) takes a plain refusal only. Normalized words.</summary>
    private static readonly Dictionary<string, string[]> DeclineSubjectWords = new(StringComparer.Ordinal)
    {
        ["landingLightsOn"] = ["landing lights", "lights"],
        ["landingLightsOff"] = ["landing lights", "lights"],
        ["flapsNotRetracted"] = ["flaps"],
        ["gearStillDown"] = ["landing gear", "gear"],
        ["parkingBrakeWithThrust"] = ["parking brake", "brake"],
        ["seatbeltSignsOff"] = ["seat belt signs", "seatbelt signs", "seat belts", "seatbelts", "signs"],
        ["beaconOffEngineRunning"] = ["beacon"],
        ["spoilersNotArmed"] = ["ground spoilers", "spoilers"],
        ["transponderNotSet"] = ["transponder", "squawk"],
        ["icingConditions"] = AntiIceSubject,
        ["antiIceLeftOn"] = AntiIceSubject,
        ["isaDeviation"] = [],
    };

    /// <summary>The subject words of advisory <paramref name="id"/>; none for an unknown id.</summary>
    internal static IReadOnlyList<string> DeclineSubjects(string? id)
        => id is not null && DeclineSubjectWords.TryGetValue(id, out var words) ? words : [];

    public bool TryAcknowledge(string heard)
    {
        string id;
        lock (_lock)
        {
            if (_lastAdvisory is not { } last || _time.GetUtcNow() - last.At > AdvisoryDecline.AnswerWindow)
            {
                return false;
            }

            id = last.Id;
            _lastAdvisory = null;
            _acknowledged.Add(id);
            _clearSince.Remove(id);
        }

        _logger.LogInformation("Flow advisory {Id} acknowledged by the captain", id);
        _eventLog.Record("flow.acknowledged", new { id, heard });
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            "Copied.", SpeechPriority.Normal, TimeSpan.FromSeconds(AdvisoryTtlSec), Tag: "flow.acknowledged"));
        return true;
    }

    /// <summary>Persona restyle (Advisory category) then enqueue. Without the styling service
    /// — or with persona off — the deterministic text speaks unchanged; the restyle is bounded
    /// by the persona timeout and the TTL/validity still gate at dequeue, so a slow LLM only
    /// delays the advisory, never wedges it.</summary>
    private async Task StyleAndEnqueueAsync(string checkId, string text, SpeechPriority priority, Func<bool> live)
    {
        var spoken = text;
        if (_styledSpeech is not null)
        {
            spoken = await _styledSpeech
                .StyleAsync(text, Persona.PersonaStyleCategory.Advisory, checkId)
                .ConfigureAwait(false);
        }

        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            spoken, priority, TimeSpan.FromSeconds(AdvisoryTtlSec), live, Tag: checkId));
    }

    /// <summary>True once <paramref name="now"/> has held for the dwell window. Never
    /// satisfied on the first true observation; any false tick restarts the clock.</summary>
    private bool Dwell(string checkId, bool now, double dwellSec, long nowMs)
    {
        if (!now)
        {
            _sustainedSince.Remove(checkId);
            return false;
        }

        if (!_sustainedSince.TryGetValue(checkId, out var since))
        {
            _sustainedSince[checkId] = nowMs;
            return false;
        }

        return nowMs - since >= (long)(dwellSec * 1000);
    }

    /// <summary>The icing advisory's own condition without its phase gate: cold enough,
    /// visible moisture (when required), both engine anti-ice switches off.</summary>
    private static bool IcingWithEngineAntiIceOff(SopWeatherOptions w, FlightDataSnapshot c)
        => c.TatC <= w.IcingTatMaxC
            && (!w.RequireVisibleMoisture || c.InCloud || c.VisibilityM <= w.MoistureVisibilityM)
            && !(c.EngineAntiIce1On || c.EngineAntiIce2On);

    /// <summary>The reminder at the line-up.</summary>
    public const string IcingBeforeTakeoffText = "Icing conditions, engine anti-ice is off.";

    /// <summary>The note on an answered "Anti Ice" checklist line.</summary>
    public const string EngineAntiIceOffText = "Engine anti-ice is off.";

    /// <summary>The <c>system</c> tag of the checklist lines the note belongs to.</summary>
    internal const string AntiIceSystem = "anti-ice";

    private bool IcingReminderOn(out SopWeatherOptions weather)
    {
        var sop = _sop.CurrentValue;
        weather = sop.Weather;
        return sop.FlowMonitor.Enabled && weather.Enabled && weather.IcingBeforeTakeoff && _flight.IsLive;
    }

    /// <summary>The icing advisory once more, at the line-up (EFHK 2026-12-11 on rc.15: the
    /// advisory of the taxi start was never raised again; engine anti-ice stayed off through
    /// the takeoff clearance and the takeoff roll). Called when ATC lines us up or clears us
    /// for takeoff, and when the line-up checklist starts. Speaks only when
    /// <c>sop.weather.icingBeforeTakeoff</c> is on, in the taxi out, with the advisory still
    /// open and not declined by the captain, and the condition still true on a fresh sample -
    /// and once per departure. True when the reminder was spoken.</summary>
    public bool RaiseIcingBeforeTakeoff(string trigger)
    {
        if (!IcingReminderOn(out var w) || _flight.CurrentPhase != FlightPhase.TaxiOut)
        {
            return false;
        }

        var s = _source.Sample();
        if (!s.IsValid || !IcingWithEngineAntiIceOff(w, s))
        {
            return false;
        }

        lock (_lock)
        {
            if (_icingRemindedThisDeparture
                || !_active.Contains("icingConditions")
                || _acknowledged.Contains("icingConditions"))
            {
                return false;
            }

            _icingRemindedThisDeparture = true;

            // A "negative" or "no anti-ice" now answers the icing advisory itself.
            _lastAdvisory = ("icingConditions", _time.GetUtcNow());
        }

        _logger.LogInformation("Flow advisory: icingBeforeTakeoff \"{Text}\" ({Trigger})", IcingBeforeTakeoffText, trigger);
        _eventLog.Record("flow.advisory", new
        {
            id = "icingBeforeTakeoff",
            text = IcingBeforeTakeoffText,
            priority = "high",
            spoken = true,
            trigger,
        });
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            IcingBeforeTakeoffText, SpeechPriority.High, TimeSpan.FromSeconds(AdvisoryTtlSec),
            () => IcingWithEngineAntiIceOff(w, _source.Sample()), Tag: "icingBeforeTakeoff"));
        return true;
    }

    /// <inheritdoc />
    /// <remarks>The After Start checklist runs before the taxi, and the advisory itself only
    /// begins with the taxi - so this asks the advisory's CONDITION (cold, visible moisture,
    /// both engine switches off), on the ground or in the air, not whether the advisory has
    /// been spoken yet.</remarks>
    public string? CautionFor(string? system)
    {
        if (!string.Equals(system, AntiIceSystem, StringComparison.OrdinalIgnoreCase) || !IcingReminderOn(out var w))
        {
            return null;
        }

        var s = _source.Sample();
        if (!s.IsValid || !IcingWithEngineAntiIceOff(w, s))
        {
            return null;
        }

        _eventLog.Record("flow.advisory", new
        {
            id = "engineAntiIceOffAtChecklist",
            text = EngineAntiIceOffText,
            priority = "normal",
            spoken = true,
            trigger = "checklist-line",
        });
        return EngineAntiIceOffText;
    }

    /// <inheritdoc />
    public void ChecklistStarted(string checklistName)
    {
        var name = (checklistName ?? "").Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        if (name.Equals("lineup", StringComparison.OrdinalIgnoreCase)
            || name.Equals("beforetakeoff", StringComparison.OrdinalIgnoreCase))
        {
            RaiseIcingBeforeTakeoff("lineup-checklist");
        }
    }

    private static bool AnyAntiIceOn(FlightDataSnapshot s)
        => s.EngineAntiIce1On || s.EngineAntiIce2On || s.WingAntiIceOn;

    private static SpeechPriority ParsePriority(string? name)
        => Enum.TryParse<SpeechPriority>(name, ignoreCase: true, out var p) ? p : SpeechPriority.High;

    /// <summary>ICAO standard atmosphere: 15 °C at MSL, −1.98 °C / 1000 ft, isothermal
    /// −56.5 °C above 36,089 ft.</summary>
    private static double IsaTempC(double altFt)
        => altFt <= 36_089.0 ? 15.0 - 1.98 * (altFt / 1000.0) : -56.5;

    /// <summary>Phase-aware ISA advisory wording (issue #73 — the old text always said
    /// "climb performance will be reduced", which sounds wrong when already level in cruise).
    /// Warm in the climb points at climb performance; warm in cruise points at step-climb
    /// capability and optimum level; cold says only that it is colder than standard. The cold
    /// text warned about icing until 2026-12-10: at FL370 ISA −13 is about −66 °C, far too cold
    /// for icing, and the icingConditions advisory (TAT and visible moisture) is the one that
    /// knows. Pure and public so tests pin every branch without a monitor.</summary>
    public static string IsaAdvisoryText(int deviation, FlightPhase phase)
    {
        var signed = $"{(deviation >= 0 ? "plus" : "minus")} {Math.Abs(deviation)}";
        if (deviation <= 0)
        {
            return $"ISA {signed} today — colder than standard.";
        }

        return phase == FlightPhase.Climb
            ? $"ISA {signed} — expect reduced climb performance."
            : $"ISA {signed} today — expect reduced step-climb performance and a lower optimum level.";
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            ProcessSample(_source.Sample(), Environment.TickCount64);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Flow monitor tick failed");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }
}
