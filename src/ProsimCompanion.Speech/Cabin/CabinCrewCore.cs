using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Speech.Cabin;

/// <summary>What the cabin decided to do on one tick.</summary>
public enum CabinAction
{
    None,

    /// <summary>The crew started securing (doors closed + beacon on, pushback/taxi-out):
    /// the randomized timer is armed — <see cref="CabinCrewCore.SecureDelaySeconds"/> says
    /// for how long (issue #134). The report itself follows as <see cref="SecureReport"/>.</summary>
    SecureArmed,

    /// <summary>"Cabin secure" report (doors closed + beacon on, pushback/taxi-out).</summary>
    SecureReport,

    /// <summary>"Cabin ready" report (signs ON, below the trigger altitude in descent/approach).</summary>
    ReadyReport,

    /// <summary>Ambient boarding-delay call at the gate (opt-in, one dice roll per flight).</summary>
    BoardingDelay,

    /// <summary>"Boarding complete, N on board, doors closed" (owner request 2026-11-07, plan V3):
    /// once per flight, boarding completed and the last door closed, at the gate or as the
    /// push begins; "cabin secure" follows on its own timer.</summary>
    BoardingCompleteReport,

    /// <summary>The purser's once-per-flight cruise query ("any update on arrival time or
    /// turbulence?") with its reply window — due now; the shell runs the dialogue.</summary>
    CruiseQuery,
}

/// <summary>Inputs for one cabin tick — sampled by the shell, judged here.
/// <paramref name="HasBeenAirborne"/> is the engine's airborne-this-session latch: the
/// landing report is meaningless without a flight having actually happened (issue #59 — a
/// bogus startup Approach classification fired "secure for landing" at the gate).
/// <paramref name="PaxOnBoard"/> scales the cabin-secure wait (issue #134); <paramref name="NowUtc"/>
/// is the tick's clock so the timer is testable without waiting — default means "use the
/// wall clock". <paramref name="VoicePaused"/> is the pilot's "ear off" latch — carried for the
/// event payload; since 2026-10-25 it no longer holds the cruise query.
/// <paramref name="BoardingActive"/>, <paramref name="PaxBoarded"/>, <paramref name="PaxTarget"/>,
/// <paramref name="OfpLoaded"/> and <paramref name="AfterDuty"/> place the boarding-delay call
/// (2026-12-12, see <see cref="CabinCrewCore.InBoardingDelayWindow"/>).</summary>
public sealed record CabinTickSample(
    FlightPhase Phase,
    bool DoorsClosed,
    bool BeaconOn,
    int SeatbeltSignsMode,
    double AltitudeFt,
    double VerticalSpeedFpm = 0,
    bool HasBeenAirborne = false,
    int PaxOnBoard = 0,
    DateTimeOffset NowUtc = default,
    bool VoicePaused = false,
    bool BoardingCompleted = false,
    bool BoardingActive = false,
    int PaxBoarded = 0,
    int PaxTarget = 0,
    bool OfpLoaded = false,
    bool AfterDuty = false);

