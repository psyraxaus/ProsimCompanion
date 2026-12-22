using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Steering;

/// <summary>What the cap knows at one moment. All of it is read from MSFS.</summary>
/// <param name="OnGround">Null = not known.</param>
/// <param name="GroundSpeedKt">Null = not known.</param>
/// <param name="TugActive">A GSX pushback or tow is active (<see cref="GroundTugWatch"/>).</param>
/// <param name="CurrentRad">NOSEWHEEL MAX STEERING ANGLE now, radians; null = not known.</param>
/// <param name="Follow">The mode "Follow ProSim's nose wheel" (rc.22, EC); false = "Remove above 130 kt".</param>
/// <param name="ProsimNosewheelDeg">ProSim's nose-wheel angle, degrees, with its sign; null = not known. Read from ProSim.</param>
/// <param name="MarginDeg">Follow mode: what is added to ProSim's angle, degrees.</param>
public sealed record SteeringCapInputs(
    bool Enabled,
    bool SimConnected,
    bool? OnGround,
    double? GroundSpeedKt,
    bool TugActive,
    double? CurrentRad,
    bool Follow = false,
    double? ProsimNosewheelDeg = null,
    double MarginDeg = SteeringOptions.DefaultFollowMarginDegrees);

/// <summary>A write the core asks the shell to do.</summary>
/// <param name="State"><c>capped</c> (0 is written), <c>follow</c> (rc.22, EC: ProSim's angle
/// plus the margin is written), <c>released</c> (below 120 kt, or below 35 kt in follow
/// mode: the session value is back) or <c>restored</c> (a stop path: the session value is back).</param>
/// <param name="Attempt">1 = the first write of this value; 2 and more = a write again after
/// MSFS did not have the value (rc.22, EB).</param>
public sealed record SteeringCapWrite(double ValueRad, string State, string Reason, int Attempt = 1);

/// <summary>MSFS did not have the value the app wrote (rc.22, EB).</summary>
public sealed record SteeringCapMismatch(double WroteRad, double ReadRad, int Attempt);

/// <summary>The follow mode has something to record (rc.22, EC): its state changed, or one
/// second of following went by.</summary>
/// <param name="State"><c>following</c> (the limit is ProSim's angle plus the margin),
/// <c>zero</c> (the limit is 0: 130 kt and more, or in the air) or <c>off</c> (MSFS has its
/// own value).</param>
/// <param name="LimitDeg">The limit of the app in MSFS, degrees; null with <c>off</c>.</param>
public sealed record SteeringFollowReport(string State, double? LimitDeg, double? ProsimNosewheelDeg);

/// <summary>Another program wrote the SimVar.</summary>
public sealed record SteeringCapForeign(double ExpectedRad, double SeenRad, bool WasCapped);

/// <summary>What one tick asks for: at most one of the three.</summary>
/// <param name="Dropped">The cap was let go with no write (MSFS has its own value again); the reason.</param>
public sealed record SteeringCapTick(SteeringCapWrite? Write, SteeringCapForeign? Foreign, string? Dropped)
{
    public static readonly SteeringCapTick None = new(null, null, null);

    /// <summary>The read-back of the last write of the app was wrong. Can come with a
    /// <see cref="Write"/> (the write again).</summary>
    public SteeringCapMismatch? Mismatch { get; init; }

    /// <summary>The steering limit of MSFS is not normal from this tick on: the banner and
    /// the one line of the First Officer.</summary>
    public bool FaultRaised { get; init; }

    /// <summary>MSFS has the session value again: the fault is over.</summary>
    public bool FaultCleared { get; init; }
}

/// <summary>
/// Pure core of the MSFS high-speed steering cap (rc.21, DE). MSFS steers the nose wheel from
/// the rudder channel at any speed; the A320 does not above 130 kt. The one SimVar that is
/// written is <c>NOSEWHEEL MAX STEERING ANGLE</c> - never a rudder or steering axis, those are
/// ProSim's.
/// <list type="bullet">
/// <item>The session value is the first value read with the option on. It is not a constant
/// of the app (180 degrees on the owner's rig today).</item>
/// <item>Cap (write 0): in the air, or on the ground above <see cref="CapAboveKt"/>.</item>
/// <item>Release (write the session value): on the ground below <see cref="ReleaseBelowKt"/>.
/// Between the two speeds nothing changes.</item>
/// <item>Restore (write the session value): the option goes off, the app stops, MSFS comes
/// back after a disconnect with the 0 still there, the next start after a crash with the 0
/// still there. When MSFS has another value by then, the cap is dropped with no write.</item>
/// <item>No write while a tug is on the aircraft: the write waits.</item>
/// <item>Read-back (rc.22, EB; the flight of 2026-12-22: the app wrote 3.14159 rad, MSFS had
/// 0.05483 rad, the app said "another program" and the aircraft had 3 degrees of steering):
/// each write of the app is read back within <see cref="ReadBackWithin"/>. A wrong value
/// right after a write of the app is the app's own write that went wrong - it is written one
/// more time. Still wrong: the steering limit is "not normal" (<see cref="WriteFault"/>), and
/// the session value is written again each <see cref="RetryEvery"/> on the ground, never with
/// a tug, until MSFS has it.</item>
/// <item>Follow mode (rc.22, EC; the owner: "small pedal inputs swing the nose too much" on
/// the take-off roll - MSFS turns the nose wheel from RUDDER POSITION, which from about 50 kt
/// also has the share of the rudder surface): on the ground from <see cref="FollowFromKt"/>
/// (off below <see cref="FollowOffBelowKt"/>) the limit is ProSim's own nose-wheel angle plus
/// a margin; from <see cref="CapAboveKt"/> and in the air it is 0; below 35 kt and on each
/// stop path the session value is back, so taxi and tiller are not touched. A new limit is
/// written when it differs more than <see cref="FollowStepRad"/> from the last one, at most
/// each <see cref="FollowWriteEvery"/>. With no value of ProSim the session value goes back.</item>
/// <item>Foreign writer: the value changes with no write of the app before it, or a cap
/// write is put back two times to the value from before it. The cap stops, writes nothing
/// more and restores nothing, until the option is switched off and on.</item>
/// </list>
/// </summary>
public sealed class SteeringCapCore
{
    public const string CapEvent = "steering.cap";
    public const string ForeignEvent = "steering.cap-foreign-writer";

    public const double CapAboveKt = 130;
    public const double ReleaseBelowKt = 120;

    /// <summary>Two values are the same within this, radians (0.03 degrees).</summary>
    public const double EpsilonRad = 0.0005;

    public const string MismatchEvent = "steering.cap-write-mismatch";
    public const string ManualRestoreEvent = "steering.manual-restore";

    /// <summary>A write of the app is in MSFS when the value read is within this, radians.</summary>
    public const double ReadBackToleranceRad = 0.001;

    public const string FollowEvent = "steering.follow";

    /// <summary>Follow mode starts at this ground speed.</summary>
    public const double FollowFromKt = 40;

    /// <summary>Follow mode ends below this ground speed: the session value goes back.</summary>
    public const double FollowOffBelowKt = 35;

