using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;

namespace ProsimCompanion.Core.Diagnostics;

/// <summary>One reading of every steering value; a missing value has no entry.</summary>
/// <param name="Values">Field name to value, in the order of the event.</param>
public sealed record SteeringReading(IReadOnlyDictionary<string, double> Values)
{
    public double? Get(string field) => Values.TryGetValue(field, out var value) ? value : null;
}

/// <summary>NOSEWHEEL MAX STEERING ANGLE changed between two ticks.</summary>
public sealed record SteeringMaxAngleChange(double FromRad, double ToRad);

/// <summary>What one tick asks for.</summary>
/// <param name="Sample">Write a <c>steering.sample</c> now.</param>
/// <param name="RateHz">10 or 1 while in the window; 0 outside it.</param>
/// <param name="MaxAngleChange">Write a <c>steering.max-angle-changed</c> now; null = none.</param>
public sealed record SteeringTick(bool Sample, int RateHz, SteeringMaxAngleChange? MaxAngleChange)
{
    public static readonly SteeringTick None = new(false, 0, null);
}

/// <summary>
/// Pure core of the nose-wheel steering probe (rc.20, CL). The owner wants an own replacement
/// for the forum tool "RudderFix", which writes the MSFS SimVar NOSEWHEEL MAX STEERING ANGLE
/// every frame and, with ProSim, limited the tiller to about 7.5 degrees. Before the app
/// writes anything it needs facts: which MSFS input carries ProSim's tiller, what the angle
/// limit reads, and who else writes it. This core decides when a sample is due; it reads
/// nothing and writes nothing itself.
/// <list type="bullet">
/// <item>Samples only on the ground and for <see cref="AfterLiftOff"/> after lift-off.</item>
/// <item>Ten a second while the ground speed is above <see cref="MovingKt"/> or an input
/// moved since the tick before; else one a second.</item>
/// <item>A change of the angle limit is reported at any time the probe is on: this app never
/// writes it, so a change is another writer or the aircraft model.</item>
/// </list>
/// </summary>
public sealed class SteeringProbeCore
{
    public const string SampleEvent = "steering.sample";
    public const string MaxAngleEvent = "steering.max-angle-changed";

    public const string OnGround = "onGround";
    public const string GroundSpeedKt = "groundSpeedKt";
    public const string MaxAngleRad = "nosewheelMaxSteeringAngleRad";

    /// <summary>Above this ground speed the aircraft "moves".</summary>
    public const double MovingKt = 0.5;

    /// <summary>An input must move by more than this to count (the inputs read -1 to +1, or degrees).</summary>
    public const double InputEpsilon = 0.001;

    /// <summary>The angle limit must move by more than this, radians (0.03 degrees).</summary>
    public const double MaxAngleEpsilonRad = 0.0005;

    public static readonly TimeSpan AfterLiftOff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FastPeriod = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan SlowPeriod = TimeSpan.FromSeconds(1);

    // A timer tick comes a few milliseconds early or late: a sample is due a little before its time.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(15);

    /// <summary>The fields that are pilot inputs: a move of one of them asks for the fast rate.</summary>
    public static readonly IReadOnlyList<string> InputFields =
    [
        "steerInputControl", "rudderPosition", "rudderPedalIndicator",
        "prosimTillerCaptain", "prosimTillerFo", "prosimTillerTotal",
        "prosimRudderTotal", "prosimYaw", "prosimRudderPedals", "prosimTillerCaptainPosition",
    ];

    private readonly Dictionary<string, double> _lastInputs = new(StringComparer.Ordinal);
    private double? _lastMaxAngleRad;
    private bool _wasOnGround;
    private DateTimeOffset? _liftOffAtUtc;
    private DateTimeOffset? _lastSampleAtUtc;

    /// <summary>Forget everything: the option went off.</summary>
    public void Reset()
    {
        _lastInputs.Clear();
        _lastMaxAngleRad = null;
        _wasOnGround = false;
        _liftOffAtUtc = null;
        _lastSampleAtUtc = null;
    }

