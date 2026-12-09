using System.Globalization;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Core.Logging;

/// <summary>Told who is about to switch the wire trace, a moment before the setting is
/// written, so the log line that follows can name the source.</summary>
public interface IWireTraceSwitchSource
{
    /// <summary>Names the source of the next wire-trace change (see the constants on
    /// <see cref="WireTraceStateLog"/>).</summary>
    void Note(string source);
}

/// <summary>
/// Says in the application log whether the wire trace is on (2026-12-09). On the rc.12
/// flights the owner had switched "the wire trace" on and no <c>ProsimCompanion-wire-*.log</c>
/// was written: the switch set was <c>diagnostics.includeWireTrace</c> (put the trace in the
/// support bundle), not <c>logging.wireTrace</c> (capture it) — and nothing in the log said
/// which of the two was on. One Information line at startup and one on every change, with the
/// source and the time the 24 h verbose-logging clock switches it off again.
/// </summary>
public sealed class WireTraceStateLog : IWireTraceSwitchSource
{
    public const string SourceLogsPage = "the Logs page";
    public const string SourceWatchdog = "the 24 h verbose-logging revert";
    public const string SourceSettings = "a settings change (settings.json or another page)";

    /// <summary>How long a noted source stands. The settings write, the file watcher and the
    /// 2 s reload debounce lie between the note and the line.</summary>
    public static readonly TimeSpan NoteLifetime = TimeSpan.FromSeconds(30);

    private readonly ILogger<WireTraceStateLog> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private string? _notedSource;
    private DateTimeOffset _notedAt;

    /// <param name="logger">Receives the lines.</param>
    /// <param name="timeProvider">The clock; the system clock when null (tests pass their own).</param>
    public WireTraceStateLog(ILogger<WireTraceStateLog> logger, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public void Note(string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        lock (_gate)
        {
            _notedSource = source;
            _notedAt = _time.GetUtcNow();
        }
    }

    /// <summary>The state the app starts with. <paramref name="bundleIncludesWireTrace"/> is
    /// <c>diagnostics.includeWireTrace</c>: on with the capture off is the trap this class
    /// exists for, and the line says so.</summary>
    public void LogStartup(LoggingOptions options, DateTimeOffset? revertAtUtc, bool bundleIncludesWireTrace)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.WireTrace)
        {
            _logger.LogInformation(
                "Wire trace is on at startup (logging.wireTrace); {Until}",
                Until(options, revertAtUtc));
        }
        else if (bundleIncludesWireTrace)
        {
            _logger.LogInformation(
                "Wire trace is off at startup (logging.wireTrace). The support bundle is set to include the wire trace (diagnostics.includeWireTrace), but none is being captured — switch on Wire trace under Capture on the Logs page");
        }
        else
        {
            _logger.LogInformation("Wire trace is off at startup (logging.wireTrace)");
        }
    }

    /// <summary>One line when the wire trace went on or off between two applied option sets;
    /// nothing when it did not move.</summary>
    public void LogChange(LoggingOptions previous, LoggingOptions current, DateTimeOffset? revertAtUtc)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        if (previous.WireTrace == current.WireTrace)
        {
            return;
        }

        var source = TakeSource();
        if (current.WireTrace)
        {
            _logger.LogInformation(
                "Wire trace switched on by {Source}; {Until}",
                source, Until(current, revertAtUtc));
        }
        else
        {
            _logger.LogInformation("Wire trace switched off by {Source}", source);
        }
    }

    private string TakeSource()
    {
        lock (_gate)
        {
            var source = _notedSource is not null && _time.GetUtcNow() - _notedAt <= NoteLifetime
                ? _notedSource
                : SourceSettings;
            _notedSource = null;
            return source;
        }
    }

    private string Until(LoggingOptions options, DateTimeOffset? revertAtUtc)
    {
        if (options.KeepVerbose)
        {
            return "kept on by logging.keepVerbose";
        }

        // The watchdog's clock when it is known; a trace switched on this moment has a full window.
        var revertAt = revertAtUtc ?? _time.GetUtcNow() + VerboseLoggingPolicy.Window;
        return $"it switches off by itself at {revertAt.ToString("u", CultureInfo.InvariantCulture)} unless logging.keepVerbose is set";
    }
}