    /// <summary>After 0 at <see cref="CapAboveKt"/> the limit follows ProSim again below this
    /// (2 kt under it, so a speed that stays near 130 kt is not a write each tick).</summary>
    public const double FollowAgainBelowKt = 128;

    /// <summary>A new follow limit is written when it differs more than this from the last
    /// one: 0.1 degrees.</summary>
    public const double FollowStepRad = 0.1 * Math.PI / 180.0;

    /// <summary>The follow limit is a multiple of this, degrees.</summary>
    public const double FollowGrainDeg = 0.01;

    /// <summary>
    /// The limit leads a nose wheel that moves (owner, 2026-12-22): MSFS has a new limit 0.1
    /// to 0.2 s after ProSim's angle changed, so the limit also has the rate of the angle
    /// times this many seconds. A fast tiller or pedal input is then not held below ProSim.
    /// </summary>
    public const double FollowLeadSeconds = 0.25;

    /// <summary>The rate of ProSim's angle is taken from the samples of this long.</summary>
    public static readonly TimeSpan FollowRateWindow = TimeSpan.FromSeconds(0.3);

    /// <summary>Two samples this far apart give a rate (ProSim sends 10 values a second; the
    /// timer can be faster).</summary>
    public static readonly TimeSpan FollowRateMinSpan = TimeSpan.FromSeconds(0.09);

    /// <summary>The most the rate adds to the limit, degrees.</summary>
    public const double FollowRateExtraMaxDeg = 10;

    /// <summary>At most one follow write in this time (20 a second).</summary>
    public static readonly TimeSpan FollowWriteEvery = TimeSpan.FromMilliseconds(50);

    /// <summary>While the limit follows: one <see cref="FollowEvent"/> each this long.</summary>
    public static readonly TimeSpan FollowReportEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A follow write is in MSFS when the value read is within this, radians: 0.0005 rad =
    /// 0.03 degrees. It is under a third of the write step of 0.1 degrees, so at 10 values a
    /// second the read-back of the write before is not taken for the newest write. MSFS gives
    /// a written number back to better than 0.001 degrees (rig test of 2026-12-22).
    /// </summary>
    public const double FollowReadBackToleranceRad = 0.0005;

    /// <summary>After a write of the app the value from before it may still be read for this long.</summary>
    public static readonly TimeSpan ReadBackWithin = TimeSpan.FromSeconds(1);

    /// <summary>With the limit not normal: one more write of the session value each this long.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(2);

    /// <summary>What goes back when no session value is known: 180 degrees.</summary>
    public const double NormalRad = Math.PI;

    /// <summary>
    /// The one named quirk of the write of the cap (rc.22, EA2): MSFS 2024 stores the number
    /// of a write of <c>NOSEWHEEL MAX STEERING ANGLE</c> as DEGREES, with no conversion.
    /// Rig test of 2026-12-22 (tools/NwsProbe steering-write-test, MSFS 2024 SU 12.2):
    /// 1.0 through a radians definition gave 1.000 deg; 1.0 through a degrees definition gave
    /// 0.017 deg (SimConnect made 0.01745 rad of it and MSFS stored that number as degrees).
    /// A read is right (180 deg reads 3.14159 rad). So the flight of 2026-12-22 had 3.14 deg
    /// after a write of 3.14159, and 180 through a degrees definition (commit EA) gives
    /// 3.14 deg too. With this on, the cap sends the degree number through the radians
    /// definition, which SimConnect does not convert. Each write is read back in radians
    /// (EB): an MSFS that does obey the unit is seen at the first write.
    /// </summary>
    public const bool WriteRawDegrees = true;

    /// <summary>The unit of the definition the cap writes through: the one SimConnect does
    /// not convert. With <see cref="WriteRawDegrees"/> the number in it is degrees.</summary>
    public const string WriteUnit = "radians";

    /// <summary>The number that goes to MSFS for a value of the cap (radians). Pure.</summary>
    public static double WriteNumber(double valueRad)
        => WriteRawDegrees ? valueRad / Math.PI * 180.0 : valueRad;

    public const string StateCapped = "capped";
    public const string StateFollow = "follow";
    public const string FollowStateFollowing = "following";
    public const string FollowStateZero = "zero";
    public const string FollowStateOff = "off";
    public const string ReasonFollow = "follow";
    public const string ReasonBelow35 = "below-35";
    public const string ReasonProsimUnknown = "prosim-unknown";
    public const string StateReleased = "released";
    public const string StateRestored = "restored";
    public const string StateDropped = "dropped";

    public const string ReasonAbove130 = "above-130";
    public const string ReasonAirborne = "airborne";
    public const string ReasonBelow120 = "below-120";
    public const string ReasonOptionOff = "option-off";
    public const string ReasonStop = "stop";
    public const string ReasonSimDisconnect = "sim-disconnect";
    public const string ReasonStartupRecovery = "startup-recovery";
    public const string ReasonWriteMismatch = "write-mismatch";

    private double? _expectedRad;
    private double? _lastReadRad;
    private double? _lastSessionRad;
    private PendingWrite? _pending;
    private DateTimeOffset _nextRetryUtc;
    private int _attempt;
    private bool _capBlocked;
    private bool _stopping;
    private bool _restoreUnverified;
    private bool _lostSight;

    /// <summary>The writes of the app that are not read back yet, oldest first. More than
    /// one only in follow mode, where a new limit can go out before MSFS sent the one before.</summary>
    private readonly List<(double ValueRad, double ToleranceRad, DateTimeOffset AtUtc)> _inFlight = [];
    private double? _beforeRad;

    /// <summary>The values the app wrote in the last <see cref="ReadBackWithin"/>. MSFS can
    /// still send one of them after a newer write was read back (a limit that went up and
    /// down again): that is no other program.</summary>
    private readonly List<(double ValueRad, DateTimeOffset AtUtc)> _recent = [];
    private double? _lastWrittenRad;
    private DateTimeOffset _lastWriteUtc;
    private bool _followEngaged;
    private bool _followZero;
    private readonly List<(DateTimeOffset AtUtc, double Deg)> _nosewheelSamples = [];
    private string _followState = FollowStateOff;
    private DateTimeOffset _lastFollowReportUtc;

    /// <summary>The newest write of the app that is not read back yet.</summary>
    private sealed record PendingWrite(SteeringCapWrite Write, DateTimeOffset AtUtc);

    /// <summary>The steering limit of MSFS is not normal: a write of the app did not arrive
    /// as written and the session value is not back yet.</summary>
    public bool WriteFault { get; private set; }

    /// <summary>The last wrong read-back, for the page; null = none.</summary>
    public SteeringCapMismatch? LastMismatch { get; private set; }

    /// <summary>The app has something to do or to check in MSFS: the shell keeps its subscriptions.</summary>
    public bool Busy => Capped || _pending is not null;

    /// <summary>The session value, also after the cap let go of it (a foreign writer, the
    /// option off): what "Restore normal steering" writes. Null = never read.</summary>
    public double? KnownSessionRad => SessionRad ?? _lastSessionRad;

    /// <summary>The value read at the start of the session; null = not read yet.</summary>
    public double? SessionRad { get; private set; }

