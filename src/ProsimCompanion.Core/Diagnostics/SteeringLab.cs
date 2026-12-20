using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Diagnostics;

/// <summary>What the lab knows at one moment.</summary>
/// <param name="LabOn"><c>diagnostics.steeringLab</c>.</param>
/// <param name="ProbeOn"><c>diagnostics.recordSteeringSamples</c>: a lab value with no recording measures nothing.</param>
/// <param name="OnGround">Null = no valid flight data.</param>
/// <param name="GroundSpeedKt">Null = no valid flight data.</param>
/// <param name="TugActive">A GSX pushback or tow is active (<see cref="GroundTugWatch"/>).</param>
/// <param name="CurrentValue">The value ProSim has now; null = not known.</param>
public sealed record SteeringLabInputs(
    bool LabOn,
    bool ProbeOn,
    bool ProsimConnected,
    bool SimConnected,
    bool? OnGround,
    double? GroundSpeedKt,
    bool TugActive,
    double? CurrentValue);

/// <summary>A write the core asks the shell to do.</summary>
/// <param name="Restore">True = the original value goes back.</param>
public sealed record SteeringLabWrite(bool Restore, double Value, double? From, string Reason);

/// <summary>The answer to a button.</summary>
/// <param name="Refusal">Why nothing is written; null = <paramref name="Write"/> is to be done.</param>
public sealed record SteeringLabAnswer(string? Refusal, SteeringLabWrite? Write);

/// <summary>
/// Pure core of the steering lab, stage 1 (rc.21, DD). The owner measures what ProSim's
/// <c>aircraft.fbw.ground.rudderSensitivity</c> does (read/write, 1.0, no setting in ProSim's
/// own pages): the lab writes one of <see cref="AllowedValues"/> for a slow taxi with the
/// steering recording on, and puts the original back by itself. It never writes a rudder or
/// steering axis.
/// <list type="bullet">
/// <item>A value is set only with the lab and the recording on, ProSim and MSFS connected,
/// on the ground, below <see cref="MaxGroundSpeedKt"/> and with no tug on the aircraft.</item>
/// <item>The original is taken before the first write and kept until it is back.</item>
/// <item>A restore becomes due at <see cref="MaxGroundSpeedKt"/>, at lift-off, when the lab or
/// the recording goes off, when MSFS or ProSim disconnects, on the Restore button, at the
/// stop of the app and at the next start after a crash. Once due it stays due.</item>
/// <item>No write, a restore included, is issued while a tug is on the aircraft or while
/// ProSim is not connected: the restore waits and is done at the first tick after.</item>
/// </list>
/// </summary>
public sealed class SteeringLabCore
{
    public const string SetEvent = "steering.lab-set";
    public const string RestoredEvent = "steering.lab-restored";
    public const string RefusedEvent = "steering.lab-refused";

    /// <summary>At and above this ground speed no lab value is set and a set one is restored.</summary>
    public const double MaxGroundSpeedKt = 30;

    /// <summary>The only values the lab writes (the original apart).</summary>
    public static readonly IReadOnlyList<double> AllowedValues = [1.0, 1.5, 2.0];

    public const string ReasonManual = "manual";
    public const string ReasonLabOff = "lab-off";
    public const string ReasonProbeOff = "probe-off";
    public const string ReasonSimDisconnect = "sim-disconnect";
    public const string ReasonProsimDisconnect = "prosim-disconnect";
    public const string ReasonLiftOff = "lift-off";
    public const string ReasonGroundSpeed = "ground-speed";
    public const string ReasonStop = "stop";
    public const string ReasonStartupRecovery = "startup-recovery";

    public const string RefusedLabOff = "lab-off";
    public const string RefusedProbeOff = "probe-off";
    public const string RefusedValue = "value-not-allowed";
    public const string RefusedProsim = "prosim-disconnected";
    public const string RefusedSim = "sim-disconnected";
    public const string RefusedNoData = "no-data";
    public const string RefusedAirborne = "airborne";
    public const string RefusedGroundSpeed = "ground-speed";
    public const string RefusedPushback = "pushback";
    public const string RefusedUnknownValue = "value-unknown";
    public const string RefusedRestoreDue = "restore-due";
    public const string RefusedNothingToRestore = "nothing-to-restore";

