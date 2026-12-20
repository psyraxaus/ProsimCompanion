using System.Diagnostics;

namespace ProsimCompanion.Core.Commands;

/// <summary>Says which program moves the camera when a view is pressed (rc.21, flight of
/// 2026-12-19): MSFS itself, or a camera tool that moves the camera with no change of the
/// MSFS camera state. Read only.</summary>
public interface ICameraToolWatch
{
    /// <summary><see cref="CameraSources.ChasePlane"/> while that tool runs on this computer,
    /// else <see cref="CameraSources.Msfs"/>. Never throws.</summary>
    string CameraSource { get; }
}

/// <summary>The values of the <c>cameraSource</c> field of <c>view.pressed</c>.</summary>
public static class CameraSources
{
    public const string Msfs = "msfs";
    public const string ChasePlane = "chaseplane";
}

/// <summary>
/// Finds Parallel 42's ChasePlane by its bridge process. MSFS starts the program
/// "CP MSFS Bridge.exe" from its exe.xml (read on the owner's rig, 2026-12-20; the same
/// program turns a vJoy button into a view, see the note of 2026-11-08). The process is the
/// proof that the tool is working now: its WASM work folder
/// (<c>MsfsPackageRoots.ChasePlaneDetected</c>) stays when the tool is off, and it has no
/// documented LVAR. The process list is read at most one time in <see cref="CacheFor"/>.
/// </summary>
public sealed class ChasePlaneWatch : ICameraToolWatch
{
    /// <summary>The name of the bridge process, with no ".exe".</summary>
    public const string BridgeProcessName = "CP MSFS Bridge";

    /// <summary>How long one answer is used again: a burst of view presses reads the
    /// process list one time.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    private readonly Func<bool> _bridgeRunning;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DateTimeOffset? _readAtUtc;
    private bool _running;

    public ChasePlaneWatch()
        : this(BridgeRunning, TimeProvider.System)
    {
    }

    /// <summary>Test seam: the process check and the clock are injected.</summary>
    public ChasePlaneWatch(Func<bool> bridgeRunning, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(bridgeRunning);
        ArgumentNullException.ThrowIfNull(time);
        _bridgeRunning = bridgeRunning;
        _time = time;
    }

    public string CameraSource
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (_readAtUtc is not { } readAt || now - readAt >= CacheFor)
                {
                    _running = Safe(_bridgeRunning);
                    _readAtUtc = now;
                }

                return _running ? CameraSources.ChasePlane : CameraSources.Msfs;
            }
        }
    }

    private static bool Safe(Func<bool> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or UnauthorizedAccessException)
        {
            // Degrade, not fail: a process list that cannot be read says "MSFS".
            return false;
        }
    }

    private static bool BridgeRunning()
    {
        var processes = Process.GetProcessesByName(BridgeProcessName);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }
}
