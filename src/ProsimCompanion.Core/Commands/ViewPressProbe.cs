using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Commands;

/// <summary>
/// Says whether a vJoy view press changed anything (2026-12-14, EFRO: five "Cockpit" presses
/// answered Success and the view stayed where it was). Reads the MSFS <c>CAMERA STATE</c> the
/// session gate already holds, before the press and about a second after it, and records
/// <c>view.pressed</c>. Telemetry only — the command's own answer is unchanged.
/// <para>Limit: <c>CAMERA STATE</c> tells cockpit from external from drone; a press that moves
/// between two views of the same kind reads <c>changed: false</c>. Read it beside the
/// <c>input.vjoy</c> event, not as proof on its own.</para>
/// </summary>
public sealed class ViewPressProbe
{
    /// <summary>The wait before the second read: the session gate samples the camera every
    /// 500 ms, and a view change takes a few frames.</summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(1200);

    private readonly SimSessionStore _session;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<ViewPressProbe> _logger;
    private readonly Func<TimeSpan, Task> _delay;

    public ViewPressProbe(SimSessionStore session, JsonlEventLog eventLog, ILogger<ViewPressProbe> logger)
        : this(session, eventLog, logger, delay => Task.Delay(delay))
    {
    }

    /// <summary>Test seam: the wait is injected.</summary>
    public ViewPressProbe(SimSessionStore session, JsonlEventLog eventLog, ILogger<ViewPressProbe> logger, Func<TimeSpan, Task> delay)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(delay);

        _session = session;
        _eventLog = eventLog;
        _logger = logger;
        _delay = delay;
    }

    /// <summary>The camera state now — taken before the press.</summary>
    public int? Before() => _session.Snapshot().CameraState;

    /// <summary>Waits the settle delay, reads the camera state again and records
    /// <c>view.pressed</c>. Never throws.</summary>
    public async Task ObserveAsync(string requested, int? before, string status)
    {
        try
        {
            await _delay(SettleDelay).ConfigureAwait(false);
            var snapshot = _session.Snapshot();
            var after = snapshot.CameraState;
            var changed = before != after;
            _logger.LogInformation(
                "View press {View}: camera state {CameraBefore} -> {CameraAfter} (changed {Changed})",
                requested, before, after, changed);
            _eventLog.Record("view.pressed", new
            {
                requested,
                before,
                after,
                changed,
                status,
                paused = snapshot.Paused,
                source = CommandRegistry.CurrentSource ?? "command",
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "View press probe failed");
        }
    }
}