    /// <summary>True while a limit of the app (0, or the follow limit) is in MSFS, as far as
    /// the app knows.</summary>
    public bool Capped { get; private set; }

    /// <summary>The limit of the app that is in MSFS, radians; null = MSFS has its own value
    /// (or the limit is not normal).</summary>
    public double? LimitRad => Capped && !WriteFault && RestoreDue is null ? _lastWrittenRad : null;


    /// <summary>Why a restore is due; null = none is due.</summary>
    public string? RestoreDue { get; private set; }

    /// <summary>Another program wrote the SimVar: the value it wrote. Null = no such fault.</summary>
    public double? ForeignSeenRad { get; private set; }

    /// <summary>A state file of an earlier run: the 0 of the app may still be in MSFS.</summary>
    /// <param name="restoreUnverified">The earlier run wrote the session value back and did
    /// not see it arrive: MSFS can have any value. It goes back unless MSFS has it.</param>
    public void Recover(double sessionRad, bool restoreUnverified = false)
    {
        SessionRad = sessionRad;
        _lastSessionRad = sessionRad;
        Capped = true;
        RestoreDue = ReasonStartupRecovery;
        _lostSight = true;
        _restoreUnverified = restoreUnverified;
        _expectedRad = restoreUnverified ? null : 0;
    }

    /// <summary>"Restore normal steering": the shell wrote <paramref name="valueRad"/> and
    /// read back. Good: the cap starts again from that value (a foreign writer stays a
    /// foreign writer until the option is off and on). Not good, with the option on: the
    /// limit is not normal and the retries start.</summary>
    /// <returns>True when the fault state changed.</returns>
    public bool ManualRestore(double valueRad, bool ok, double? readRad, bool enabled, DateTimeOffset now)
    {
        var faultBefore = WriteFault;
        if (ok)
        {
            Forget();
            if (enabled)
            {
                SessionRad = valueRad;
                _lastSessionRad = valueRad;
                _expectedRad = readRad ?? valueRad;
            }
        }
        else if (enabled && SessionRad is not null && ForeignSeenRad is null)
        {
            LastMismatch = new SteeringCapMismatch(valueRad, readRad ?? double.NaN, 1);
            RaiseFault(now);
        }

        return faultBefore != WriteFault;
    }

    /// <summary>The stop of the app: the restore is due now.</summary>
    public void RequestRestore(string reason)
    {
        _stopping = true; // the ticks that read the restore back must not cap again
        if (Capped)
        {
            RestoreDue ??= reason;
        }
    }

    public SteeringCapTick ProcessTick(SteeringCapInputs inputs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        NoteNosewheel(inputs, now);
        if (!inputs.Enabled)
        {
            // Off and on again is the pilot's "try again" after a foreign writer.
            ForeignSeenRad = null;
            if (!Busy)
            {
                Forget();
                return SteeringCapTick.None;
            }

            if (Capped)
            {
                RestoreDue ??= ReasonOptionOff;
            }
        }
        else if (ForeignSeenRad is not null)
        {
            return SteeringCapTick.None;
        }

        if (!inputs.SimConnected)
        {
            // MSFS is away: a write that was not read back can not be checked now.
            var unchecked_ = _pending;
            _pending = null;
            _inFlight.Clear();
            if (Capped || (unchecked_ is not null && unchecked_.Write.State != StateCapped))
            {
                if (!Capped)
                {
                    // The restore was written and not seen: it is due again, unless MSFS has it.
                    Capped = true;
                    _restoreUnverified = true;
                    _expectedRad = null;
                }

                // With the limit not normal, or a follow limit that changed 10 times a
                // second, the app does not know what MSFS has.
                _restoreUnverified |= WriteFault || inputs.Follow;
                RestoreDue ??= ReasonSimDisconnect;
                _lostSight = true;
            }
            else
            {
                Forget();
            }

            return SteeringCapTick.None;
        }

        if (inputs.CurrentRad is not { } current)
        {
            return SteeringCapTick.None;
        }

        _lastReadRad = current;
        _recent.RemoveAll(write => now - write.AtUtc > ReadBackWithin);
        if (Capped && _lostSight)
        {
            _lostSight = false;
            // MSFS was away (or the app was). It has its own value again when the value is
            // not the 0 of the app - or, when the app does not know what its last write
            // became, only when the value is the session value.
            var ownValueAgain = _restoreUnverified
                ? SessionRad is { } known && Math.Abs(current - known) <= ReadBackToleranceRad
                : Math.Abs(current) > EpsilonRad;
            if (ownValueAgain)
            {
                var reason = RestoreDue ?? ReasonSimDisconnect;
                var faultOver = WriteFault;
                Forget();
                SessionRad = current;
                _lastSessionRad = current;
                _expectedRad = current;
                return new SteeringCapTick(null, null, reason) { FaultCleared = faultOver };
            }
        }

        if (SessionRad is null)
        {
            SessionRad = current;
            _lastSessionRad = current;
            _expectedRad = current;
        }

        var session = SessionRad.Value;
        SteeringCapMismatch? mismatch = null;
        var faultRaised = false;
        if (_pending is { } pending)
        {
            var target = pending.Write.ValueRad;
            // The oldest write with this value: MSFS sends the values in the order of the writes.
            var arrived = _inFlight.FindIndex(write => Math.Abs(current - write.ValueRad) <= write.ToleranceRad);
            if (arrived >= 0)
            {
                // Read back: this write, and each one before it, is in MSFS.
                _inFlight.RemoveRange(0, arrived + 1);
                _expectedRad = current;
                _beforeRad = current;
                if (_inFlight.Count == 0)
                {
                    _pending = null;
                    if (WriteFault && Math.Abs(current - session) <= ReadBackToleranceRad)
                    {
                        ClearFault();
                        return SteeringCapTick.None with { FaultCleared = true };
                    }
                }
            }
            else
            {
                // The value from before the write, or (follow mode: a limit that came back to
                // a value it had) a value the app wrote less than a second ago.
                var stillTheOldValue = (_beforeRad is { } before && Math.Abs(current - before) <= EpsilonRad)
                    || _recent.Exists(write => Math.Abs(current - write.ValueRad) <= FollowReadBackToleranceRad);
                if (stillTheOldValue && _inFlight.Count > 0 && now - _inFlight[0].AtUtc < ReadBackWithin)
                {
                    if (!inputs.Follow || WriteFault || !inputs.Enabled)
                    {
                        return SteeringCapTick.None; // MSFS has not sent the new value yet
                    }

                    // Follow mode: the limit can change while MSFS has not sent the write before.
                    return Decide(inputs, now, session, null, false);
                }

                _pending = null;
                _inFlight.Clear();
                mismatch = new SteeringCapMismatch(target, current, pending.Write.Attempt);
                LastMismatch = mismatch;
                if (pending.Write.Attempt == 1 && !WriteFault && !inputs.TugActive)
                {
                    // Right after a write of the app this is no other program: one more time.
                    return SteeringCapTick.None with { Mismatch = mismatch, Write = pending.Write with { Attempt = 2 } };
                }

                if ((pending.Write.State is StateCapped or StateFollow) && !WriteFault && Math.Abs(current - session) <= ReadBackToleranceRad)
                {
                    // The 0 did not stay and MSFS has the session value: the limit itself is
                    // normal. Two times: another program holds the value.
                    if (pending.Write.Attempt >= 2)
                    {
                        var wasCapped = Capped;
                        Forget();
                        ForeignSeenRad = current;
                        return new SteeringCapTick(null, new SteeringCapForeign(target, current, wasCapped), null) { Mismatch = mismatch };
                    }

                    // One time, and a tug came: no cap on this take-off.
                    Capped = false;
                    RestoreDue = null;
                    _capBlocked = true;
                    _expectedRad = current;
                    return SteeringCapTick.None with { Mismatch = mismatch };
                }

                faultRaised = !WriteFault;
                RaiseFault(now);
            }
        }
        else if (!WriteFault && _expectedRad is { } expected && Math.Abs(current - expected) > EpsilonRad
            && !_recent.Exists(write => Math.Abs(current - write.ValueRad) <= FollowReadBackToleranceRad))
        {
            // No write of the app before this change: another program wrote the value.
            var wasCapped = Capped;
            Forget();
            ForeignSeenRad = current;
            return new SteeringCapTick(null, new SteeringCapForeign(expected, current, wasCapped), null);
        }

        return Decide(inputs, now, session, mismatch, faultRaised);
    }