/// <summary>
/// The pure once-per-flight trigger logic of the cabin-crew simulation (Prosim2FO semantics,
/// with the re-arm widened: the predecessor only re-armed at ColdAndDark, so a turnaround that
/// never went cold got no second set of reports — here a fresh Preflight after Shutdown/TaxiIn
/// re-arms too). "Cabin ready" is deliberately a level test, not a descending-through edge, so
/// a short hop that never climbs above the trigger altitude still gets its report. Seatbelt
/// signs must be ON (1) — AUTO (0) does not trigger (predecessor parity, S_OH_SIGNS 3-state).
/// <para>
/// "Cabin secure" (issue #134, Nico 2026-09-27) is no longer instant: the first tick with
/// doors closed + beacon on arms a timer of <c>min + random(0 … pax × perPax)</c> seconds,
/// drawn once per flight, and the report fires when it expires — provided the doors are
/// still closed and the beacon still on at that moment (a re-opened door or a paused push
/// holds the report, it never cancels the timer). So the cabin is sometimes ready right
/// after pushback and sometimes still securing at the holding point, like a real crew.
/// </para>
/// <para>
/// The purser cruise query (Prosim2FO "Prompt F", 2026-10-09) is armed on the first cruise
/// tick with a jittered delay drawn once per flight, and fires on the first cruise tick at or
/// after that moment with the pilot's ear on. A step climb between the two is harmless — the
/// timer keeps running and the call waits for the next cruise tick. The query is only ever
/// made in the cruise: a descent before it is due means no call this flight.
/// </para>
/// </summary>
public sealed class CabinCrewCore
{
    /// <summary>The once-per-flight latches and timers as persisted in the flight-state
    /// snapshot (issue #167): a restart after the cabin-secure report must not ring the
    /// purser a second time, and a restart in the cruise keeps the purser's pending call.</summary>
    public sealed record LatchState(
        bool SecureDone,
        bool SecureArmed,
        DateTimeOffset? SecureDueAtUtc,
        int SecureDelaySeconds,
        bool ReadyDone,
        bool BoardingRolled,
        bool CruiseQueryDone,
        bool CruiseQueryArmed,
        DateTimeOffset? CruiseQueryDueAtUtc,
        int CruiseQueryDelaySeconds,
        bool BoardingReportDone = false,
        bool Holding = false)
    {
        public static LatchState Empty { get; } = new(false, false, null, 0, false, false, false, false, null, 0);
    }

    /// <summary>How long the shell's retry waits when the mic was busy at the due moment.</summary>
    public static readonly TimeSpan CruiseQueryRetry = TimeSpan.FromSeconds(60);

    private bool _secureDone;
    private bool _secureArmed;
    private DateTimeOffset _secureDueAtUtc;
    private bool _readyDone;
    // A hold clearance was heard and the clearance to leave it was not, yet.
    private bool _holding;
    private bool _boardingRolled;
    private bool _boardingReportDone;
    private bool _cruiseQueryDone;
    private bool _cruiseQueryArmed;
    private DateTimeOffset _cruiseQueryDueAtUtc;

    /// <summary>The wait drawn for this flight's cabin-secure report (0 until armed).</summary>
    public int SecureDelaySeconds { get; private set; }

    /// <summary>When the running cabin-secure timer expires; null when not armed or already
    /// reported.</summary>
    public DateTimeOffset? SecureDueAtUtc => _secureArmed && !_secureDone ? _secureDueAtUtc : null;

    /// <summary>The delay drawn for this flight's purser cruise query (0 until armed).</summary>
    public int CruiseQueryDelaySeconds { get; private set; }

    /// <summary>When the purser will call; null when not armed or already called.</summary>
    public DateTimeOffset? CruiseQueryDueAtUtc => _cruiseQueryArmed && !_cruiseQueryDone ? _cruiseQueryDueAtUtc : null;

    /// <summary>The latches as they stand (snapshot part, issue #167).</summary>
    public LatchState Capture() => new(
        _secureDone, _secureArmed, _secureArmed ? _secureDueAtUtc : null, SecureDelaySeconds,
        _readyDone, _boardingRolled,
        _cruiseQueryDone, _cruiseQueryArmed, _cruiseQueryArmed ? _cruiseQueryDueAtUtc : null, CruiseQueryDelaySeconds,
        _boardingReportDone, _holding);

    /// <summary>ATC cleared us into a hold. The report itself is not held back: it comes when
    /// its conditions are met, in the hold too.</summary>
    public void OnHoldEntered() => _holding = true;

    /// <summary>ATC cleared us out of the hold. A "ready for landing" report given before or
    /// in the hold is old by now — the approach starts again — so it is armed again and comes
    /// in the next descent / approach window (2026-12-10 EFHK: hold read back 03:06:26Z,
    /// "cabin is secure for landing" 03:08:37Z, left the hold 03:14:32Z, landed 03:3x with
    /// no second report). True when the report was armed again. With no hold heard: nothing.</summary>
    public bool OnHoldLeft()
    {
        if (!_holding)
        {
            return false;
        }

        _holding = false;
        if (!_readyDone)
        {
            return false;
        }

        _readyDone = false;
        return true;
    }

