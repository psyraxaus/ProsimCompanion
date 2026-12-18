using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Commands;

/// <summary>
/// Says whether a vJoy view press changed anything (2026-12-14, EFRO: five "Cockpit" presses
/// answered Success and the view stayed where it was). Reads the MSFS <c>CAMERA STATE</c> the
/// session gate already holds, before the press and about a second after it, and records
/// <c>view.pressed</c>. Telemetry only — the command's own answer is unchanged.
/// <para><c>CAMERA STATE</c> tells cockpit from external from drone only, so a press between
/// two cockpit views read <c>changed: false</c> (flights of 2026-12-15 and 2026-12-18). Since
/// 2026-12-19 the probe also reads the sub-state, the view type and the view option number,
/// and <c>changed</c> is true when any of the four differs. The camera pitch and yaw are
/// recorded apart (<c>lookChanged</c>): a camera tool such as ChasePlane moves the camera
/// without a change of the MSFS view, and a head tracker moves it without a press.
/// Unverified live: which of these fields moves on the owner's rig.</para>
/// </summary>
public sealed class ViewPressProbe : IDisposable
{
    /// <summary>Pitch or yaw must move by more than this (about 3 degrees) to count as a
    /// change of look.</summary>
    public const double LookToleranceRad = 0.05;

    /// <summary>The wait before the second read: the session gate samples the camera every
    /// 500 ms, and a view change takes a few frames.</summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(1200);

    private readonly SimSessionStore _session;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<ViewPressProbe> _logger;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly IDataRefSubscription<int>? _subState;
    private readonly IDataRefSubscription<int>? _viewType;
    private readonly IDataRefSubscription<int>? _viewIndex;
    private readonly IDataRefSubscription<double>? _pitch;
    private readonly IDataRefSubscription<double>? _yaw;

    public ViewPressProbe(SimSessionStore session, JsonlEventLog eventLog, ILogger<ViewPressProbe> logger, ISimVars? simVars = null)
        : this(session, eventLog, logger, delay => Task.Delay(delay), simVars)
    {
    }

    /// <summary>Test seam: the wait is injected.</summary>
    public ViewPressProbe(SimSessionStore session, JsonlEventLog eventLog, ILogger<ViewPressProbe> logger, Func<TimeSpan, Task> delay, ISimVars? simVars = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(delay);

        _session = session;
        _eventLog = eventLog;
        _logger = logger;
        _delay = delay;
        if (simVars is null)
        {
            return;
        }

        try
        {
            _subState = simVars.Subscribe(ProsimDataRefNames.SimVars.CameraSubState);
            _viewType = simVars.Subscribe(ProsimDataRefNames.SimVars.CameraViewType);
            _viewIndex = simVars.Subscribe(ProsimDataRefNames.SimVars.CameraViewIndex);
            _pitch = simVars.Subscribe(ProsimDataRefNames.SimVars.CameraPitch);
            _yaw = simVars.Subscribe(ProsimDataRefNames.SimVars.CameraYaw);
        }
        catch (Exception ex)
        {
            // Degrade, not fail: the probe keeps the camera state alone.
            _logger.LogDebug(ex, "View press probe: the sub-view SimVars are not available");
        }
    }

    /// <summary>The camera state now — taken before the press.</summary>
    public int? Before() => _session.Snapshot().CameraState;

    /// <summary>The camera state and the sub-view readings now — taken before the press.</summary>
    public ViewReading Capture() => new(
        _session.Snapshot().CameraState,
        Fresh(_subState),
        Fresh(_viewType),
        Fresh(_viewIndex),
        FreshAngle(_pitch),
        FreshAngle(_yaw));

    /// <summary>As <see cref="ObserveAsync(string, ViewReading, string)"/> with the camera
    /// state alone as the "before" reading.</summary>
    public Task ObserveAsync(string requested, int? before, string status)
        => ObserveAsync(requested, new ViewReading(before, null, null, null, null, null), status);

    /// <summary>Waits the settle delay, reads the camera again and records
    /// <c>view.pressed</c>. Never throws.</summary>
    public async Task ObserveAsync(string requested, ViewReading before, string status)
    {
        ArgumentNullException.ThrowIfNull(before);
        try
        {
            await _delay(SettleDelay).ConfigureAwait(false);
            var snapshot = _session.Snapshot();
            var after = Capture();
            var changed = before.CameraState != after.CameraState
                || Differs(before.SubState, after.SubState)
                || Differs(before.ViewType, after.ViewType)
                || Differs(before.ViewIndex, after.ViewIndex);
            var lookChanged = Moved(before.PitchRad, after.PitchRad) || Moved(before.YawRad, after.YawRad);
            _logger.LogInformation(
                "View press {View}: camera state {CameraBefore} -> {CameraAfter}, sub-state {SubBefore} -> {SubAfter}, view {TypeBefore}/{IndexBefore} -> {TypeAfter}/{IndexAfter} (changed {Changed}, look changed {LookChanged})",
                requested, before.CameraState, after.CameraState, before.SubState, after.SubState,
                before.ViewType, before.ViewIndex, after.ViewType, after.ViewIndex, changed, lookChanged);
            _eventLog.Record("view.pressed", new
            {
                requested,
                before = before.CameraState,
                after = after.CameraState,
                changed,
                status,
                paused = snapshot.Paused,
                source = CommandRegistry.CurrentSource ?? "command",
                // Sub-view readings (2026-12-19); null = MSFS gave no value.
                subStateBefore = before.SubState,
                subStateAfter = after.SubState,
                viewTypeBefore = before.ViewType,
                viewTypeAfter = after.ViewType,
                viewIndexBefore = before.ViewIndex,
                viewIndexAfter = after.ViewIndex,
                pitchBefore = before.PitchRad,
                pitchAfter = after.PitchRad,
                yawBefore = before.YawRad,
                yawAfter = after.YawRad,
                lookChanged,
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "View press probe failed");
        }
    }

    public void Dispose()
    {
        _subState?.Dispose();
        _viewType?.Dispose();
        _viewIndex?.Dispose();
        _pitch?.Dispose();
        _yaw?.Dispose();
    }

    // A reading that is missing on one side is not a change: only two known values can differ.
    private static bool Differs(int? before, int? after) => before is not null && after is not null && before != after;

    private static bool Moved(double? before, double? after)
        => before is not null && after is not null && Math.Abs(after.Value - before.Value) > LookToleranceRad;

    private static int? Fresh(IDataRefSubscription<int>? subscription)
        => subscription is null || subscription.IsStale || subscription.LastUpdatedUtc is null ? null : subscription.Value;

    private static double? FreshAngle(IDataRefSubscription<double>? subscription)
        => subscription is null || subscription.IsStale || subscription.LastUpdatedUtc is null ? null : Math.Round(subscription.Value, 3);
}

/// <summary>What the camera read at one moment; null = no value from MSFS.</summary>
public sealed record ViewReading(int? CameraState, int? SubState, int? ViewType, int? ViewIndex, double? PitchRad, double? YawRad);