    /// <summary>What to write now. The read-back of this tick is done.</summary>
    private SteeringCapTick Decide(SteeringCapInputs inputs, DateTimeOffset now, double session, SteeringCapMismatch? mismatch, bool faultRaised)
    {
        var current = _lastReadRad!.Value;
        if (WriteFault)
        {
            if (Math.Abs(current - session) <= ReadBackToleranceRad && !faultRaised)
            {
                // MSFS has the session value with no more write of the app.
                ClearFault();
                _expectedRad = current;
                return SteeringCapTick.None with { FaultCleared = true };
            }

            if (inputs.OnGround != true || inputs.TugActive || now < _nextRetryUtc)
            {
                return SteeringCapTick.None with { Mismatch = mismatch, FaultRaised = faultRaised };
            }

            return new SteeringCapTick(new SteeringCapWrite(session, StateRestored, ReasonWriteMismatch, ++_attempt), null, null)
            {
                Mismatch = mismatch,
                FaultRaised = faultRaised,
            };
        }

        // Follow mode has its own rule for the way back (below). A restore that is due - the
        // option off, the stop, MSFS back after a disconnect, the next start - is as before.
        var follows = inputs.Follow && inputs.Enabled && !_stopping;
        if (Capped && (!follows || RestoreDue is not null))
        {
            RestoreDue ??= inputs.OnGround == true && inputs.GroundSpeedKt < ReleaseBelowKt ? ReasonBelow120 : null;
            if (RestoreDue is not { } reason || inputs.TugActive)
            {
                return SteeringCapTick.None;
            }

            return new SteeringCapTick(
                new SteeringCapWrite(session, reason == ReasonBelow120 ? StateReleased : StateRestored, reason), null, null);
        }

        if (inputs.OnGround == true && inputs.GroundSpeedKt < (inputs.Follow ? FollowOffBelowKt : ReleaseBelowKt))
        {
            _capBlocked = false; // a new take-off is a new try
        }

        // A session value of 0 leaves nothing to cap (and nothing the app could put back).
        // After a limit that was not normal there is no new cap before the aircraft was
        // below 120 kt on the ground (35 kt in follow mode).
        if (!inputs.Enabled || inputs.TugActive || _capBlocked || _stopping || Math.Abs(session) <= EpsilonRad)
        {
            return SteeringCapTick.None;
        }

        if (inputs.Follow)
        {
            return DecideFollow(inputs, now, session);
        }

        // A write that is not read back yet is waited for.
        if (_pending is not null)
        {
            return SteeringCapTick.None;
        }

        var why = inputs.OnGround == false ? ReasonAirborne
            : inputs.OnGround == true && inputs.GroundSpeedKt > CapAboveKt ? ReasonAbove130
            : null;
        return why is null ? SteeringCapTick.None : new SteeringCapTick(new SteeringCapWrite(0, StateCapped, why), null, null);
    }

    /// <summary>Follow mode (rc.22, EC): the limit that is right now, and a write when MSFS
    /// does not have it.</summary>
    private SteeringCapTick DecideFollow(SteeringCapInputs inputs, DateTimeOffset now, double session)
    {
        if (inputs.OnGround is not { } onGround || (onGround && inputs.GroundSpeedKt is null))
        {
            return SteeringCapTick.None; // not known: nothing changes
        }

        var speed = inputs.GroundSpeedKt ?? 0;
        if (!onGround)
        {
            _followEngaged = true;
            _followZero = true;
        }
        else
        {
            _followEngaged = speed >= FollowFromKt || (_followEngaged && speed >= FollowOffBelowKt);
            _followZero = speed >= CapAboveKt || (_followZero && speed >= FollowAgainBelowKt);
        }

        string? backWhy = !_followEngaged ? ReasonBelow35
            : !_followZero && inputs.ProsimNosewheelDeg is null ? ReasonProsimUnknown
            : null;
        if (backWhy is not null)
        {
            // The session value: MSFS steers as it does with the option off.
            return Capped
                ? new SteeringCapTick(new SteeringCapWrite(session, StateReleased, backWhy), null, null)
                : SteeringCapTick.None;
        }

        double target;
        string state;
        string why;
        if (_followZero)
        {
            target = 0;
            state = StateCapped;
            why = onGround ? ReasonAbove130 : ReasonAirborne;
        }
        else
        {
            target = Math.Min(FollowLimitRad(inputs.ProsimNosewheelDeg!.Value, inputs.MarginDeg, NosewheelRateDegPerSecond), session);
            state = StateFollow;
            why = ReasonFollow;
        }

        var last = Capped ? _lastWrittenRad : null;
        var due = last is not { } written
            || (target == 0 ? written != 0 : Math.Abs(target - written) > FollowStepRad + 1e-9 || written == 0);
        return due && now - _lastWriteUtc >= FollowWriteEvery
            ? new SteeringCapTick(new SteeringCapWrite(target, state, why), null, null)
            : SteeringCapTick.None;
    }

    /// <summary>The size of ProSim's nose-wheel angle, plus the margin, plus the rate of the
    /// angle times <see cref="FollowLeadSeconds"/> (not more than
    /// <see cref="FollowRateExtraMaxDeg"/>), as the MSFS limit in radians. Pure.</summary>
    public static double FollowLimitRad(double prosimNosewheelDeg, double marginDeg, double rateDegPerSecond = 0)
    {
        var lead = Math.Min(Math.Abs(rateDegPerSecond) * FollowLeadSeconds, FollowRateExtraMaxDeg);
        var degrees = Math.Round((Math.Abs(prosimNosewheelDeg) + marginDeg + lead) / FollowGrainDeg) * FollowGrainDeg;
        return Math.Round(degrees, 2) * Math.PI / 180.0;
    }