    public SteeringTick ProcessTick(bool enabled, SteeringReading reading, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (!enabled)
        {
            Reset();
            return SteeringTick.None;
        }

        SteeringMaxAngleChange? change = null;
        if (reading.Get(MaxAngleRad) is { } angle)
        {
            // The first value is the base line, not a change.
            if (_lastMaxAngleRad is { } before && Math.Abs(angle - before) > MaxAngleEpsilonRad)
            {
                change = new SteeringMaxAngleChange(before, angle);
            }

            _lastMaxAngleRad = angle;
        }

        var inputMoved = InputMoved(reading);
        var onGround = reading.Get(OnGround) is { } flag ? flag >= 0.5 : (bool?)null;
        if (onGround == true)
        {
            _wasOnGround = true;
            _liftOffAtUtc = null;
        }
        else if (onGround == false && _wasOnGround)
        {
            _wasOnGround = false;
            _liftOffAtUtc = now;
        }

        // No "on ground" value at all (no sim link) = not in the window: nothing is guessed.
        var inWindow = onGround == true || (onGround == false && _liftOffAtUtc is { } lift && now - lift < AfterLiftOff);
        if (!inWindow)
        {
            _lastSampleAtUtc = null;
            return new SteeringTick(false, 0, change);
        }

        var fast = inputMoved || (reading.Get(GroundSpeedKt) is { } speed && speed > MovingKt);
        var period = fast ? FastPeriod : SlowPeriod;
        var due = _lastSampleAtUtc is not { } last || now - last >= period - Slack;
        if (due)
        {
            _lastSampleAtUtc = now;
        }

        return new SteeringTick(due, fast ? 10 : 1, change);
    }

    private bool InputMoved(SteeringReading reading)
    {
        var moved = false;
        foreach (var field in InputFields)
        {
            if (reading.Get(field) is not { } value)
            {
                continue;
            }

            if (_lastInputs.TryGetValue(field, out var before) && Math.Abs(value - before) > InputEpsilon)
            {
                moved = true;
            }

            _lastInputs[field] = value;
        }

        return moved;
    }
}

/// <summary>
/// The shell of the steering probe: subscribes to the MSFS SimVars and the ProSim datarefs
/// while <c>diagnostics.recordSteeringSamples</c> is on, and writes the events the core asks
/// for. With the option off it holds no subscription. It has no write path: neither
/// <see cref="ISimVars.WriteAsync"/> nor a ProSim write is ever called from here.
/// Degrade, not fail: with no sim link or no ProSim the missing values are left out.
/// </summary>
public sealed class SteeringProbeService : IHostedService, IDisposable
{
    private static readonly TimeSpan Period = SteeringProbeCore.FastPeriod;

    private readonly IOptionsMonitor<DiagnosticsOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SteeringProbeService> _logger;
    private readonly ISimVars? _simVars;
    private readonly IProsimDataRefs? _dataRefs;
    private readonly SteeringProbeCore _core = new();
    private readonly Timer _timer;
    private readonly object _gate = new();
    private List<(string Field, IDataRefSubscription Subscription)>? _subscriptions;
    private bool _subscribeFailed;
    private int _ticking;

    /// <summary>The steering cap, for the two fields <c>capMode</c> and <c>capLimitDeg</c>
    /// (rc.22, EC). Read from its memory only.</summary>
    private readonly Steering.ISteeringCapStatus? _cap;

    public SteeringProbeService(
        IOptionsMonitor<DiagnosticsOptions> options,
        JsonlEventLog eventLog,
        ILogger<SteeringProbeService> logger,
        ISimVars? simVars = null,
        IProsimDataRefs? dataRefs = null,
        Steering.ISteeringCapStatus? cap = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _cap = cap;
        _options = options;
        _eventLog = eventLog;
        _logger = logger;
        _simVars = simVars;
        _dataRefs = dataRefs;
        _timer = new Timer(_ => Tick(DateTimeOffset.UtcNow), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Period, Period);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer.Dispose();
        Unsubscribe();
    }

