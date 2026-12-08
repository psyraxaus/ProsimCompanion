using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>GSX manual audit 2026-12-08, finding GSX-B06: the monitor reads the manual's LVAR
/// name (<c>L:FSDT_GSX_DEICE_STATE</c>, p.106) beside the one the rig has logged
/// (<c>L:FSDT_GSX_DEICING_STATE</c>) — as evidence only.</summary>
public sealed class GsxDeiceStateMonitorTests
{
    private readonly TableSimVars _simVars = new();
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly Mock<ILogger<GsxDeiceStateMonitor>> _logger = new();

    public GsxDeiceStateMonitorTests()
        => _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

    private GsxDeiceStateMonitor Start()
    {
        var monitor = new GsxDeiceStateMonitor(_simVars, _diagnostics, _eventLog, _logger.Object);
        monitor.Start();
        return monitor;
    }

    private async Task<List<JsonElement>> DeiceEventsAsync()
    {
        await _eventLog.DisposeAsync();
        return File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "gsx-deice-state")
            .Select(e => e.GetProperty("payload"))
            .ToList();
    }

    private int LogCount(LogLevel level, string contains)
        => _logger.Invocations.Count(i =>
            i.Method.Name == nameof(ILogger.Log)
            && (LogLevel)i.Arguments[0] == level
            && (i.Arguments[2]?.ToString() ?? "").Contains(contains, StringComparison.Ordinal));

    [Theory]
    [InlineData(0, "0 (not reported / none)")]
    [InlineData(1, "1 Callable")]
    [InlineData(2, "2 Not available")] // GSX manual 4.1.2 p.106
    [InlineData(3, "3 Bypassed")]
    [InlineData(4, "4 Requested")]
    [InlineData(5, "5 Active")]
    [InlineData(6, "6 Completed")]
    [InlineData(7, "7 (unknown)")]
    public void Label_NamesTheManualsSixStates(int state, string expected)
        => Assert.Equal(expected, GsxDeiceStateMonitor.Label(state));

    [Fact]
    public async Task EveryEvent_CarriesTheManualNamesValue()
    {
        using var monitor = Start();

        _simVars.Push(GsxLvarNames.DeiceStateManual.Name, 4);
        _simVars.Push(GsxLvarNames.DeicingState.Name, 4);
        _simVars.Push(GsxLvarNames.DeiceStateManual.Name, 5);
        _simVars.Push(GsxLvarNames.DeicingState.Name, 5);

        var events = await DeiceEventsAsync();
        Assert.Equal(2, events.Count);
        Assert.Equal(4, events[0].GetProperty("state").GetInt32());
        Assert.Equal(4, events[0].GetProperty("deiceStateManualName").GetInt32());
        Assert.Equal(5, events[1].GetProperty("state").GetInt32());
        Assert.Equal(5, events[1].GetProperty("deiceStateManualName").GetInt32());
    }

    [Fact]
    public async Task ManualNameNeverDelivered_IsLeftOutOfTheEvent()
    {
        using var monitor = Start();

        _simVars.Push(GsxLvarNames.DeicingState.Name, 4);

        var payload = Assert.Single(await DeiceEventsAsync());
        // The event log does not write null fields: absent = the sim never delivered the LVAR.
        Assert.False(payload.TryGetProperty("deiceStateManualName", out _));
    }

    [Fact]
    public async Task AChangeOfTheManualNameAlone_IsADebugLine_NoEvent_NoDiagnosticsChange()
    {
        using var monitor = Start();
        _simVars.Push(GsxLvarNames.DeicingState.Name, 4);
        var before = _diagnostics.Snapshot().DeiceLvars;

        _simVars.Push(GsxLvarNames.DeiceStateManual.Name, 5);
        _simVars.Push(GsxLvarNames.DeiceStateManual.Name, 5); // the same value again: one line
        _simVars.Push(GsxLvarNames.DeiceStateManual.Name, 6);

        Assert.Equal(2, LogCount(LogLevel.Debug, "L:FSDT_GSX_DEICE_STATE"));
        Assert.Equal(0, LogCount(LogLevel.Information, "L:FSDT_GSX_DEICE_STATE"));
        Assert.Same(before, _diagnostics.Snapshot().DeiceLvars);
        Assert.Single(await DeiceEventsAsync());
    }

    /// <summary>An in-memory LVAR feed over the real subscription table, so a pushed value
    /// raises <c>ValueChanged</c> exactly as the SimConnect layer does.</summary>
    private sealed class TableSimVars : ISimVars
    {
        private readonly DataRefSubscriptionTable _table = new();

        public IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier) => _table.Subscribe(simVarName, tier);

        public Task WriteAsync(string simVarName, double value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Push(string name, double value) => _table.UpdateValue(name, value, DateTimeOffset.UtcNow);
    }
}