    /// <summary>The value before the lab's first write; null = the lab holds nothing.</summary>
    public double? Original { get; private set; }

    /// <summary>The value the lab wrote last; null = none.</summary>
    public double? LabValue { get; private set; }

    /// <summary>Why a restore is due; null = none is due.</summary>
    public string? RestoreDue { get; private set; }

    /// <summary>A state file of an earlier run: its original value is to go back.</summary>
    public void Recover(double original, double? labValue)
    {
        Original = original;
        LabValue = labValue;
        RestoreDue = ReasonStartupRecovery;
    }

    /// <summary>Why a lab value cannot be set now; null = it can.</summary>
    public string? Blocked(SteeringLabInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        return !inputs.LabOn ? RefusedLabOff
            : !inputs.ProbeOn ? RefusedProbeOff
            : RestoreDue is not null ? RefusedRestoreDue
            : !inputs.ProsimConnected ? RefusedProsim
            : !inputs.SimConnected ? RefusedSim
            : inputs.OnGround is null || inputs.GroundSpeedKt is null ? RefusedNoData
            : inputs.OnGround == false ? RefusedAirborne
            : inputs.GroundSpeedKt >= MaxGroundSpeedKt ? RefusedGroundSpeed
            : inputs.TugActive ? RefusedPushback
            : Original is null && inputs.CurrentValue is null ? RefusedUnknownValue
            : null;
    }

    /// <summary>A value button. On success the core holds the original and the new value: the
    /// shell saves the state file, then writes.</summary>
    public SteeringLabAnswer Request(double value, SteeringLabInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (!AllowedValues.Any(allowed => Math.Abs(allowed - value) < 1e-9))
        {
            return new SteeringLabAnswer(RefusedValue, null);
        }

        if (Blocked(inputs) is { } refusal)
        {
            return new SteeringLabAnswer(refusal, null);
        }

        var from = inputs.CurrentValue ?? LabValue ?? Original;
        Original ??= inputs.CurrentValue;
        LabValue = value;
        return new SteeringLabAnswer(null, new SteeringLabWrite(false, value, from, ReasonManual));
    }

    /// <summary>The Restore button, or the stop of the app: the restore is due now. The next
    /// <see cref="ProcessTick"/> gives the write, when a write is allowed.</summary>
    public string? RequestRestore(string reason)
    {
        if (Original is null)
        {
            return RefusedNothingToRestore;
        }

        RestoreDue ??= reason;
        return null;
    }

    /// <summary>One tick: the restore write, when one is due and allowed now; else null.</summary>
    public SteeringLabWrite? ProcessTick(SteeringLabInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (Original is not { } original)
        {
            RestoreDue = null;
            return null;
        }

        RestoreDue ??= !inputs.LabOn ? ReasonLabOff
            : !inputs.ProbeOn ? ReasonProbeOff
            : !inputs.ProsimConnected ? ReasonProsimDisconnect
            : !inputs.SimConnected ? ReasonSimDisconnect
            : inputs.OnGround == false ? ReasonLiftOff
            : inputs.GroundSpeedKt >= MaxGroundSpeedKt ? ReasonGroundSpeed
            : null;
        if (RestoreDue is not { } reason || !inputs.ProsimConnected || inputs.TugActive)
        {
            return null;
        }

        return new SteeringLabWrite(true, original, inputs.CurrentValue ?? LabValue, reason);
    }

    /// <summary>The restore write was done: the lab holds nothing.</summary>
    public void Restored()
    {
        Original = null;
        LabValue = null;
        RestoreDue = null;
    }
}

/// <summary>The lab's state on disk: what to put back after a crash.</summary>
public sealed class SteeringLabState
{
    public double OriginalValue { get; set; }

    public double? LabValue { get; set; }

    public DateTimeOffset SetAtUtc { get; set; }
}