    /// <summary>Follow mode: one more sample of ProSim's angle; the old ones go.</summary>
    private void NoteNosewheel(SteeringCapInputs inputs, DateTimeOffset now)
    {
        if (!inputs.Follow || inputs.ProsimNosewheelDeg is not { } degrees)
        {
            _nosewheelSamples.Clear();
            return;
        }

        _nosewheelSamples.RemoveAll(sample => now - sample.AtUtc > FollowRateWindow || sample.AtUtc > now);
        _nosewheelSamples.Add((now, degrees));
    }

    /// <summary>How fast ProSim's angle moves, degrees a second, with no sign: the largest
    /// rate between two samples of the last <see cref="FollowRateWindow"/> that are at least
    /// <see cref="FollowRateMinSpan"/> apart. 0 with fewer samples.</summary>
    public double NosewheelRateDegPerSecond
    {
        get
        {
            var rate = 0.0;
            for (var newer = 1; newer < _nosewheelSamples.Count; newer++)
            {
                for (var older = 0; older < newer; older++)
                {
                    var span = _nosewheelSamples[newer].AtUtc - _nosewheelSamples[older].AtUtc;
                    if (span >= FollowRateMinSpan)
                    {
                        rate = Math.Max(rate, Math.Abs(_nosewheelSamples[newer].Deg - _nosewheelSamples[older].Deg) / span.TotalSeconds);
                    }
                }
            }

            return rate;
        }
    }

    /// <summary>What the follow mode has to record after this tick; null = nothing.</summary>
    public SteeringFollowReport? FollowReport(SteeringCapInputs inputs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var limit = inputs.Follow && inputs.Enabled ? LimitRad : null;
        var state = limit is not { } value ? FollowStateOff : value > 0 ? FollowStateFollowing : FollowStateZero;
        var changed = state != _followState;
        if (!changed && (state != FollowStateFollowing || now - _lastFollowReportUtc < FollowReportEvery))
        {
            return null;
        }

        _followState = state;
        _lastFollowReportUtc = now;
        return new SteeringFollowReport(state, limit is { } rad ? Math.Round(rad * 180.0 / Math.PI, 2) : null, inputs.ProsimNosewheelDeg);
    }

    /// <summary>The shell did the write.</summary>
    public void Written(SteeringCapWrite write, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (_inFlight.Count == 0)
        {
            _beforeRad = _lastReadRad;
        }

        _inFlight.Add((write.ValueRad, write.State == StateFollow ? FollowReadBackToleranceRad : ReadBackToleranceRad, now));
        _recent.Add((write.ValueRad, now));
        _pending = new PendingWrite(write, now);
        _lastWrittenRad = write.ValueRad;
        _lastWriteUtc = now;
        _expectedRad = write.ValueRad;
        _lostSight = false;
        _restoreUnverified = false;
        if (WriteFault)
        {
            // Still not normal until the read-back says so.
            _nextRetryUtc = now + RetryEvery;
            return;
        }

        Capped = write.State is StateCapped or StateFollow;
        RestoreDue = null;
    }

    /// <summary>The limit is not normal: the session value is due, again and again.</summary>
    private void RaiseFault(DateTimeOffset now)
    {
        if (!WriteFault)
        {
            // Later writes of the series are timed from the write before them (Written).
            _attempt = 2;
            _nextRetryUtc = now + RetryEvery;
        }

        WriteFault = true;
        Capped = true;
        RestoreDue = ReasonWriteMismatch;
        _capBlocked = true;
        _expectedRad = null;
    }

    private void ClearFault()
    {
        WriteFault = false;
        LastMismatch = null;
        Capped = false;
        RestoreDue = null;
        _pending = null;
        _inFlight.Clear();
        _attempt = 0;
    }

    private void Forget()
    {
        SessionRad = null;
        Capped = false;
        RestoreDue = null;
        WriteFault = false;
        LastMismatch = null;
        _expectedRad = null;
        _pending = null;
        _inFlight.Clear();
        _recent.Clear();
        _lastWrittenRad = null;
        _followEngaged = false;
        _followZero = false;
        _attempt = 0;
        _capBlocked = false;
        _restoreUnverified = false;
        _lostSight = false;
    }
}

/// <summary>The cap's state on disk: what to put back after a crash.</summary>
public sealed class SteeringCapState
{
    public double SessionValueRad { get; set; }

    public DateTimeOffset CappedAtUtc { get; set; }

    /// <summary>The app wrote the session value back and did not read it back (rc.22, EB):
    /// MSFS can have any value. The next start writes the session value unless MSFS has it.</summary>
    public bool RestoreUnverified { get; set; }
}