    /// <summary>One tick. Public for the tests, which drive the clock.</summary>
    public void Tick(DateTimeOffset now)
    {
        // A slow tick must not pile up behind itself.
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            if (!_options.CurrentValue.RecordSteeringSamples)
            {
                Unsubscribe();
                _core.Reset();
                return;
            }

            var reading = Read();
            var tick = _core.ProcessTick(true, reading, now);
            if (tick.MaxAngleChange is { } change)
            {
                _eventLog.Record(SteeringProbeCore.MaxAngleEvent, new
                {
                    fromRad = Math.Round(change.FromRad, 5),
                    toRad = Math.Round(change.ToRad, 5),
                    fromDeg = Math.Round(change.FromRad * 180.0 / Math.PI, 2),
                    toDeg = Math.Round(change.ToRad * 180.0 / Math.PI, 2),
                    onGround = reading.Get(SteeringProbeCore.OnGround) is { } g ? g >= 0.5 : (bool?)null,
                    groundSpeedKt = reading.Get(SteeringProbeCore.GroundSpeedKt),
                    steerInputControl = reading.Get("steerInputControl"),
                    rudderPosition = reading.Get("rudderPosition"),
                    prosimTillerTotal = reading.Get("prosimTillerTotal"),
                    prosimRudderTotal = reading.Get("prosimRudderTotal"),
                });
            }

            if (tick.Sample)
            {
                var payload = new Dictionary<string, object>(reading.Values.Count + 2, StringComparer.Ordinal)
                {
                    ["rateHz"] = tick.RateHz,
                };
                foreach (var (field, value) in reading.Values)
                {
                    payload[field] = field == SteeringProbeCore.OnGround ? value >= 0.5 : value;
                }

                if (reading.Get(SteeringProbeCore.MaxAngleRad) is { } rad)
                {
                    payload["nosewheelMaxSteeringAngleDeg"] = Math.Round(rad * 180.0 / Math.PI, 2);
                }

                if (_cap is not null)
                {
                    // rc.22, EC: what the app does with the limit at this sample.
                    payload["capMode"] = _cap.Mode;
                    if (_cap.LimitDeg is { } limitDeg)
                    {
                        payload["capLimitDeg"] = limitDeg;
                    }
                }

                _eventLog.Record(SteeringProbeCore.SampleEvent, payload);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Steering probe: tick failed");
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private SteeringReading Read()
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (field, subscription) in Subscriptions())
        {
            if (subscription.IsStale || subscription.RawValue is not { } raw)
            {
                continue;
            }

            try
            {
                var number = raw is bool flag ? (flag ? 1.0 : 0.0) : Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
                if (double.IsFinite(number))
                {
                    values[field] = Math.Round(number, 5);
                }
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                // a value of a kind that is not a number: left out
            }
        }

        return new SteeringReading(values);
    }

