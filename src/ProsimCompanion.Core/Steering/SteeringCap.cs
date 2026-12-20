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
public sealed record SteeringCapWrite(double ValueRad, string State, string Reason);

/// <summary>Another program wrote the SimVar.</summary>
public sealed record SteeringCapForeign(double ExpectedRad, double SeenRad, bool WasCapped);

/// <summary>What one tick asks for: at most one of the three.</summary>
/// <param name="Dropped">The cap was let go with no write (MSFS has its own value again); the reason.</param>
public sealed record SteeringCapTick(SteeringCapWrite? Write, SteeringCapForeign? Foreign, string? Dropped)
{
    public static readonly SteeringCapTick None = new(null, null, null);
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
/// <item>Foreign writer: the value is neither the one the app expects nor, for
/// <see cref="Grace"/> after a write of the app, the one from before that write. The cap
/// stops, writes nothing more and restores nothing, until the option is switched off and on.</item>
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

    /// <summary>After a write of the app the value from before it may still be read.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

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

    private double? _expectedRad;
    private double? _beforeWriteRad;
    private DateTimeOffset? _writtenAtUtc;
    private bool _lostSight;

    /// <summary>The value read at the start of the session; null = not read yet.</summary>
    public double? SessionRad { get; private set; }

    /// <summary>True while the 0 of the app is in MSFS (as far as the app knows).</summary>
    public bool Capped { get; private set; }

    /// <summary>Why a restore is due; null = none is due.</summary>
    public string? RestoreDue { get; private set; }

    /// <summary>Another program wrote the SimVar: the value it wrote. Null = no such fault.</summary>
    public double? ForeignSeenRad { get; private set; }

    /// <summary>A state file of an earlier run: the 0 of the app may still be in MSFS.</summary>
    public void Recover(double sessionRad)
    {
        SessionRad = sessionRad;
        Capped = true;
        RestoreDue = ReasonStartupRecovery;
        _lostSight = true;
        _expectedRad = 0;
    }

    /// <summary>The stop of the app: the restore is due now.</summary>
    public void RequestRestore(string reason)
    {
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
            if (!Capped)
            {
                Forget();
                return SteeringCapTick.None;
            }

            RestoreDue ??= ReasonOptionOff;
        }
        else if (ForeignSeenRad is not null)
        {
            return SteeringCapTick.None;
        }

        if (!inputs.SimConnected)
        {
            if (Capped)
            {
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

        if (Capped && _lostSight)
        {
            _lostSight = false;
            if (Math.Abs(current) > EpsilonRad)
            {
                // MSFS was away (or the app was): it has its own value again. Nothing to put back.
                var reason = RestoreDue ?? ReasonSimDisconnect;
                Forget();
                SessionRad = current;
                _expectedRad = current;
                return new SteeringCapTick(null, null, reason);
            }
        }

        if (SessionRad is null)
        {
            SessionRad = current;
            _expectedRad = current;
        }

        if (_expectedRad is { } expected && Math.Abs(current - expected) > EpsilonRad)
        {
            var inGrace = _writtenAtUtc is { } at && now - at < Grace
                && _beforeWriteRad is { } before && Math.Abs(current - before) <= EpsilonRad;
            if (!inGrace)
            {
                var wasCapped = Capped;
                Forget();
                ForeignSeenRad = current;
                return new SteeringCapTick(null, new SteeringCapForeign(expected, current, wasCapped), null);
            }
        }

        var session = SessionRad.Value;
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

        // A session value of 0 leaves nothing to cap (and nothing the app could put back).
        if (!inputs.Enabled || inputs.TugActive || Math.Abs(session) <= EpsilonRad)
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
        _beforeWriteRad = _expectedRad;
        _expectedRad = write.ValueRad;
        _writtenAtUtc = now;
        Capped = write.State == StateCapped;
        RestoreDue = null;
        _lostSight = false;
    }

    private void Forget()
    {
        SessionRad = null;
        Capped = false;
        RestoreDue = null;
        _expectedRad = null;
        _beforeWriteRad = null;
        _writtenAtUtc = null;
        _lostSight = false;
    }
}

/// <summary>The cap's state on disk: what to put back after a crash.</summary>
public sealed class SteeringCapState
{
    public double SessionValueRad { get; set; }

    public DateTimeOffset CappedAtUtc { get; set; }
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
/// <c>armed</c>, <c>capped</c>, <c>restore-waits</c>, <c>foreign-writer</c>.</param>
public sealed record SteeringCapStatus(
    bool Enabled,
    string State,
    double? SessionRad,
    double? CurrentRad,
    double? ForeignSeenRad,
    double? GroundSpeedKt);

/// <summary>The cap as the web UI sees it. Read only.</summary>
public interface ISteeringCapStatus
{
    SteeringCapStatus Status { get; }
}

/// <summary>
/// The shell of the steering cap: reads three MSFS SimVars while the option is on, keeps the
/// state file and does the one write the cap has - <c>NOSEWHEEL MAX STEERING ANGLE</c>
/// through the sim write allow-list. Owner of that write: this class and no other. With the
/// option off and nothing capped it holds no subscription.
/// </summary>
public sealed class SteeringCapService : IHostedService, ISteeringCapStatus, IDisposable
{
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
                : _core.Capped ? (_core.RestoreDue is null ? "capped" : "restore-waits")
                : !inputs.Enabled ? "off"
                : !inputs.SimConnected ? "no-sim"
                : inputs.CurrentRad is null ? "no-value"
                : _core.SessionRad is { } session && Math.Abs(session) <= SteeringCapCore.EpsilonRad ? "no-angle"
                : "armed";
            return new SteeringCapStatus(inputs.Enabled, state, _core.SessionRad, inputs.CurrentRad, _core.ForeignSeenRad, inputs.GroundSpeedKt);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A state file at the start = the run before left its 0 in MSFS (a crash). The first
        // tick with MSFS connected puts the session value back, if the 0 is still there.
        if (_file.Load() is { } left && double.IsFinite(left.SessionValueRad))
        {
            _core.Recover(left.SessionValueRad);
            _logger.LogWarning(
                "Steering cap: an earlier run may have left NOSEWHEEL MAX STEERING ANGLE at 0; {Session} rad goes back when MSFS is connected and still has the 0",
                left.SessionValueRad);
        }

        _timer.Change(Period, Period);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (!_core.Capped)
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
        }
        catch (OperationCanceledException)
        {
            // the budget ran out: the state file stays and the next start restores
        }

        if (_core.Capped)
        {
            _logger.LogWarning(
                "Steering cap: the app stops and NOSEWHEEL MAX STEERING ANGLE is still 0 ({Why}); the next start puts {Session} rad back",
                _core.RestoreDue, _core.SessionRad);
        }
    }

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
                else if (tick.Write is { } write)
                {
                    if (write.State == SteeringCapCore.StateCapped)
                    {
                        // The file first: a crash between the two leaves a file and the session
                        // value, and the next start finds no 0 and drops it.
                        _file.Save(new SteeringCapState { SessionValueRad = _core.SessionRad!.Value, CappedAtUtc = now });
                    }

                    await _simVars!.WriteAsync(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle.Name, write.ValueRad, cancellationToken).ConfigureAwait(false);
                    _core.Written(write, now);
                    if (write.State != SteeringCapCore.StateCapped)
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

                if (!inputs.Enabled && !_core.Capped)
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
        var connected = _simVars is not null
            && _connections.Snapshot().Any(pair => pair.Key == Subsystems.SimConnect && pair.Value == ConnectionState.Connected);
        if (_simVars is null || (!enabled && !_core.Capped))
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
