using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Logging;
using Xunit;

namespace ProsimCompanion.Core.Tests.Logging;

/// <summary>The wire trace says in the log whether it is on (2026-12-09): on the rc.12 flights
/// the bundle's "include wire trace" switch was on, the capture was off, no wire file was
/// written and no log line said so.</summary>
public sealed class WireTraceStateLogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 1, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset RevertAt = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);

    private readonly Lines _lines = new();
    private readonly Clock _clock = new();

    private DateTimeOffset _now
    {
        set => _clock.Now = value;
    }

    private WireTraceStateLog Create() => new(_lines, _clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = WireTraceStateLogTests.Now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static LoggingOptions Options(bool wireTrace, bool keep = false)
        => new() { WireTrace = wireTrace, KeepVerbose = keep };

    [Fact]
    public void Startup_TraceOn_SaysSo_WithTheTimeItSwitchesOff()
    {
        Create().LogStartup(Options(true), RevertAt, bundleIncludesWireTrace: false);

        Assert.Equal(
            "Wire trace is on at startup (logging.wireTrace); it switches off by itself at 2026-12-09 20:00:00Z unless logging.keepVerbose is set",
            Assert.Single(_lines.Information));
    }

    [Fact]
    public void Startup_TraceOnAndKept_NamesTheKeepSwitch()
    {
        Create().LogStartup(Options(true, keep: true), revertAtUtc: null, bundleIncludesWireTrace: false);

        Assert.Equal(
            "Wire trace is on at startup (logging.wireTrace); kept on by logging.keepVerbose",
            Assert.Single(_lines.Information));
    }

    [Fact]
    public void Startup_TraceOff_SaysSo()
    {
        Create().LogStartup(Options(false), null, bundleIncludesWireTrace: false);

        Assert.Equal("Wire trace is off at startup (logging.wireTrace)", Assert.Single(_lines.Information));
    }

    [Fact]
    public void Startup_TraceOff_ButTheBundleWantsOne_NamesTheTrap()
    {
        // The rc.12 state on the sim PC: logging.wireTrace=false, diagnostics.includeWireTrace=true.
        Create().LogStartup(Options(false), null, bundleIncludesWireTrace: true);

        var line = Assert.Single(_lines.Information);
        Assert.StartsWith("Wire trace is off at startup (logging.wireTrace).", line, StringComparison.Ordinal);
        Assert.Contains("diagnostics.includeWireTrace", line, StringComparison.Ordinal);
        Assert.Contains("none is being captured", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Change_SwitchedOnFromTheLogsPage_NamesThePage_AndTheRevertTime()
    {
        var log = Create();
        log.Note(WireTraceStateLog.SourceLogsPage);
        _now = Now.AddSeconds(3); // settings write, file watcher, reload debounce

        log.LogChange(Options(false), Options(true), revertAtUtc: null);

        // No clock from the watchdog yet: a trace switched on now has the full 24 h.
        Assert.Equal(
            "Wire trace switched on by the Logs page; it switches off by itself at 2026-12-10 01:30:03Z unless logging.keepVerbose is set",
            Assert.Single(_lines.Information));
    }

    [Fact]
    public void Change_SwitchedOffByTheWatchdog_NamesTheRevert()
    {
        var log = Create();
        log.Note(WireTraceStateLog.SourceWatchdog);

        log.LogChange(Options(true), Options(false), null);

        Assert.Equal("Wire trace switched off by the 24 h verbose-logging revert", Assert.Single(_lines.Information));
    }

    [Fact]
    public void Change_NobodyNotedIt_IsASettingsChange()
    {
        Create().LogChange(Options(false), Options(true, keep: true), null);

        Assert.Equal(
            "Wire trace switched on by a settings change (settings.json or another page); kept on by logging.keepVerbose",
            Assert.Single(_lines.Information));
    }

    [Fact]
    public void ANote_IsUsedOnce_AndGoesStale()
    {
        var log = Create();
        log.Note(WireTraceStateLog.SourceLogsPage);
        log.LogChange(Options(false), Options(true), RevertAt);
        log.LogChange(Options(true), Options(false), null); // a later change nobody noted

        log.Note(WireTraceStateLog.SourceLogsPage);
        _now = Now + WireTraceStateLog.NoteLifetime + TimeSpan.FromSeconds(1);
        log.LogChange(Options(false), Options(true), RevertAt); // the note is too old to be this change

        Assert.Equal(3, _lines.Information.Count);
        Assert.EndsWith("switched off by a settings change (settings.json or another page)", _lines.Information[1], StringComparison.Ordinal);
        Assert.StartsWith("Wire trace switched on by a settings change", _lines.Information[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Change_TheTraceDidNotMove_LogsNothing()
    {
        var log = Create();

        log.LogChange(Options(true), new LoggingOptions { WireTrace = true, DefaultLevel = "Debug" }, RevertAt);
        log.LogChange(Options(false), new LoggingOptions { DefaultLevel = "Debug" }, RevertAt);

        Assert.Empty(_lines.Information);
    }

    private sealed class Lines : ILogger<WireTraceStateLog>
    {
        public List<string> Information { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
            {
                Information.Add(formatter(state, exception));
            }
        }
    }
}
