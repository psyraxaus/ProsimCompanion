using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Prosim.DataRefs;
using ProsimCompanion.Sim;
using Xunit;

namespace ProsimCompanion.Core.Tests.Diagnostics;

/// <summary>
/// rc.21, DD: the steering lab, stage 1. One write (ProSim's ground rudder sensitivity), one
/// owner, and the original value back on each stop path. Each restore path has its test
/// here; so do the refusals outside the envelope and the rule "no write while a tug is on
/// the aircraft".
/// </summary>
public sealed class SteeringLabRc21Tests : IDisposable
{
    private static readonly string Sensitivity = ProsimDataRefNames.FbwGroundRudderSensitivity.Name;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-steerlab-" + Guid.NewGuid().ToString("N"));

    public SteeringLabRc21Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a log file still held by a writer that ends: the temp folder is cleaned later
        }
    }

    /// <summary>The lab ready for a value: lab and recording on, both links up, parked.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public Rig(string dir)
        {
            StatePath = Path.Combine(dir, "steering-lab.json");
            Log = new JsonlEventLog(Path.Combine(dir, "log-" + Guid.NewGuid().ToString("N")), NullLogger<JsonlEventLog>.Instance);
            Connections.Set(Subsystems.Prosim, ConnectionState.Connected);
            Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
            Prosim.Values[Sensitivity] = 1.0;
            Tug = new GroundTugWatch(Sim, Flight);
            Service = Create();
        }

        public string StatePath { get; }
        public DiagnosticsOptions Options { get; } = new() { RecordSteeringSamples = true, SteeringLab = true };
        public ConnectionStatusStore Connections { get; } = new();
        public FakeDataRefs Prosim { get; } = new();
        public TableSimVars Sim { get; } = new();
        public FakeFlightSource Flight { get; } = new() { Snapshot = Parked() };
        public GroundTugWatch Tug { get; }
        public JsonlEventLog Log { get; }
        public SteeringLabService Service { get; private set; }

        public static FlightDataSnapshot Parked(double groundSpeedKt = 0, bool onGround = true, bool pushback = false)
            => new() { IsValid = true, OnGround = onGround, GroundSpeedKt = groundSpeedKt, PushbackActive = pushback };

        /// <summary>A new service over the same state file: the next run of the app.</summary>
        public SteeringLabService Create() => new(
            OptionsSupport.Monitor(Options), Connections,
            new SteeringLabStateFile(NullLogger<SteeringLabStateFile>.Instance, StatePath),
            Log, NullLogger<SteeringLabService>.Instance, Tug, Prosim, Flight);

        public void Restart() => Service = Create();

        /// <summary>The values written to ProSim, in order. Each write is of the one dataref.</summary>
        public double[] Written()
        {
            Assert.All(Prosim.Writes, write => Assert.Equal(Sensitivity, write.Name));
            return [.. Prosim.Writes.Select(write => Convert.ToDouble(write.Value, System.Globalization.CultureInfo.InvariantCulture))];
        }

        public bool FileThere => File.Exists(StatePath);

        public async Task<List<JsonElement>> PayloadsAsync(string type)
        {
            var path = Log.Path;
            await Log.DisposeAsync();
            return [.. File.ReadAllLines(path)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .Where(e => e.GetProperty("type").GetString() == type)
                .Select(e => e.GetProperty("payload"))];
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            Tug.Dispose();
            await Log.DisposeAsync();
        }
    }

    // ---- the switch, the allow-lists ----

    [Fact]
    public void TheLabIsOffByDefault()
        => Assert.False(new DiagnosticsOptions().SteeringLab);

    [Fact]
    public void TheWriteAllowLists_HaveTheSensitivityFactor_AndNoRudderOrSteeringAxis()
    {
        Assert.True(ProsimWriteGate.IsAllowed(Sensitivity));
        Assert.False(ProsimWriteGate.IsAllowed(ProsimDataRefNames.FcInputRudderTotal.Name));
        Assert.False(ProsimWriteGate.IsAllowed(ProsimDataRefNames.FcInputTillerTotal.Name));
        Assert.False(ProsimWriteGate.IsAllowed(ProsimDataRefNames.FcNosewheel.Name));
        Assert.False(SimWriteGate.IsAllowed("RUDDER POSITION"));
        Assert.False(SimWriteGate.IsAllowed("STEER INPUT CONTROL"));
        Assert.False(SimWriteGate.IsAllowed("GEAR CENTER STEER ANGLE"));
    }

    // ---- a value is set ----

    [Fact]
    public async Task AValueButton_SavesTheOriginal_ThenWrites_AndTheEventHasFromAndTo()
    {
        await using var rig = new Rig(_dir);

        Assert.Null(await rig.Service.SetAsync(1.5));

        Assert.Equal([1.5], rig.Written());
        var saved = JsonDocument.Parse(File.ReadAllText(rig.StatePath)).RootElement;
        Assert.Equal(1.0, saved.GetProperty("originalValue").GetDouble());
        Assert.Equal(1.5, saved.GetProperty("labValue").GetDouble());
        var status = rig.Service.Status;
        Assert.Equal(1.0, status.Original);
        Assert.Equal(1.5, status.LabValue);
        Assert.Equal(1.5, status.CurrentValue);
        var set = Assert.Single(await rig.PayloadsAsync("steering.lab-set"));
        Assert.Equal(1.0, set.GetProperty("from").GetDouble());
        Assert.Equal(1.5, set.GetProperty("to").GetDouble());
        Assert.Equal("manual", set.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ASecondValue_KeepsTheFirstOriginal()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(1.5);
        await rig.Service.SetAsync(2.0);

        Assert.Equal(1.0, rig.Service.Status.Original);
        Assert.Null(await rig.Service.RestoreAsync());

        Assert.Equal([1.5, 2.0, 1.0], rig.Written());
    }

    // ---- refusals: outside the envelope nothing is written ----

    [Theory]
    [InlineData("lab-off")]
    [InlineData("probe-off")]
    [InlineData("value-not-allowed")]
    [InlineData("prosim-disconnected")]
    [InlineData("sim-disconnected")]
    [InlineData("no-data")]
    [InlineData("airborne")]
    [InlineData("ground-speed")]
    [InlineData("value-unknown")]
    public async Task OutsideTheEnvelope_TheButtonIsRefused_AndNothingIsWrittenOrSaved(string expected)
    {
        await using var rig = new Rig(_dir);
        var value = 1.5;
        switch (expected)
        {
            case "lab-off": rig.Options.SteeringLab = false; break;
            case "probe-off": rig.Options.RecordSteeringSamples = false; break;
            case "value-not-allowed": value = 3.0; break;
            case "prosim-disconnected": rig.Connections.Set(Subsystems.Prosim, ConnectionState.Disconnected); break;
            case "sim-disconnected": rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected); break;
            case "no-data": rig.Flight.Snapshot = new FlightDataSnapshot { IsValid = false }; break;
            case "airborne": rig.Flight.Snapshot = Rig.Parked(140, onGround: false); break;
            case "ground-speed": rig.Flight.Snapshot = Rig.Parked(30); break;
            case "value-unknown": rig.Prosim.Values.Remove(Sensitivity); break;
        }

        Assert.Equal(expected, await rig.Service.SetAsync(value));

        Assert.Empty(rig.Prosim.Writes);
        Assert.False(rig.FileThere);
        Assert.Equal(expected, rig.Service.Status.LastRefusal);
        var refused = Assert.Single(await rig.PayloadsAsync("steering.lab-refused"));
        Assert.Equal(expected, refused.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("prosim")]   // groundservice.pushback is not idle
    [InlineData("frozen")]   // L:FSDT_VAR_Frozen: GSX holds the aircraft
    [InlineData("pin")]      // L:FSDT_GSX_BYPASS_PIN: the pin is in
    public async Task WithATugOnTheAircraft_TheButtonIsRefused(string signal)
    {
        await using var rig = new Rig(_dir);
        _ = rig.Tug.Active;                                       // opens the subscriptions
        switch (signal)
        {
            case "prosim": rig.Flight.Snapshot = Rig.Parked(3, pushback: true); break;
            case "frozen": rig.Sim.Push("L:FSDT_VAR_Frozen", 1); break;
            case "pin": rig.Sim.Push("L:FSDT_GSX_BYPASS_PIN", 1); break;
        }

        Assert.Equal("pushback", await rig.Service.SetAsync(1.5));

        Assert.Empty(rig.Prosim.Writes);
        Assert.False(rig.FileThere);
    }

    // ---- the restore paths: each one puts the original back, removes the file, writes the event ----

    [Theory]
    [InlineData("ground-speed")]      // 30 kt
    [InlineData("lift-off")]
    [InlineData("lab-off")]
    [InlineData("probe-off")]
    [InlineData("sim-disconnect")]    // MSFS
    [InlineData("manual")]            // the Restore button
    public async Task EachRestorePath_PutsTheOriginalBack(string reason)
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(2.0);
        await rig.Service.TickAsync();
        Assert.Equal([2.0], rig.Written());                       // nothing to restore yet

        switch (reason)
        {
            case "ground-speed": rig.Flight.Snapshot = Rig.Parked(30); break;
            case "lift-off": rig.Flight.Snapshot = Rig.Parked(20, onGround: false); break;
            case "lab-off": rig.Options.SteeringLab = false; break;
            case "probe-off": rig.Options.RecordSteeringSamples = false; break;
            case "sim-disconnect": rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected); break;
        }

        if (reason == "manual")
        {
            Assert.Null(await rig.Service.RestoreAsync());
        }
        else
        {
            await rig.Service.TickAsync();
        }

        Assert.Equal([2.0, 1.0], rig.Written());
        Assert.False(rig.FileThere);
        Assert.Null(rig.Service.Status.Original);
        await rig.Service.TickAsync();
        Assert.Equal(2, rig.Prosim.Writes.Count);                 // one restore, not one each tick
        var restored = Assert.Single(await rig.PayloadsAsync("steering.lab-restored"));
        Assert.Equal(1.0, restored.GetProperty("value").GetDouble());
        Assert.Equal(reason, restored.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task TheStopOfTheApp_PutsTheOriginalBack()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(1.5);

        await rig.Service.StopAsync(CancellationToken.None);

        Assert.Equal([1.5, 1.0], rig.Written());
        Assert.False(rig.FileThere);
        Assert.Equal("stop", Assert.Single(await rig.PayloadsAsync("steering.lab-restored")).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AProSimDisconnect_RestoresWhenProSimIsBack()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(1.5);

        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Disconnected);
        await rig.Service.TickAsync();
        Assert.Equal([1.5], rig.Written());                       // no link: no write
        Assert.True(rig.FileThere);
        Assert.Equal("prosim-disconnect", rig.Service.Status.RestoreDue);

        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        await rig.Service.TickAsync();

        Assert.Equal([1.5, 1.0], rig.Written());
        Assert.False(rig.FileThere);
        Assert.Equal("prosim-disconnect", Assert.Single(await rig.PayloadsAsync("steering.lab-restored")).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AfterACrash_TheNextStartPutsTheOriginalBack()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(2.0);
        rig.Service.Dispose();                                    // the app dies: no StopAsync
        Assert.True(rig.FileThere);

        rig.Restart();
        await rig.Service.StartAsync(CancellationToken.None);     // the timer does the restore
        var limit = DateTime.UtcNow.AddSeconds(5);
        while ((rig.Prosim.Writes.Count < 2 || rig.FileThere) && DateTime.UtcNow < limit)   // the file goes after the write
        {
            await Task.Delay(25);
        }

        Assert.Equal([2.0, 1.0], rig.Written());
        Assert.False(rig.FileThere);
        await rig.Service.StopAsync(CancellationToken.None);
        Assert.Equal(2, rig.Prosim.Writes.Count);                 // the stop has nothing left to restore
        Assert.Equal("startup-recovery", Assert.Single(await rig.PayloadsAsync("steering.lab-restored")).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AfterACrash_WithProSimNotConnectedYet_TheRestoreWaitsForIt_AndNoValueCanBeSetBefore()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(2.0);
        rig.Service.Dispose();
        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Connecting);
        rig.Restart();
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Service.StopAsync(CancellationToken.None);      // stops the timer; ProSim is not there: no write
        Assert.Equal([2.0], rig.Written());
        Assert.True(rig.FileThere);

        rig.Restart();
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Service.StopAsync(CancellationToken.None);
        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        rig.Restart();
        _ = rig.Service.StartAsync(CancellationToken.None);
        Assert.Equal("restore-due", await rig.Service.SetAsync(1.5));
        await rig.Service.StopAsync(CancellationToken.None);

        Assert.Equal([2.0, 1.0], rig.Written());
        Assert.False(rig.FileThere);
    }

    // ---- no write while a tug is on the aircraft: the restore waits ----

    [Fact]
    public async Task ARestoreThatIsDueInAPushback_Waits_AndIsDoneWhenTheTugHasGone()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(1.5);

        rig.Flight.Snapshot = Rig.Parked(3, pushback: true);
        rig.Options.SteeringLab = false;
        await rig.Service.TickAsync();
        Assert.Equal("lab-off", await rig.Service.SetAsync(2.0)); // and no new value in the push
        Assert.Equal([1.5], rig.Written());                       // held: no write in the push
        Assert.Equal("lab-off", rig.Service.Status.RestoreDue);

        rig.Flight.Snapshot = Rig.Parked(0);
        await rig.Service.TickAsync();

        Assert.Equal([1.5, 1.0], rig.Written());
        Assert.Equal("lab-off", Assert.Single(await rig.PayloadsAsync("steering.lab-restored")).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AStopInAPushback_WritesNothing_AndTheNextStartRestores()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(1.5);
        rig.Flight.Snapshot = Rig.Parked(3, pushback: true);

        await rig.Service.StopAsync(CancellationToken.None);
        Assert.Equal([1.5], rig.Written());
        Assert.True(rig.FileThere);

        rig.Service.Dispose();
        rig.Flight.Snapshot = Rig.Parked(0);
        rig.Restart();
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.Service.StopAsync(CancellationToken.None);

        Assert.Equal([1.5, 1.0], rig.Written());
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task ARestoreThatIsDue_StaysDue_WhenItsConditionGoesAway()
    {
        await using var rig = new Rig(_dir);
        await rig.Service.SetAsync(1.5);
        rig.Flight.Snapshot = Rig.Parked(31, pushback: true);     // 30 kt reached, a tug reading holds the write
        await rig.Service.TickAsync();
        Assert.Equal([1.5], rig.Written());

        rig.Flight.Snapshot = Rig.Parked(10);                     // slow again: the restore is still done
        await rig.Service.TickAsync();

        Assert.Equal([1.5, 1.0], rig.Written());
        Assert.Equal("ground-speed", Assert.Single(await rig.PayloadsAsync("steering.lab-restored")).GetProperty("reason").GetString());
    }

    // ---- the core's table ----

    [Fact]
    public void Core_WithNothingHeld_NeverAsksForAWrite()
    {
        var core = new SteeringLabCore();
        var airborne = new SteeringLabInputs(false, false, true, false, false, 250, false, 1.0);

        Assert.Null(core.ProcessTick(airborne));
        Assert.Null(core.RestoreDue);
        Assert.Equal(SteeringLabCore.RefusedNothingToRestore, core.RequestRestore(SteeringLabCore.ReasonManual));
    }

    [Fact]
    public void Core_TheLabValues_AreOnePointZero_OnePointFive_AndTwo()
        => Assert.Equal([1.0, 1.5, 2.0], SteeringLabCore.AllowedValues);
}
