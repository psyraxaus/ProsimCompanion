using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using Xunit;

namespace ProsimCompanion.Core.Tests.Diagnostics;

/// <summary>rc.20, CH. ESSA 2026-12-18: presses between saved custom cameras read camera
/// state 5, sub-state 0, view type 5, option 0, pitch 0 and yaw 0 before and after, and so
/// <c>changed: false</c>, with the view changed on the screen. MSFS has no SimVar for the
/// custom-camera slot or the eye position.</summary>
public sealed class ViewPressVerdictRc20Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-viewpress-" + Guid.NewGuid().ToString("N"));
    private readonly JsonlEventLog _log;
    private readonly TableSimVars _sim = new();
    private readonly SimSessionStore _session = new();

    public ViewPressVerdictRc20Tests()
    {
        Directory.CreateDirectory(_dir);
        _log = new JsonlEventLog(_dir, NullLogger<JsonlEventLog>.Instance);
        _session.Publish(SimSessionSnapshot.Empty with { CameraState = 5 });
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

    /// <summary>A probe with the readings of the flight; the zoom and the height as given
    /// (null = MSFS gave no value).</summary>
    private ViewPressProbe Probe(double? zoom, double? height, Action? duringSettle = null)
    {
        var probe = new ViewPressProbe(_session, _log, NullLogger<ViewPressProbe>.Instance,
            _ =>
            {
                duringSettle?.Invoke();
                return Task.CompletedTask;
            },
            _sim);
        _sim.Push("CAMERA SUBSTATE", 0);
        _sim.Push("CAMERA VIEW TYPE AND INDEX:0", 5);
        _sim.Push("CAMERA VIEW TYPE AND INDEX:1", 0);
        _sim.Push("CAMERA GAMEPLAY PITCH YAW:0", 0);
        _sim.Push("CAMERA GAMEPLAY PITCH YAW:1", 0);
        if (zoom is { } z)
        {
            _sim.Push("COCKPIT CAMERA ZOOM", z);
        }

        if (height is { } h)
        {
            _sim.Push("COCKPIT CAMERA HEIGHT", h);
        }

        return probe;
    }

    private async Task<List<JsonElement>> PayloadsAsync()
    {
        var path = _log.Path;
        await _log.DisposeAsync();
        return [.. File.ReadAllLines(path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "view.pressed")
            .Select(e => e.GetProperty("payload"))];
    }

    [Fact]
    public async Task TheFlightsPress_NothingMsfsGivesDiffers_TheVerdictIsUnknown_NotUnchanged()
    {
        using var probe = Probe(50, 50);

        await probe.ObserveAsync("FWD_LEFT", probe.Capture(), "Success");

        var payload = Assert.Single(await PayloadsAsync());
        Assert.False(payload.GetProperty("changed").GetBoolean());          // the old field keeps its meaning
        Assert.Equal("unknown", payload.GetProperty("verdict").GetString());
        Assert.Equal(5, payload.GetProperty("viewTypeAfter").GetInt32());
        Assert.Equal(50, payload.GetProperty("zoomBefore").GetDouble());
        Assert.Equal(50, payload.GetProperty("heightAfter").GetDouble());
    }

    [Theory]
    [InlineData("COCKPIT CAMERA ZOOM", "zoomAfter")]
    [InlineData("COCKPIT CAMERA HEIGHT", "heightAfter")]
    public async Task ASavedCameraWithItsOwnZoomOrHeight_IsAChange(string simVar, string field)
    {
        using var probe = Probe(50, 50, () => _sim.Push(simVar, 62));

        await probe.ObserveAsync("FWD_RIGHT", probe.Capture(), "Success");

        var payload = Assert.Single(await PayloadsAsync());
        Assert.True(payload.GetProperty("changed").GetBoolean());
        Assert.Equal("changed", payload.GetProperty("verdict").GetString());
        Assert.Equal(62, payload.GetProperty(field).GetDouble());
    }

    [Fact]
    public async Task ASmallShiftOfTheZoom_IsNotAChange()
    {
        using var probe = Probe(50, null, () => _sim.Push("COCKPIT CAMERA ZOOM", 50.3));

        await probe.ObserveAsync("FWD_LEFT", probe.Capture(), "Success");

        var payload = Assert.Single(await PayloadsAsync());
        Assert.False(payload.GetProperty("changed").GetBoolean());
        Assert.False(payload.TryGetProperty("heightBefore", out _));        // no value from MSFS: left out
    }

    [Fact]
    public async Task ThePressBefore_IsNamed_SoARepeatOfTheSameViewCanBeTold()
    {
        using var probe = Probe(50, 50);

        await probe.ObserveAsync("FWD_LEFT", probe.Capture(), "Success");
        await probe.ObserveAsync("Refueling", probe.Capture(), "Success");

        var payloads = await PayloadsAsync();
        Assert.Equal(2, payloads.Count);
        Assert.False(payloads[0].TryGetProperty("requestedBefore", out _)); // the first press of the session
        Assert.Equal("FWD_LEFT", payloads[1].GetProperty("requestedBefore").GetString());
        Assert.Equal("Refueling", payloads[1].GetProperty("requested").GetString());
    }

    [Theory]
    [InlineData(true, 5, "changed")]
    [InlineData(true, 1, "changed")]
    [InlineData(false, 5, "unknown")]
    [InlineData(false, 1, "unchanged")]     // a pilot view that MSFS numbers: no change is a true answer
    [InlineData(false, 2, "unchanged")]
    [InlineData(false, null, "unchanged")]  // no sub-view reading at all: the old answer
    public void Verdict(bool changed, int? viewTypeAfter, string expected)
        => Assert.Equal(expected, ViewPressProbe.Verdict(changed, viewTypeAfter));
}