    /// <summary>Takes persisted latches back. A due time in the past still fires on the next
    /// qualifying tick — the report is late, not lost.</summary>
    public void Restore(LatchState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _secureDone = state.SecureDone;
        _secureArmed = state.SecureArmed;
        _secureDueAtUtc = state.SecureDueAtUtc ?? default;
        SecureDelaySeconds = state.SecureDelaySeconds;
        _readyDone = state.ReadyDone;
        _holding = state.Holding;
        _boardingRolled = state.BoardingRolled;
        _cruiseQueryDone = state.CruiseQueryDone;
        _cruiseQueryArmed = state.CruiseQueryArmed;
        _cruiseQueryDueAtUtc = state.CruiseQueryDueAtUtc ?? default;
        CruiseQueryDelaySeconds = state.CruiseQueryDelaySeconds;
        _boardingReportDone = state.BoardingReportDone;
    }

    public void OnPhaseChanged(FlightPhase from, FlightPhase to)
    {
        if (to == FlightPhase.ColdAndDark
            || (to == FlightPhase.Preflight && from is FlightPhase.Shutdown or FlightPhase.TaxiIn))
        {
            _secureDone = false;
            _secureArmed = false;
            SecureDelaySeconds = 0;
            _readyDone = false;
            _holding = false;
            _boardingRolled = false;
            _boardingReportDone = false;
            _cruiseQueryDone = false;
            _cruiseQueryArmed = false;
            CruiseQueryDelaySeconds = 0;
        }
    }

    /// <summary>The cruise-query delay for one flight: the configured minutes, ±30% from the
    /// 0–1 <paramref name="roll"/>. A negative setting reads as 0 (call at once).</summary>
    /// <summary>The first share of the passengers that must be on board before a delay call.</summary>
    public const int BoardingDelayFromPercent = 50;

    /// <summary>After this share the boarding is as good as done: no delay call any more.</summary>
    public const int BoardingDelayToPercent = 95;

    /// <summary>
    /// When "a few passengers still to board" can be true: GSX is boarding, a flight plan is
    /// loaded, the duty day did not end, and between 50 % and 95 % of the passengers are on
    /// board. Until 2026-12-12 the roll ran on the first Preflight sample, whatever GSX did:
    /// on 2026-12-11 the call came at 02:04:40Z (no OFP; boarding started at 02:26:25Z) and
    /// at 06:25:39Z (LGTS, after the deboarding and after the end of the duty day).
    /// </summary>
    public static bool InBoardingDelayWindow(CabinTickSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        return sample.BoardingActive
            && sample.OfpLoaded
            && !sample.AfterDuty
            && sample.Phase is FlightPhase.Preflight or FlightPhase.Departure or FlightPhase.PushbackAndStart
            && sample.PaxTarget > 0
            && sample.PaxBoarded * 100 >= sample.PaxTarget * BoardingDelayFromPercent
            && sample.PaxBoarded * 100 <= sample.PaxTarget * BoardingDelayToPercent;
    }

    public static int CruiseQueryDelay(CabinOptions options, double roll)
    {
        ArgumentNullException.ThrowIfNull(options);
        var minutes = Math.Max(0, options.CruiseQueryDelayMinutes);
        var factor = 0.7 + 0.6 * Math.Clamp(roll, 0, 1);
        return (int)Math.Round(minutes * 60 * factor);
    }

    /// <summary>The shell found the microphone borrowed by another dialogue at the due
    /// moment: the once-per-flight latch is handed back and the call retried a minute later,
    /// so a tech-log entry or a hail in progress never costs the flight its purser call.</summary>
    public void ReopenCruiseQuery(DateTimeOffset nowUtc)
    {
        _cruiseQueryDone = false;
        _cruiseQueryArmed = true;
        _cruiseQueryDueAtUtc = nowUtc + CruiseQueryRetry;
    }