/// <summary><c>%LOCALAPPDATA%\ProsimCompanion\steering-cap.json</c>: there only while the 0 of
/// the app is in MSFS. Written before the write, removed after the restore.</summary>
public sealed class SteeringCapStateFile : JsonStateFile<SteeringCapState>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;

    public SteeringCapStateFile(ILogger<SteeringCapStateFile> logger)
        : this(logger, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProsimCompanion", "steering-cap.json"))
    {
    }

    /// <summary>The path is given (tests).</summary>
    public SteeringCapStateFile(ILogger<SteeringCapStateFile> logger, string path)
        : base(logger, "Steering cap state", Json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public SteeringCapState? Load() => LoadOrNull();

    public void Save(SteeringCapState state) => Write(state);

    public void Clear() => Delete();

    protected override string ResolvePath() => _path;
}

/// <summary>What the Steering page shows of the cap.</summary>
/// <param name="State"><c>off</c>, <c>no-sim</c> (MSFS not connected), <c>no-value</c> (the
/// SimVar is not read yet), <c>no-angle</c> (the session value is 0: nothing to cap),
/// <c>armed</c>, <c>capped</c>, <c>following</c> (rc.22, EC: follow mode has its limit, or its
/// 0, in MSFS), <c>restore-waits</c>, <c>foreign-writer</c>,
/// <c>write-mismatch</c> (the limit is not normal: a write of the app did not arrive as written).</param>
/// <param name="Mode">The setting: <c>off</c>, <c>removeAbove130</c> or <c>followProsim</c>.</param>
/// <param name="LimitDeg">The limit of the app that is in MSFS now, degrees; null = MSFS has its own value.</param>
/// <param name="WroteRad">With <c>write-mismatch</c>: what the app wrote.</param>
/// <param name="CanRestore">"Restore normal steering" can be done now: MSFS is connected and no tug is on the aircraft.</param>
public sealed record SteeringCapStatus(
    bool Enabled,
    string State,
    double? SessionRad,
    double? CurrentRad,
    double? ForeignSeenRad,
    double? GroundSpeedKt,
    double? WroteRad = null,
    bool CanRestore = false,
    string Mode = SteeringCapStatus.ModeOff,
    double? LimitDeg = null)
{
    public const string StateWriteMismatch = "write-mismatch";
    public const string StateFollowing = "following";
    public const string ModeOff = "off";
    public const string ModeRemoveAbove130 = "removeAbove130";
    public const string ModeFollowProsim = "followProsim";

    /// <summary>The name of a mode in the events and on the page (the name in the settings file).</summary>
    public static string ModeName(MsfsNosewheelSteeringMode mode) => mode switch
    {
        MsfsNosewheelSteeringMode.RemoveAbove130 => ModeRemoveAbove130,
        MsfsNosewheelSteeringMode.FollowProsim => ModeFollowProsim,
        _ => ModeOff,
    };
}

/// <summary>The cap as the web UI sees it. Read only.</summary>
public interface ISteeringCapStatus
{
    SteeringCapStatus Status { get; }

    /// <summary>The steering limit of MSFS is not normal (the state <c>write-mismatch</c>).
    /// Read from memory: no MSFS read.</summary>
    bool LimitNotNormal { get; }

    /// <summary><see cref="LimitNotNormal"/> changed. Raised on a worker thread.</summary>
    event EventHandler? LimitNotNormalChanged;

    /// <summary>The setting (<see cref="SteeringCapStatus.ModeName"/>). Read from memory.</summary>
    string Mode => SteeringCapStatus.ModeOff;

    /// <summary>The limit of the app that is in MSFS now, degrees; null = none. Read from
    /// memory: for the steering recording, 20 times a second.</summary>
    double? LimitDeg => null;
}

/// <summary>The result of "Restore normal steering".</summary>
/// <param name="Outcome"><c>ok</c>, <c>mismatch</c> (MSFS does not have the value),
/// <c>no-sim</c>, <c>tug</c> or <c>failed</c> (the write threw).</param>
public sealed record SteeringRestoreResult(string Outcome, double? FromRad, double ToRad, double? ReadRad)
{
    public bool Ok => Outcome == "ok";
}

/// <summary>The one action the pilot has on the steering limit (rc.22, EB).</summary>
public interface ISteeringCapControl
{
    /// <summary>Writes the session value (180 degrees when none is known) to
    /// <c>NOSEWHEEL MAX STEERING ANGLE</c> and reads it back. Works with the option off.
    /// Never with a tug on the aircraft.</summary>
    Task<SteeringRestoreResult> RestoreNormalAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The shell of the steering cap: reads three MSFS SimVars while the option is on (and, in
/// follow mode, ProSim's nose-wheel angle - read only), keeps the state file and does the
/// one write the cap has - <c>NOSEWHEEL MAX STEERING ANGLE</c> through the sim write
/// allow-list. Owner of that write: this class and no other. With the option off and
/// nothing capped it holds no subscription. It writes nothing to ProSim.
/// </summary>
public sealed class SteeringCapService : IHostedService, ISteeringCapStatus, ISteeringCapControl, IDisposable
{
    /// <summary>How often a read-back is looked at outside the timer (the stop, the button).</summary>
    private static readonly TimeSpan ReadBackPoll = TimeSpan.FromMilliseconds(50);

    /// <summary>The timer: 20 a second, the most follow mode writes. Other modes take each
    /// fourth one (200 ms, as in rc.21).</summary>
    private static readonly TimeSpan Period = SteeringCapCore.FollowWriteEvery;
    private const int SlowEvery = 4;
    private static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(2);

    private readonly IOptionsMonitor<SteeringOptions> _options;
    private readonly ConnectionStatusStore _connections;
    private readonly SteeringCapStateFile _file;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SteeringCapService> _logger;
    private readonly GroundTugWatch _tug;
    private readonly ISimVars? _simVars;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SteeringCapCore _core = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _timer;
    private IDataRefSubscription<double>? _angle;
    private IDataRefSubscription<double>? _speed;
    private IDataRefSubscription<bool>? _onGround;
    private IDataRefSubscription<double>? _prosimNosewheel;
    private readonly IProsimDataRefs? _dataRefs;
    private int _ticking;
    private int _timerCount;

    /// <summary>What the state file says now: null = no file of this run, true = "MSFS can
    /// have any value" (follow mode, a limit that is not normal), false = "the 0 of the app".</summary>
    private bool? _fileUnverified;

    /// <summary>The wait between two looks at a read-back. Given by the tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public bool LimitNotNormal => _core.WriteFault;

    public event EventHandler? LimitNotNormalChanged;

    public SteeringCapService(
        IOptionsMonitor<SteeringOptions> options,
        ConnectionStatusStore connections,
        SteeringCapStateFile file,
        JsonlEventLog eventLog,
        ILogger<SteeringCapService> logger,
        GroundTugWatch tug,
        ISimVars? simVars = null,
        IProsimDataRefs? dataRefs = null)
        : this(options, connections, file, eventLog, logger, tug, simVars, () => DateTimeOffset.UtcNow, dataRefs)
    {
    }

    /// <summary>The clock is given (tests).</summary>
    public SteeringCapService(
        IOptionsMonitor<SteeringOptions> options,
        ConnectionStatusStore connections,
        SteeringCapStateFile file,
        JsonlEventLog eventLog,
        ILogger<SteeringCapService> logger,
        GroundTugWatch tug,
        ISimVars? simVars,
        Func<DateTimeOffset> clock,
        IProsimDataRefs? dataRefs = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(tug);
        ArgumentNullException.ThrowIfNull(clock);
        _options = options;
        _connections = connections;
        _file = file;
        _eventLog = eventLog;
        _logger = logger;
        _tug = tug;
        _simVars = simVars;
        _clock = clock;
        _dataRefs = dataRefs;
        _timer = new Timer(_ => _ = TimerTickAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private MsfsNosewheelSteeringMode ModeNow => _options.CurrentValue.MsfsNosewheelSteering;

    public string Mode => SteeringCapStatus.ModeName(ModeNow);

    public double? LimitDeg => _core.LimitRad is { } limit ? Math.Round(limit * 180.0 / Math.PI, 2) : null;

    /// <summary>Follow mode takes each timer tick; the other modes each fourth.</summary>
    private Task TimerTickAsync()
        => ModeNow == MsfsNosewheelSteeringMode.FollowProsim || Interlocked.Increment(ref _timerCount) % SlowEvery == 0
            ? TickAsync()
            : Task.CompletedTask;

    public SteeringCapStatus Status
    {
        get
        {
            var inputs = Read();
            var state = _core.ForeignSeenRad is not null ? "foreign-writer"
                : _core.WriteFault ? SteeringCapStatus.StateWriteMismatch
                : _core.Capped ? (_core.RestoreDue is not null ? "restore-waits" : inputs.Follow && inputs.Enabled ? SteeringCapStatus.StateFollowing : "capped")
                : !inputs.Enabled ? "off"
                : !inputs.SimConnected ? "no-sim"
                : inputs.CurrentRad is null ? "no-value"
                : _core.SessionRad is { } session && Math.Abs(session) <= SteeringCapCore.EpsilonRad ? "no-angle"
                : "armed";
            return new SteeringCapStatus(
                inputs.Enabled, state, _core.SessionRad, inputs.CurrentRad, _core.ForeignSeenRad, inputs.GroundSpeedKt,
                _core.LastMismatch?.WroteRad, CanRestore: SimConnected && !_tug.Active, Mode: Mode, LimitDeg: LimitDeg);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A state file at the start = the run before left its 0 in MSFS (a crash). The first
        // tick with MSFS connected puts the session value back, if the 0 is still there.
        if (_file.Load() is { } left && double.IsFinite(left.SessionValueRad))
        {
            _core.Recover(left.SessionValueRad, left.RestoreUnverified);
            _logger.LogWarning(
                "Steering cap: an earlier run may have left NOSEWHEEL MAX STEERING ANGLE at {Left}; {Session} rad goes back when MSFS is connected and {Condition}",
                left.RestoreUnverified ? "a wrong value" : "0",
                left.SessionValueRad,
                left.RestoreUnverified ? "does not have that value" : "still has the 0");
        }

        _timer.Change(Period, Period);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (!_core.Busy)
        {
            return;
        }

        _core.RequestRestore(SteeringCapCore.ReasonStop);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(StopBudget);
        try
        {
            // A timer tick that is under way must end first: TickAsync does not run twice at a time.
            while (Volatile.Read(ref _ticking) == 1)
            {
                await Task.Delay(20, budget.Token).ConfigureAwait(false);
            }

            await TickAsync(budget.Token).ConfigureAwait(false);

            // The restore is read back before the app goes (rc.22, EB): the ticks go on
            // until MSFS has the value, for the read-back time at most.
            var waited = TimeSpan.Zero;
            while (_core.Busy && SimConnected && !_tug.Active && waited < SteeringCapCore.ReadBackWithin + SteeringCapCore.ReadBackWithin)
            {
                await Delay(ReadBackPoll, budget.Token).ConfigureAwait(false);
                waited += ReadBackPoll;
                await TickAsync(budget.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // the budget ran out: the state file stays and the next start restores
        }

        if (_core.Busy && _core.KnownSessionRad is { } session)
        {
            // Not back, or not seen back: the next start looks again.
            var unverified = !_core.Capped || _core.WriteFault;
            _file.Save(new SteeringCapState { SessionValueRad = session, CappedAtUtc = _clock(), RestoreUnverified = unverified });
            _logger.LogWarning(
                "Steering cap: the app stops and NOSEWHEEL MAX STEERING ANGLE is not seen back at its session value ({Why}); the next start puts {Session} rad back",
                _core.RestoreDue ?? "the write was not read back", session);
        }
    }

    /// <inheritdoc />
    public async Task<SteeringRestoreResult> RestoreNormalAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var to = _core.KnownSessionRad is { } known && Math.Abs(known) > SteeringCapCore.EpsilonRad ? known : SteeringCapCore.NormalRad;
            if (_simVars is null || !SimConnected)
            {
                return new SteeringRestoreResult("no-sim", null, to, null);
            }

            if (_tug.Active)
            {
                return new SteeringRestoreResult("tug", null, to, null);
            }

            var enabled = ModeNow != MsfsNosewheelSteeringMode.Off;
            _angle ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
            // With the option off the app did not listen: a short wait for the value of now.
            for (var polls = 0; polls < 5 && Known(_angle) is null; polls++)
            {
                await Delay(ReadBackPoll, cancellationToken).ConfigureAwait(false);
            }

            var from = Known(_angle);
            var faultBefore = _core.WriteFault;
            SteeringRestoreResult result;
            try
            {
                await WriteAngleAsync(to, cancellationToken).ConfigureAwait(false);
                double? read = null;
                for (var waited = TimeSpan.Zero; waited <= SteeringCapCore.ReadBackWithin; waited += ReadBackPoll)
                {
                    await Delay(ReadBackPoll, cancellationToken).ConfigureAwait(false);
                    read = Known(_angle);
                    if (read is { } value && Math.Abs(value - to) <= SteeringCapCore.ReadBackToleranceRad)
                    {
                        break;
                    }
                }

                var ok = read is { } seen && Math.Abs(seen - to) <= SteeringCapCore.ReadBackToleranceRad;
                result = new SteeringRestoreResult(ok ? "ok" : "mismatch", from, to, read);
                _core.ManualRestore(to, ok, read, enabled, _clock());
                if (ok)
                {
                    ClearFile();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Restore normal steering: the write failed");
                result = new SteeringRestoreResult("failed", from, to, null);
            }

            _logger.LogInformation(
                "Restore normal steering: NOSEWHEEL MAX STEERING ANGLE {From} rad -> {To} rad, read back {Read} rad ({Outcome})",
                result.FromRad, result.ToRad, result.ReadRad, result.Outcome);
            _eventLog.Record(SteeringCapCore.ManualRestoreEvent, new
            {
                fromRad = Rounded5(result.FromRad),
                toRad = Math.Round(result.ToRad, 5),
                ok = result.Ok,
                readRad = Rounded5(result.ReadRad),
            });
            if (!enabled && !_core.Busy)
            {
                Unsubscribe();
            }

            if (faultBefore != _core.WriteFault)
            {
                RaiseLimitChanged();
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The one write to MSFS this class has: the cap, the release, the retry, the
    /// stop and the button. The value is in radians here and goes out as
    /// <see cref="SteeringCapCore.WriteNumber"/> (the quirk
    /// <see cref="SteeringCapCore.WriteRawDegrees"/>); the read-back is in radians.</summary>
    private Task WriteAngleAsync(double valueRad, CancellationToken cancellationToken)
        => _simVars!.WriteAsync(
            ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle.Name,
            SteeringCapCore.WriteUnit,
            SteeringCapCore.WriteNumber(valueRad),
            cancellationToken);

    private bool SimConnected
        => _simVars is not null
            && _connections.Snapshot().Any(pair => pair.Key == Subsystems.SimConnect && pair.Value == ConnectionState.Connected);

    private void RaiseLimitChanged()
    {
        try
        {
            LimitNotNormalChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Steering cap: a listener of the limit state threw");
        }
    }

    private static double? Rounded5(double? value) => value is { } number && double.IsFinite(number) ? Math.Round(number, 5) : null;

    public void Dispose()
    {
        _timer.Dispose();
        Unsubscribe();
        _gate.Dispose();
    }

    /// <summary>One tick. Public for the tests.</summary>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var inputs = Read();
                var now = _clock();
                var tick = _core.ProcessTick(inputs, now);
                if (tick.Mismatch is { } mismatch)
                {
                    _logger.LogWarning(
                        "Steering cap: the app wrote NOSEWHEEL MAX STEERING ANGLE = {Wrote} rad and MSFS has {Read} rad (write {Attempt})",
                        mismatch.WroteRad, mismatch.ReadRad, mismatch.Attempt);
                    _eventLog.Record(SteeringCapCore.MismatchEvent, new
                    {
                        wroteRad = Math.Round(mismatch.WroteRad, 5),
                        readRad = Math.Round(mismatch.ReadRad, 5),
                        attempt = mismatch.Attempt,
                    });
                }

                if (tick.FaultRaised)
                {
                    // On disk: a stop or a crash now leaves MSFS with a value that is not the session value.
                    SaveFile(_core.SessionRad!.Value, now, unverified: true);
                    _logger.LogWarning(
                        "Steering limit of MSFS is not normal: {Session} rad does not go back. The app writes it again each {Seconds} s on the ground. The pilot can use 'Restore normal steering' (Flight Deck, Steering).",
                        _core.SessionRad, SteeringCapCore.RetryEvery.TotalSeconds);
                    RaiseLimitChanged();
                }

                if (tick.FaultCleared)
                {
                    ClearFile();
                    _logger.LogInformation("Steering limit of MSFS is normal again ({Value} rad)", inputs.CurrentRad);
                    RaiseLimitChanged();
                }

                if (tick.Foreign is { } foreign)
                {
                    ClearFile();
                    _logger.LogWarning(
                        "Steering cap stopped: another program wrote NOSEWHEEL MAX STEERING ANGLE ({Seen} rad; the app expected {Expected} rad). Is RudderFix running? Nothing is restored. Switch the option off and on to start again.",
                        foreign.SeenRad, foreign.ExpectedRad);
                    _eventLog.Record(SteeringCapCore.ForeignEvent, new
                    {
                        expectedRad = Math.Round(foreign.ExpectedRad, 5),
                        seenRad = Math.Round(foreign.SeenRad, 5),
                        wasCapped = foreign.WasCapped,
                        gsKt = Rounded(inputs.GroundSpeedKt),
                    });
                }
                else if (tick.Dropped is { } dropped)
                {
                    ClearFile();
                    _logger.LogInformation("Steering cap: MSFS has its own value again ({Value} rad); nothing to restore ({Reason})", inputs.CurrentRad, dropped);
                    _eventLog.Record(SteeringCapCore.CapEvent, new
                    {
                        state = SteeringCapCore.StateDropped,
                        valueRad = inputs.CurrentRad,
                        gsKt = Rounded(inputs.GroundSpeedKt),
                        reason = dropped,
                    });
                }
                else if (tick.Dropped is null && tick.Write is { } write)
                {
                    var limit = write.State is SteeringCapCore.StateCapped or SteeringCapCore.StateFollow;
                    if (limit && _fileUnverified != (inputs.Follow || _fileUnverified == true))
                    {
                        // The file first: a crash between the two leaves a file and the session
                        // value, and the next start finds no 0 and drops it. In follow mode the
                        // limit changes 10 times a second: the file says "MSFS can have any
                        // value" one time, and the next start puts the session value back
                        // unless MSFS has it.
                        SaveFile(_core.SessionRad!.Value, now, unverified: inputs.Follow);
                    }

                    await WriteAngleAsync(write.ValueRad, cancellationToken).ConfigureAwait(false);
                    _core.Written(write, now);
                    if (!limit && !_core.WriteFault)
                    {
                        ClearFile();
                    }

                    if (write.State == SteeringCapCore.StateFollow)
                    {
                        // 10 a second: no event and no INFO line for each. steering.follow has the state.
                        _logger.LogDebug(
                            "Steering follow: NOSEWHEEL MAX STEERING ANGLE = {Value} rad at {Speed} kt (ProSim nose wheel {Nosewheel} deg)",
                            write.ValueRad, inputs.GroundSpeedKt, inputs.ProsimNosewheelDeg);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Steering cap {State}: NOSEWHEEL MAX STEERING ANGLE = {Value} rad at {Speed} kt ({Reason})",
                            write.State, write.ValueRad, inputs.GroundSpeedKt, write.Reason);
                        _eventLog.Record(SteeringCapCore.CapEvent, new
                        {
                            state = write.State,
                            valueRad = Math.Round(write.ValueRad, 5),
                            gsKt = Rounded(inputs.GroundSpeedKt),
                            reason = write.Reason,
                        });
                    }
                }

                if (_core.FollowReport(inputs, now) is { } report)
                {
                    if (report.State != SteeringCapCore.FollowStateFollowing || _lastFollowLogged != report.State)
                    {
                        _logger.LogInformation(
                            "Steering follow {State}: MSFS limit {Limit} deg, ProSim nose wheel {Nosewheel} deg, {Speed} kt",
                            report.State, report.LimitDeg, report.ProsimNosewheelDeg, inputs.GroundSpeedKt);
                    }

                    _lastFollowLogged = report.State;
                    _eventLog.Record(SteeringCapCore.FollowEvent, new
                    {
                        state = report.State,
                        limitDeg = report.LimitDeg,
                        prosimNwDeg = report.ProsimNosewheelDeg is { } nosewheel ? Math.Round(nosewheel, 2) : (double?)null,
                        gsKt = Rounded(inputs.GroundSpeedKt),
                    });
                }

                if (!inputs.Enabled && !_core.Busy)
                {
                    Unsubscribe();
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The write failed: the core did not change state and the next tick tries again.
            _logger.LogWarning(ex, "Steering cap: tick failed");
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private string? _lastFollowLogged;

    private void SaveFile(double sessionRad, DateTimeOffset now, bool unverified)
    {
        _file.Save(new SteeringCapState { SessionValueRad = sessionRad, CappedAtUtc = now, RestoreUnverified = unverified });
        _fileUnverified = unverified;
    }

    private void ClearFile()
    {
        _file.Clear();
        _fileUnverified = null;
    }

    private SteeringCapInputs Read()
    {
        var options = _options.CurrentValue;
        var enabled = options.MsfsNosewheelSteering != MsfsNosewheelSteeringMode.Off;
        var follow = options.MsfsNosewheelSteering == MsfsNosewheelSteeringMode.FollowProsim;
        var connected = SimConnected;
        if (_simVars is null || (!enabled && !_core.Busy))
        {
            return new SteeringCapInputs(enabled, connected, null, null, false, null);
        }

        _angle ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
        _speed ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.GroundVelocity);
        _onGround ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.SimOnGround);
        bool? ground = _onGround is { IsStale: false, RawValue: not null } ? _onGround.Value : null;
        if (follow && _dataRefs is not null)
        {
            // Read only: the angle ProSim computes for the A320 nose wheel.
            _prosimNosewheel ??= _dataRefs.Subscribe(ProsimDataRefNames.FcNosewheel);
        }
        else if (_prosimNosewheel is not null)
        {
            _prosimNosewheel.Dispose();
            _prosimNosewheel = null;
        }

        var prosimConnected = _connections.Snapshot().Any(pair => pair.Key == Subsystems.Prosim && pair.Value == ConnectionState.Connected);
        return new SteeringCapInputs(
            enabled,
            connected,
            connected ? ground : null,
            connected ? Known(_speed) : null,
            _tug.Active,
            connected ? Known(_angle) : null,
            follow,
            follow && prosimConnected ? Known(_prosimNosewheel) : null,
            options.EffectiveFollowMarginDegrees);
    }

    private static double? Rounded(double? value) => value is { } number ? Math.Round(number, 1) : null;

    private static double? Known(IDataRefSubscription<double>? subscription)
        => subscription is { IsStale: false, RawValue: not null } && double.IsFinite(subscription.Value) ? subscription.Value : null;

    private void Unsubscribe()
    {
        _angle?.Dispose();
        _speed?.Dispose();
        _onGround?.Dispose();
        _prosimNosewheel?.Dispose();
        _prosimNosewheel = null;
        _angle = null;
        _speed = null;
        _onGround = null;
    }
}
