using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Skalarki;
using Xunit;

namespace ProsimCompanion.Core.Tests.Diagnostics;

/// <summary>rc.21, DK. Flight of 2026-12-19: presses of the standard views (Cockpit,
/// Pilot_Left, Pilot_Right) read camera state 2, sub-state 1, view type 1, option 1, pitch 0
/// and yaw 0 before and after, and so <c>changed: false</c> / <c>unchanged</c>, with the view
/// changed on the screen. ChasePlane moved the camera; MSFS does not show that.</summary>
public sealed class ViewPressCameraSourceRc21Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-viewsource-" + Guid.NewGuid().ToString("N"));
    private readonly JsonlEventLog _log;
    private readonly TableSimVars _sim = new();
    private readonly SimSessionStore _session = new();

    public ViewPressCameraSourceRc21Tests()
    {
        Directory.CreateDirectory(_dir);
        _log = new JsonlEventLog(_dir, NullLogger<JsonlEventLog>.Instance);
        _session.Publish(SimSessionSnapshot.Empty with { CameraState = 2 });
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a temp folder: best effort
        }
    }

    private sealed class FixedTool(string source) : ICameraToolWatch
    {
        public string CameraSource => source;
    }

    /// <summary>A probe with the readings of the flight (a standard cockpit view).</summary>
    private ViewPressProbe Probe(ICameraToolWatch? tool, Action? duringSettle = null)
    {
        var probe = new ViewPressProbe(_session, _log, NullLogger<ViewPressProbe>.Instance,
            _ =>
            {
                duringSettle?.Invoke();
                return Task.CompletedTask;
            },
            _sim, tool);
        _sim.Push("CAMERA SUBSTATE", 1);
        _sim.Push("CAMERA VIEW TYPE AND INDEX:0", 1);
        _sim.Push("CAMERA VIEW TYPE AND INDEX:1", 1);
        _sim.Push("CAMERA GAMEPLAY PITCH YAW:0", 0);
        _sim.Push("CAMERA GAMEPLAY PITCH YAW:1", 0);
        return probe;
    }

    private async Task<JsonElement> PayloadAsync()
    {
        var path = _log.Path;
        await _log.DisposeAsync();
        return File.ReadAllLines(path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "view.pressed")
            .Select(e => e.GetProperty("payload"))
            .Single();
    }

    [Fact]
    public async Task TheFlightsPress_WithChasePlaneRunning_IsNotReportedAsUnchanged()
    {
        using var probe = Probe(new FixedTool(CameraSources.ChasePlane));

        await probe.ObserveAsync("Pilot_Right", probe.Capture(), "Success");

        var payload = await PayloadAsync();
        Assert.Equal("chaseplane", payload.GetProperty("cameraSource").GetString());
        Assert.Equal("unknown", payload.GetProperty("verdict").GetString());
        Assert.False(payload.GetProperty("changed").GetBoolean());   // the old field keeps its meaning: what MSFS shows
        Assert.Equal(1, payload.GetProperty("viewTypeAfter").GetInt32());
    }

    [Fact]
    public async Task TheSamePress_WithNoCameraTool_IsUnchanged_AsBefore()
    {
        using var probe = Probe(new FixedTool(CameraSources.Msfs));

        await probe.ObserveAsync("Pilot_Right", probe.Capture(), "Success");

        var payload = await PayloadAsync();
        Assert.Equal("msfs", payload.GetProperty("cameraSource").GetString());
        Assert.Equal("unchanged", payload.GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task WithNoWatchAtAll_TheSourceIsMsfs()
    {
        using var probe = Probe(tool: null);

        await probe.ObserveAsync("Cockpit", probe.Capture(), "Success");

        var payload = await PayloadAsync();
        Assert.Equal("msfs", payload.GetProperty("cameraSource").GetString());
        Assert.Equal("unchanged", payload.GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task WithChasePlane_AChangeThatMsfsShows_IsStillAChange()
    {
        using var probe = Probe(new FixedTool(CameraSources.ChasePlane), () => _sim.Push("CAMERA VIEW TYPE AND INDEX:1", 3));

        await probe.ObserveAsync("Pilot_Left", probe.Capture(), "Success");

        var payload = await PayloadAsync();
        Assert.True(payload.GetProperty("changed").GetBoolean());
        Assert.Equal("changed", payload.GetProperty("verdict").GetString());
        Assert.Equal("chaseplane", payload.GetProperty("cameraSource").GetString());
    }

    [Theory]
    [InlineData(true, 1, "chaseplane", "changed")]
    [InlineData(false, 1, "chaseplane", "unknown")]
    [InlineData(false, 5, "chaseplane", "unknown")]
    [InlineData(false, 5, "msfs", "unknown")]       // rc.20: a saved custom camera
    [InlineData(false, 1, "msfs", "unchanged")]
    [InlineData(false, null, "msfs", "unchanged")]
    [InlineData(false, 1, null, "unchanged")]
    public void TheVerdictTable(bool changed, int? viewTypeAfter, string? cameraSource, string expected)
        => Assert.Equal(expected, ViewPressProbe.Verdict(changed, viewTypeAfter, cameraSource));

    [Fact]
    public void TheWatch_SaysChasePlaneWhileItsBridgeRuns_AndReadsTheProcessListOneTimeIn15Seconds()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero));
        var running = true;
        var reads = 0;
        var watch = new ChasePlaneWatch(() =>
        {
            reads++;
            return running;
        }, clock);

        Assert.Equal("chaseplane", watch.CameraSource);
        Assert.Equal("chaseplane", watch.CameraSource);
        Assert.Equal(1, reads);

        running = false;
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal("chaseplane", watch.CameraSource);   // the answer of before
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("msfs", watch.CameraSource);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void TheWatch_WhenTheProcessListCannotBeRead_SaysMsfs_AndDoesNotThrow()
    {
        var watch = new ChasePlaneWatch(() => throw new InvalidOperationException("no access"), TimeProvider.System);

        Assert.Equal("msfs", watch.CameraSource);
    }

    [Fact]
    public void TheRealWatch_AnswersWithOneOfTheTwoSources()
        => Assert.Contains(new ChasePlaneWatch().CameraSource, new[] { "msfs", "chaseplane" });

    [Fact]
    public void TheBridgeProcessName_IsTheNameFromExeXml()
        => Assert.Equal("CP MSFS Bridge", ChasePlaneWatch.BridgeProcessName);
}