    /// <summary>The cabin-secure wait for one flight: the configured minimum plus a random
    /// share (<paramref name="roll"/> 0–1) of pax × seconds-per-pax. Negative settings and a
    /// missing pax count read as 0, so a misconfigured file degrades to the instant report.</summary>
    public static int SecureDelay(CabinOptions options, int paxOnBoard, double roll)
    {
        ArgumentNullException.ThrowIfNull(options);

        var minimum = Math.Max(0, options.CabinSecureMinDelaySeconds);
        var perPax = Math.Max(0, options.CabinSecureSecondsPerPax);
        var spread = Math.Clamp(roll, 0, 1) * Math.Max(0, paxOnBoard) * perPax;
        return (int)Math.Round(minimum + spread);
    }

    /// <summary>Judges one tick. <paramref name="roll"/> supplies the 0–1 dice value for the
    /// ambient event and the cabin-secure spread (injected so tests are deterministic). A
    /// losing roll still consumes the flight's one boarding-delay chance — "probability per
    /// flight", predecessor parity.</summary>
    public CabinAction Evaluate(CabinTickSample sample, CabinOptions options, Func<double> roll)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roll);

        // Boarding complete + the last door closed (owner request 2026-11-07, plan V3): judged
        // before the secure timer so the two reports come in their real order.
        if (options.BoardingCompleteReport && !_boardingReportDone
            && sample.BoardingCompleted && sample.DoorsClosed
            && sample.Phase is FlightPhase.Departure or FlightPhase.PushbackAndStart)
        {
            _boardingReportDone = true;
            return CabinAction.BoardingCompleteReport;
        }

        if (options.CabinSecure && !_secureDone
            && sample.Phase is FlightPhase.PushbackAndStart or FlightPhase.TaxiOut
            && sample.DoorsClosed && sample.BeaconOn)
        {
            var now = sample.NowUtc == default ? DateTimeOffset.UtcNow : sample.NowUtc;
            if (!_secureArmed)
            {
                _secureArmed = true;
                SecureDelaySeconds = SecureDelay(options, sample.PaxOnBoard, roll());
                _secureDueAtUtc = now.AddSeconds(SecureDelaySeconds);
                if (SecureDelaySeconds > 0)
                {
                    return CabinAction.SecureArmed;
                }
            }

            if (now >= _secureDueAtUtc)
            {
                _secureDone = true;
                return CabinAction.SecureReport;
            }
        }

        // VS guard (issue #48): a phase blip to Approach during a climb must not trigger the
        // landing report — the cabin only reports ready while genuinely not climbing away.
        // Airborne guard (issue #59): a bogus startup Approach classification fired "secure
        // for landing" on a cold aircraft at the gate — the report requires an actual flight.
        if (options.CabinReady && !_readyDone
            && sample.HasBeenAirborne
            && sample.Phase is FlightPhase.Descent or FlightPhase.Approach
            && sample.VerticalSpeedFpm < 300
            && sample.SeatbeltSignsMode == 1
            && sample.AltitudeFt > 0
            && sample.AltitudeFt <= options.CabinReadyBelowAltFt)
        {
            _readyDone = true;
            return CabinAction.ReadyReport;
        }

        if (options.AmbientEvents && !_boardingRolled && InBoardingDelayWindow(sample))
        {
            _boardingRolled = true;
            if (roll() < Math.Clamp(options.BoardingDelayProbability, 0, 1))
            {
                return CabinAction.BoardingDelay;
            }
        }

        if (options.CruiseQuery && !_cruiseQueryDone && sample.Phase == FlightPhase.Cruise)
        {
            var now = sample.NowUtc == default ? DateTimeOffset.UtcNow : sample.NowUtc;
            if (!_cruiseQueryArmed)
            {
                _cruiseQueryArmed = true;
                CruiseQueryDelaySeconds = CruiseQueryDelay(options, roll());
                _cruiseQueryDueAtUtc = now.AddSeconds(CruiseQueryDelaySeconds);
            }

            // The ear-off latch does NOT hold the call (owner report 2026-10-25): the latch stops
            // the FO listening, not the crew calling — an unanswered call times out as usual.
            if (now >= _cruiseQueryDueAtUtc)
            {
                _cruiseQueryDone = true;
                return CabinAction.CruiseQuery;
            }
        }

        return CabinAction.None;
    }
}
