namespace ProsimCompanion.Gsx;

/// <summary>
/// Exponential reconnect backoff for the Remote API client (issue #76): the first retry waits
/// the configured interval, each further consecutive failure doubles it up to the ceiling.
/// Pure, so the schedule is testable without a socket.
/// </summary>
public static class GsxReconnectBackoff
{
    /// <summary>The wait before the first attempt after GSX announced its own restart
    /// (engine event <c>restarting</c>). GSX manual 4.1.2 p.269 §4: "a 2-second retry is
    /// reasonable"; p.290 §24: the listener is back within about a second, and a prompt
    /// reconnect is what lets a client see the boot.</summary>
    public const int AnnouncedRestartFirstDelayMs = 2000;

    /// <summary>The delay before the next attempt after <paramref name="consecutiveFailures"/>
    /// failures in a row (0 = last attempt succeeded → the base interval).</summary>
    public static TimeSpan Delay(int baseMs, int maxMs, long consecutiveFailures)
        => Delay(baseMs, maxMs, consecutiveFailures, restartAnnounced: false);

    /// <summary>As <see cref="Delay(int, int, long)"/>, and with
    /// <paramref name="restartAnnounced"/> the FIRST attempt waits
    /// <see cref="AnnouncedRestartFirstDelayMs"/> (never longer than the base interval): the
    /// server said it is coming back. Later attempts keep the backoff — an engine that does
    /// not come back must not be polled every two seconds (issue #76).</summary>
    public static TimeSpan Delay(int baseMs, int maxMs, long consecutiveFailures, bool restartAnnounced)
    {
        var floor = Math.Max(500, baseMs);
        var ceiling = Math.Max(floor, maxMs);
        if (consecutiveFailures <= 1)
        {
            return TimeSpan.FromMilliseconds(restartAnnounced ? Math.Min(floor, AnnouncedRestartFirstDelayMs) : floor);
        }

        // Doubling saturates long before the shift could overflow.
        var exponent = (int)Math.Min(20, consecutiveFailures - 1);
        var ms = Math.Min((double)ceiling, floor * Math.Pow(2, exponent));
        return TimeSpan.FromMilliseconds(ms);
    }
}