/// <summary><c>%LOCALAPPDATA%\ProsimCompanion\steering-lab.json</c>: there only while a lab
/// value is in ProSim. Written before the write to ProSim, removed after the restore.</summary>
public sealed class SteeringLabStateFile : JsonStateFile<SteeringLabState>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;

    public SteeringLabStateFile(ILogger<SteeringLabStateFile> logger)
        : this(logger, DefaultPath())
    {
    }

    /// <summary>The path is given (tests).</summary>
    public SteeringLabStateFile(ILogger<SteeringLabStateFile> logger, string path)
        : base(logger, "Steering lab state", Json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProsimCompanion", "steering-lab.json");

    public SteeringLabState? Load() => LoadOrNull();

    public void Save(SteeringLabState state) => Write(state);

    public void Clear() => Delete();

    protected override string ResolvePath() => _path;
}

/// <summary>What the Diagnostics settings page shows of the lab.</summary>
/// <param name="CurrentValue">ProSim's value now; null = not known.</param>
/// <param name="Original">The value the lab will put back; null = the lab holds nothing.</param>
/// <param name="RestoreDue">Why a restore waits (a tug on the aircraft, ProSim not connected); null = none waits.</param>
/// <param name="Blocked">Why a value button does nothing now; null = it works.</param>
/// <param name="LastRefusal">The refusal of the last button; null = it was done.</param>
public sealed record SteeringLabStatus(
    bool LabOn,
    double? CurrentValue,
    double? Original,
    double? LabValue,
    string? RestoreDue,
    string? Blocked,
    string? LastRefusal);

/// <summary>The lab as the web UI sees it.</summary>
public interface ISteeringLabControl
{
    SteeringLabStatus Status { get; }

    /// <summary>A value button. Returns the refusal, or null when the value was written.</summary>
    Task<string?> SetAsync(double value, CancellationToken cancellationToken = default);

    /// <summary>The Restore button. Returns the refusal, or null when the restore is done or waits.</summary>
    Task<string?> RestoreAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The shell of the steering lab: reads the inputs, keeps the state file and does the one
/// write the lab has - <c>aircraft.fbw.ground.rudderSensitivity</c> through the ProSim write
/// allow-list. Owner of that write: this class and no other. Each restore path of
/// <see cref="SteeringLabCore"/> ends here; the stop of the app is
/// <see cref="StopAsync"/>, a crash is <see cref="StartAsync"/> of the next run.
/// </summary>
public sealed class SteeringLabService : IHostedService, ISteeringLabControl, IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(2);

    private readonly IOptionsMonitor<DiagnosticsOptions> _options;
    private readonly ConnectionStatusStore _connections;
    private readonly SteeringLabStateFile _file;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SteeringLabService> _logger;
    private readonly IProsimDataRefs? _dataRefs;
    private readonly IFlightDataSource? _flightData;
    private readonly GroundTugWatch _tug;
    private readonly SteeringLabCore _core = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _timer;
    private IDataRefSubscription<double>? _value;
    private string? _lastRefusal;
    private string? _waitLogged;
    private int _ticking;

