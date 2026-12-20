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
/// <para>rc.20, CH (ESSA 2026-12-18): three presses between saved custom cameras read view
/// type 5, option 0, pitch 0 and yaw 0 before and after, and so <c>changed: false</c>, with
/// the view changed on the screen. The MSFS SDK has no SimVar for the custom-camera slot and
/// none for the eye position (Camera Variables page, read 2026-12-19). What it has for a
/// cockpit camera is the zoom and the height modifier: both are read now, and a move of
/// either is a change. When nothing that MSFS gives differs and the view is of type 5, the
/// truth is "cannot tell", not "unchanged": the new field <c>verdict</c> says
/// <c>unknown</c> there, and <c>requestedBefore</c> gives the view of the press before.</para>
/// <para>rc.21, DK (flight of 2026-12-19): presses of the standard views (Cockpit, Pilot_Left,
/// Pilot_Right) read view type 1, option 1 before and after, and so <c>unchanged</c>, with the
/// view changed on the screen: ChasePlane moved the camera, and MSFS does not show that in
/// its camera state. The new field <c>cameraSource</c> says <c>chaseplane</c> while its
/// bridge process runs (<see cref="ICameraToolWatch"/>), else <c>msfs</c>; with ChasePlane
/// and nothing that MSFS gives changed, the verdict is <c>unknown</c>.</para>
/// </summary>
public sealed class ViewPressProbe : IDisposable
{
    /// <summary>Pitch or yaw must move by more than this (about 3 degrees) to count as a
    /// change of look.</summary>
    public const double LookToleranceRad = 0.05;

    /// <summary>The zoom or the height must move by more than this (percent of the slider).</summary>
    public const double ModifierTolerancePct = 0.5;

    /// <summary>MSFS view type 5 ("View"): the saved custom cameras read this type with
    /// option 0, and MSFS says no more about them.</summary>
    public const int OpaqueViewType = 5;

    public const string VerdictChanged = "changed";
    public const string VerdictUnchanged = "unchanged";
    public const string VerdictUnknown = "unknown";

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
    private readonly IDataRefSubscription<double>? _zoom;
    private readonly IDataRefSubscription<double>? _height;
    private readonly ICameraToolWatch? _cameraTool;
    private string? _lastRequested;

    public ViewPressProbe(SimSessionStore session, JsonlEventLog eventLog, ILogger<ViewPressProbe> logger, ISimVars? simVars = null, ICameraToolWatch? cameraTool = null)
        : this(session, eventLog, logger, delay => Task.Delay(delay), simVars, cameraTool)
    {
    }

    /// <summary>Test seam: the wait is injected.</summary>
    public ViewPressProbe(SimSessionStore session, JsonlEventLog eventLog, ILogger<ViewPressProbe> logger, Func<TimeSpan, Task> delay, ISimVars? simVars = null, ICameraToolWatch? cameraTool = null)
    {
        _cameraTool = cameraTool;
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
            // The catalogue entry is read every 2 s (the Screen & FOV page); the settle of a
            // press is 1.2 s, so this reader asks for the 500 ms rate.
            _zoom = simVars.Subscribe(ProsimDataRefNames.SimVars.CockpitCameraZoom with { Tier = DataRefTier.Normal });
            _height = simVars.Subscribe(ProsimDataRefNames.SimVars.CockpitCameraHeight);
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
        FreshAngle(_yaw),
        FreshPercent(_zoom),
        FreshPercent(_height));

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
            var modifierChanged = Shifted(before.ZoomPct, after.ZoomPct) || Shifted(before.HeightPct, after.HeightPct);
            var changed = before.CameraState != after.CameraState
                || Differs(before.SubState, after.SubState)
                || Differs(before.ViewType, after.ViewType)
                || Differs(before.ViewIndex, after.ViewIndex)
                || modifierChanged;
            var requestedBefore = Interlocked.Exchange(ref _lastRequested, requested);
            var cameraSource = _cameraTool?.CameraSource ?? CameraSources.Msfs;
            var verdict = Verdict(changed, after.ViewType, cameraSource);
            var lookChanged = Moved(before.PitchRad, after.PitchRad) || Moved(before.YawRad, after.YawRad);
            _logger.LogInformation(
                "View press {View} (camera source {CameraSource}, verdict {Verdict}): camera state {CameraBefore} -> {CameraAfter}, sub-state {SubBefore} -> {SubAfter}, view {TypeBefore}/{IndexBefore} -> {TypeAfter}/{IndexAfter} (changed {Changed}, look changed {LookChanged})",
                requested, cameraSource, verdict, before.CameraState, after.CameraState, before.SubState, after.SubState,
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
                // rc.20, CH: the two values MSFS gives for a saved cockpit camera, the
                // honest verdict, and the view of the press before.
                zoomBefore = before.ZoomPct,
                zoomAfter = after.ZoomPct,
                heightBefore = before.HeightPct,
                heightAfter = after.HeightPct,
                verdict,
                requestedBefore,
                // rc.21, DK: "chaseplane" while its bridge process runs, else "msfs".
                cameraSource,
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
        _zoom?.Dispose();
        _height?.Dispose();
    }

    /// <summary><c>changed</c>, or — when nothing MSFS gives differs — <c>unknown</c> for a
    /// view of type 5 (MSFS cannot tell two saved custom cameras apart) and
    /// <c>unchanged</c> for every other view. Pure.</summary>
    public static string Verdict(bool changed, int? viewTypeAfter)
        => Verdict(changed, viewTypeAfter, CameraSources.Msfs);

    /// <summary>As <see cref="Verdict(bool, int?)"/>, and <c>unknown</c> too when a camera
    /// tool moves the camera: it does that with no change of the MSFS camera state, so
    /// "nothing differs" is no proof that the view stayed (flight of 2026-12-19). Pure.</summary>
    public static string Verdict(bool changed, int? viewTypeAfter, string? cameraSource)
        => changed ? VerdictChanged
            : viewTypeAfter == OpaqueViewType || cameraSource == CameraSources.ChasePlane ? VerdictUnknown
            : VerdictUnchanged;

    private static bool Shifted(double? before, double? after)
        => before is not null && after is not null && Math.Abs(after.Value - before.Value) > ModifierTolerancePct;

    private static double? FreshPercent(IDataRefSubscription<double>? subscription)
        => subscription is null || subscription.IsStale || subscription.LastUpdatedUtc is null ? null : Math.Round(subscription.Value, 1);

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
public sealed record ViewReading(
    int? CameraState, int? SubState, int? ViewType, int? ViewIndex, double? PitchRad, double? YawRad,
    double? ZoomPct = null, double? HeightPct = null);
