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
public sealed record SteeringCapInputs(
    bool Enabled,
    bool SimConnected,
    bool? OnGround,
    double? GroundSpeedKt,
    bool TugActive,
    double? CurrentRad);

/// <summary>A write the core asks the shell to do.</summary>
/// <param name="State"><c>capped</c> (0 is written), <c>released</c> (below 120 kt: the
/// session value is back) or <c>restored</c> (a stop path: the session value is back).</param>
/// <param name="Attempt">1 = the first write of this value; 2 and more = a write again after
/// MSFS did not have the value (rc.22, EB).</param>
public sealed record SteeringCapWrite(double ValueRad, string State, string Reason, int Attempt = 1);

/// <summary>MSFS did not have the value the app wrote (rc.22, EB).</summary>
public sealed record SteeringCapMismatch(double WroteRad, double ReadRad, int Attempt);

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

    /// <summary>A write of the app that is not read back yet.</summary>
    private sealed record PendingWrite(SteeringCapWrite Write, double? BeforeRad, DateTimeOffset AtUtc);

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

    /// <summary>True while the 0 of the app is in MSFS (as far as the app knows).</summary>
    public bool Capped { get; private set; }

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
            if (Capped || (unchecked_ is not null && unchecked_.Write.State != StateCapped))
            {
                if (!Capped)
                {
                    // The restore was written and not seen: it is due again, unless MSFS has it.
                    Capped = true;
                    _restoreUnverified = true;
                    _expectedRad = null;
                }

                // With the limit not normal the app does not know what MSFS has.
                _restoreUnverified |= WriteFault;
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
            if (Math.Abs(current - target) <= ReadBackToleranceRad)
            {
                // Read back: the write is in MSFS.
                _pending = null;
                _expectedRad = current;
                if (WriteFault && Math.Abs(current - session) <= ReadBackToleranceRad)
                {
                    ClearFault();
                    return SteeringCapTick.None with { FaultCleared = true };
                }
            }
            else
            {
                var stillTheOldValue = pending.BeforeRad is { } before && Math.Abs(current - before) <= EpsilonRad;
                if (stillTheOldValue && now - pending.AtUtc < ReadBackWithin)
                {
                    return SteeringCapTick.None; // MSFS has not sent the new value yet
                }

                _pending = null;
                mismatch = new SteeringCapMismatch(target, current, pending.Write.Attempt);
                LastMismatch = mismatch;
                if (pending.Write.Attempt == 1 && !WriteFault && !inputs.TugActive)
                {
                    // Right after a write of the app this is no other program: one more time.
                    return SteeringCapTick.None with { Mismatch = mismatch, Write = pending.Write with { Attempt = 2 } };
                }

                if (pending.Write.State == StateCapped && !WriteFault && Math.Abs(current - session) <= ReadBackToleranceRad)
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
        else if (!WriteFault && _expectedRad is { } expected && Math.Abs(current - expected) > EpsilonRad)
        {
            // No write of the app before this change: another program wrote the value.
            var wasCapped = Capped;
            Forget();
            ForeignSeenRad = current;
            return new SteeringCapTick(null, new SteeringCapForeign(expected, current, wasCapped), null);
        }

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

        if (Capped)
        {
            RestoreDue ??= inputs.OnGround == true && inputs.GroundSpeedKt < ReleaseBelowKt ? ReasonBelow120 : null;
            if (RestoreDue is not { } reason || inputs.TugActive)
            {
                return SteeringCapTick.None;
            }

            return new SteeringCapTick(
                new SteeringCapWrite(session, reason == ReasonBelow120 ? StateReleased : StateRestored, reason), null, null);
        }

        if (inputs.OnGround == true && inputs.GroundSpeedKt < ReleaseBelowKt)
        {
            _capBlocked = false; // a new take-off is a new try
        }

        // A session value of 0 leaves nothing to cap (and nothing the app could put back).
        // A write that is not read back yet is waited for. After a limit that was not normal
        // there is no new cap before the aircraft was below 120 kt on the ground.
        if (!inputs.Enabled || inputs.TugActive || _pending is not null || _capBlocked || _stopping || Math.Abs(session) <= EpsilonRad)
        {
            return SteeringCapTick.None;
        }

        var why = inputs.OnGround == false ? ReasonAirborne
            : inputs.OnGround == true && inputs.GroundSpeedKt > CapAboveKt ? ReasonAbove130
            : null;
        return why is null ? SteeringCapTick.None : new SteeringCapTick(new SteeringCapWrite(0, StateCapped, why), null, null);
    }

    /// <summary>The shell did the write.</summary>
    public void Written(SteeringCapWrite write, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(write);
        _pending = new PendingWrite(write, _lastReadRad, now);
        _expectedRad = write.ValueRad;
        _lostSight = false;
        _restoreUnverified = false;
        if (WriteFault)
        {
            // Still not normal until the read-back says so.
            _nextRetryUtc = now + RetryEvery;
            return;
        }

        Capped = write.State == StateCapped;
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
/// <c>armed</c>, <c>capped</c>, <c>restore-waits</c>, <c>foreign-writer</c>,
/// <c>write-mismatch</c> (the limit is not normal: a write of the app did not arrive as written).</param>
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
    bool CanRestore = false)
{
    public const string StateWriteMismatch = "write-mismatch";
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
/// The shell of the steering cap: reads three MSFS SimVars while the option is on, keeps the
/// state file and does the one write the cap has - <c>NOSEWHEEL MAX STEERING ANGLE</c>
/// through the sim write allow-list. Owner of that write: this class and no other. With the
/// option off and nothing capped it holds no subscription.
/// </summary>
public sealed class SteeringCapService : IHostedService, ISteeringCapStatus, ISteeringCapControl, IDisposable
{
    /// <summary>How often a read-back is looked at outside the timer (the stop, the button).</summary>
    private static readonly TimeSpan ReadBackPoll = TimeSpan.FromMilliseconds(50);

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(200);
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
    private int _ticking;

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
        ISimVars? simVars = null)
        : this(options, connections, file, eventLog, logger, tug, simVars, () => DateTimeOffset.UtcNow)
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
        Func<DateTimeOffset> clock)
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
        _timer = new Timer(_ => _ = TickAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public SteeringCapStatus Status
    {
        get
        {
            var inputs = Read();
            var state = _core.ForeignSeenRad is not null ? "foreign-writer"
                : _core.WriteFault ? SteeringCapStatus.StateWriteMismatch
                : _core.Capped ? (_core.RestoreDue is null ? "capped" : "restore-waits")
                : !inputs.Enabled ? "off"
                : !inputs.SimConnected ? "no-sim"
                : inputs.CurrentRad is null ? "no-value"
                : _core.SessionRad is { } session && Math.Abs(session) <= SteeringCapCore.EpsilonRad ? "no-angle"
                : "armed";
            return new SteeringCapStatus(
                inputs.Enabled, state, _core.SessionRad, inputs.CurrentRad, _core.ForeignSeenRad, inputs.GroundSpeedKt,
                _core.LastMismatch?.WroteRad, CanRestore: SimConnected && !_tug.Active);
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

            var enabled = _options.CurrentValue.RemoveHighSpeedNosewheelSteering;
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
                    _file.Clear();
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
                    _file.Save(new SteeringCapState { SessionValueRad = _core.SessionRad!.Value, CappedAtUtc = now, RestoreUnverified = true });
                    _logger.LogWarning(
                        "Steering limit of MSFS is not normal: {Session} rad does not go back. The app writes it again each {Seconds} s on the ground. The pilot can use 'Restore normal steering' (Flight Deck, Steering).",
                        _core.SessionRad, SteeringCapCore.RetryEvery.TotalSeconds);
                    RaiseLimitChanged();
                }

                if (tick.FaultCleared)
                {
                    _file.Clear();
                    _logger.LogInformation("Steering limit of MSFS is normal again ({Value} rad)", inputs.CurrentRad);
                    RaiseLimitChanged();
                }

                if (tick.Foreign is { } foreign)
                {
                    _file.Clear();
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
                    _file.Clear();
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
                    if (write.State == SteeringCapCore.StateCapped)
                    {
                        // The file first: a crash between the two leaves a file and the session
                        // value, and the next start finds no 0 and drops it.
                        _file.Save(new SteeringCapState { SessionValueRad = _core.SessionRad!.Value, CappedAtUtc = now });
                    }

                    await WriteAngleAsync(write.ValueRad, cancellationToken).ConfigureAwait(false);
                    _core.Written(write, now);
                    if (write.State != SteeringCapCore.StateCapped && !_core.WriteFault)
                    {
                        _file.Clear();
                    }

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

    private SteeringCapInputs Read()
    {
        var enabled = _options.CurrentValue.RemoveHighSpeedNosewheelSteering;
        var connected = SimConnected;
        if (_simVars is null || (!enabled && !_core.Busy))
        {
            return new SteeringCapInputs(enabled, connected, null, null, false, null);
        }

        _angle ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
        _speed ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.GroundVelocity);
        _onGround ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.SimOnGround);
        bool? ground = _onGround is { IsStale: false, RawValue: not null } ? _onGround.Value : null;
        return new SteeringCapInputs(
            enabled,
            connected,
            connected ? ground : null,
            connected ? Known(_speed) : null,
            _tug.Active,
            connected ? Known(_angle) : null);
    }

    private static double? Rounded(double? value) => value is { } number ? Math.Round(number, 1) : null;

    private static double? Known(IDataRefSubscription<double>? subscription)
        => subscription is { IsStale: false, RawValue: not null } && double.IsFinite(subscription.Value) ? subscription.Value : null;

    private void Unsubscribe()
    {
        _angle?.Dispose();
        _speed?.Dispose();
        _onGround?.Dispose();
        _angle = null;
        _speed = null;
        _onGround = null;
    }
}