    public SteeringLabService(
        IOptionsMonitor<DiagnosticsOptions> options,
        ConnectionStatusStore connections,
        SteeringLabStateFile file,
        JsonlEventLog eventLog,
        ILogger<SteeringLabService> logger,
        GroundTugWatch tug,
        IProsimDataRefs? dataRefs = null,
        IFlightDataSource? flightData = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(tug);
        _options = options;
        _connections = connections;
        _file = file;
        _eventLog = eventLog;
        _logger = logger;
        _tug = tug;
        _dataRefs = dataRefs;
        _flightData = flightData;
        _timer = new Timer(_ => _ = TickAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public SteeringLabStatus Status
    {
        get
        {
            var inputs = Read();
            return new SteeringLabStatus(
                inputs.LabOn, inputs.CurrentValue, _core.Original, _core.LabValue, _core.RestoreDue,
                _core.Blocked(inputs), _lastRefusal);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A state file at the start = the run before did not put the value back (a crash, or a
        // stop with a tug on the aircraft). The first tick with ProSim connected does it.
        if (_file.Load() is { } left && double.IsFinite(left.OriginalValue))
        {
            _core.Recover(left.OriginalValue, left.LabValue);
            _logger.LogWarning(
                "Steering lab: a lab value of an earlier run was left in ProSim ({Lab}); the original {Original} goes back when ProSim is connected",
                left.LabValue, left.OriginalValue);
        }

        _timer.Change(Period, Period);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (_core.RequestRestore(SteeringLabCore.ReasonStop) is not null)
        {
            return;
        }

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

        if (_core.Original is not null)
        {
            _logger.LogWarning(
                "Steering lab: the app stops and the original value {Original} is not back in ProSim ({Why}); the next start puts it back",
                _core.Original, _core.RestoreDue);
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _value?.Dispose();
        _gate.Dispose();
    }

    public async Task<string?> SetAsync(double value, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var answer = _core.Request(value, Read());
            _lastRefusal = answer.Refusal;
            if (answer.Write is not { } write)
            {
                _logger.LogInformation("Steering lab: {Value} not set ({Reason})", value, answer.Refusal);
                _eventLog.Record(SteeringLabCore.RefusedEvent, new { requested = value, reason = answer.Refusal });
                return answer.Refusal;
            }

            // The file first: a crash between the two leaves a file and the original value,
            // and the restore of the next start changes nothing.
            _file.Save(new SteeringLabState { OriginalValue = _core.Original!.Value, LabValue = write.Value, SetAtUtc = DateTimeOffset.UtcNow });
            await _dataRefs!.WriteAsync(ProsimDataRefNames.FbwGroundRudderSensitivity.Name, write.Value, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Steering lab: ground rudder sensitivity {From} -> {To} (original {Original})", write.From, write.Value, _core.Original);
            _eventLog.Record(SteeringLabCore.SetEvent, new { from = write.From, to = write.Value, reason = write.Reason });
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> RestoreAsync(CancellationToken cancellationToken = default)
    {
        var refusal = _core.RequestRestore(SteeringLabCore.ReasonManual);
        _lastRefusal = refusal;
        if (refusal is null)
        {
            await TickAsync(cancellationToken).ConfigureAwait(false);
        }

        return refusal;
    }

    /// <summary>One tick: the restore, when one is due and allowed. Public for the tests.</summary>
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
                var write = _core.ProcessTick(Read());
                if (write is null)
                {
                    if (_core.RestoreDue is { } waits && waits != _waitLogged)
                    {
                        _waitLogged = waits;
                        _logger.LogInformation("Steering lab: the restore ({Reason}) waits - a tug is on the aircraft or ProSim is not connected", waits);
                    }

                    return;
                }

                await _dataRefs!.WriteAsync(ProsimDataRefNames.FbwGroundRudderSensitivity.Name, write.Value, cancellationToken).ConfigureAwait(false);
                _core.Restored();
                _file.Clear();
                _waitLogged = null;
                _logger.LogInformation("Steering lab: ground rudder sensitivity restored to {Value} ({Reason})", write.Value, write.Reason);
                _eventLog.Record(SteeringLabCore.RestoredEvent, new { value = write.Value, reason = write.Reason });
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
            // The write failed: the restore stays due and the next tick tries again.
            _logger.LogWarning(ex, "Steering lab: tick failed");
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private SteeringLabInputs Read()
    {
        var options = _options.CurrentValue;
        var prosim = _dataRefs is not null && Connected(Subsystems.Prosim);
        var data = _flightData?.Sample();
        var valid = data is { IsValid: true };
        double? current = null;
        if (_dataRefs is not null && (options.SteeringLab || _core.Original is not null))
        {
            // Subscribed with the first look while the lab is on; kept until the app stops.
            _value ??= _dataRefs.Subscribe(ProsimDataRefNames.FbwGroundRudderSensitivity with { Tier = DataRefTier.Frequent });
            if (prosim && _value is { IsStale: false, RawValue: not null } && double.IsFinite(_value.Value))
            {
                current = _value.Value;
            }
        }

        return new SteeringLabInputs(
            options.SteeringLab,
            options.RecordSteeringSamples,
            prosim,
            Connected(Subsystems.SimConnect),
            valid ? data!.OnGround : null,
            valid ? data!.GroundSpeedKt : null,
            _tug.Active,
            current);
    }

    private bool Connected(string subsystem)
        => _connections.Snapshot().Any(pair => pair.Key == subsystem && pair.Value == ConnectionState.Connected);
}