    private List<(string Field, IDataRefSubscription Subscription)> Subscriptions()
    {
        lock (_gate)
        {
            if (_subscriptions is not null || _subscribeFailed)
            {
                return _subscriptions ?? [];
            }

            var list = new List<(string, IDataRefSubscription)>();
            try
            {
                if (_simVars is not null)
                {
                    list.Add(("steerInputControl", _simVars.Subscribe(ProsimDataRefNames.SimVars.SteerInputControl)));
                    list.Add(("rudderPosition", _simVars.Subscribe(ProsimDataRefNames.SimVars.RudderPosition)));
                    list.Add(("rudderPedalIndicator", _simVars.Subscribe(ProsimDataRefNames.SimVars.RudderPedalIndicator)));
                    list.Add(("gearCenterSteerAngleDeg", _simVars.Subscribe(ProsimDataRefNames.SimVars.GearCenterSteerAngle)));
                    list.Add(("gearCenterSteerAnglePct", _simVars.Subscribe(ProsimDataRefNames.SimVars.GearCenterSteerAnglePct)));
                    list.Add((SteeringProbeCore.MaxAngleRad, _simVars.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle)));
                    list.Add((SteeringProbeCore.GroundSpeedKt, _simVars.Subscribe(ProsimDataRefNames.SimVars.GroundVelocity)));
                    list.Add((SteeringProbeCore.OnGround, _simVars.Subscribe(ProsimDataRefNames.SimVars.SimOnGround)));
                    list.Add(("n1Engine1", _simVars.Subscribe(ProsimDataRefNames.SimVars.TurbEngN1Engine1)));
                    list.Add(("n1Engine2", _simVars.Subscribe(ProsimDataRefNames.SimVars.TurbEngN1Engine2)));
                }

                if (_dataRefs is not null)
                {
                    list.Add(("prosimTillerCaptain", _dataRefs.Subscribe(ProsimDataRefNames.FcInputTillerCaptain)));
                    list.Add(("prosimTillerFo", _dataRefs.Subscribe(ProsimDataRefNames.FcInputTillerFo)));
                    list.Add(("prosimTillerTotal", _dataRefs.Subscribe(ProsimDataRefNames.FcInputTillerTotal)));
                    list.Add(("prosimRudderTotal", _dataRefs.Subscribe(ProsimDataRefNames.FcInputRudderTotal)));
                    list.Add(("prosimYaw", _dataRefs.Subscribe(ProsimDataRefNames.FcInputYaw with { Tier = DataRefTier.Critical })));
                    list.Add(("prosimRudderPedals", _dataRefs.Subscribe(new DataRef<double>(ProsimDataRefNames.FcRudderNum, DataRefTier.Critical, 0.0))));
                    list.Add(("prosimTillerCaptainPosition", _dataRefs.Subscribe(ProsimDataRefNames.FcCaptTillerNum)));
                    list.Add(("prosimNosewheelDeg", _dataRefs.Subscribe(ProsimDataRefNames.FcNosewheel)));
                    list.Add(("prosimPedalDisconnectCaptain", _dataRefs.Subscribe(ProsimDataRefNames.FcCaptTillerPedalDisconnect)));
                    list.Add(("prosimPedalDisconnectFo", _dataRefs.Subscribe(ProsimDataRefNames.FcFoTillerPedalDisconnect)));
                    list.Add(("prosimAntiSkidNws", _dataRefs.Subscribe(ProsimDataRefNames.FcMipAntiSkid)));
                    list.Add(("prosimNwsOnGreen", _dataRefs.Subscribe(ProsimDataRefNames.HydNwsOnGreen)));
                    list.Add(("prosimNwsInop", _dataRefs.Subscribe(ProsimDataRefNames.GateNwsInop)));
                    list.Add(("prosimGroundRudderSensitivity", _dataRefs.Subscribe(ProsimDataRefNames.FbwGroundRudderSensitivity)));
                }

                _subscriptions = list;
                _logger.LogInformation("Steering probe on: {Count} values are read (read-only)", list.Count);
            }
            catch (Exception ex)
            {
                _subscribeFailed = true;
                foreach (var (_, subscription) in list)
                {
                    (subscription as IDisposable)?.Dispose();
                }

                _logger.LogWarning(ex, "Steering probe: the subscriptions failed — no steering samples in this session");
            }

            return _subscriptions ?? [];
        }
    }

    private void Unsubscribe()
    {
        lock (_gate)
        {
            if (_subscriptions is null)
            {
                _subscribeFailed = false;
                return;
            }

            foreach (var (_, subscription) in _subscriptions)
            {
                (subscription as IDisposable)?.Dispose();
            }

            _subscriptions = null;
            _logger.LogInformation("Steering probe off");
        }
    }
}
