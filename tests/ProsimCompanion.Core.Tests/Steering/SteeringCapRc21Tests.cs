using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Steering;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Sim;
using Xunit;

namespace ProsimCompanion.Core.Tests.Steering;

/// <summary>
/// rc.21, DE: the MSFS high-speed steering cap. One write (the MSFS SimVar NOSEWHEEL MAX
/// STEERING ANGLE), one owner, the value of the session start back on each stop path, no write
/// with a tug on the aircraft, and a full stop when another program writes the SimVar. Each
/// restore path has its test here.
/// </summary>
public sealed class SteeringCapRc21Tests : IDisposable
{
    private const string Angle = "NOSEWHEEL MAX STEERING ANGLE";

    /// <summary>Not pi: the tests prove the app writes back what it read, not a constant.</summary>
    private const double Session = 2.5;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-steering-cap-" + Guid.NewGuid().ToString("N"));

    public SteeringCapRc21Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a temp folder; the system removes it
        }
    }

    /// <summary>The cap ready to work: the option on, MSFS connected, parked, MSFS has 2.5 rad.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public Rig(string dir, bool enabled = true, double? simValue = Session)
        {
            StatePath = Path.Combine(dir, "steering-cap.json");
            Log = new JsonlEventLog(Path.Combine(dir, "log-" + Guid.NewGuid().ToString("N")), NullLogger<JsonlEventLog>.Instance);
            Options.MsfsNosewheelSteering = enabled ? MsfsNosewheelSteeringMode.RemoveAbove130 : MsfsNosewheelSteeringMode.Off;
            Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
            Tug = new GroundTugWatch(Sim, Flight);
            _ = Tug.Active; // the watch listens to the GSX values from its first read on
            Service = Create();
            SimValue = simValue;
        }

        public string StatePath { get; }
        public SteeringOptions Options { get; } = new();
        public ConnectionStatusStore Connections { get; } = new();
        public TableSimVars Sim { get; } = new();
        public FakeFlightSource Flight { get; } = new() { Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = true } };
        public GroundTugWatch Tug { get; }
        public JsonlEventLog Log { get; }
        public SteeringCapService Service { get; private set; }
        public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        /// <summary>What MSFS has in the SimVar; null = MSFS has not sent it.</summary>
        public double? SimValue { get; set; }

        /// <summary>False = MSFS does not take the writes of the app (another program writes the value back).</summary>
        public bool SimTakesWrites { get; set; } = true;

        /// <summary>A new service over the same state file: the next run of the app.</summary>
        public SteeringCapService Create() => new(
            OptionsSupport.Monitor(Options), Connections,
            new SteeringCapStateFile(NullLogger<SteeringCapStateFile>.Instance, StatePath),
            Log, NullLogger<SteeringCapService>.Instance, Tug, Sim, () => Now)
        {
            // rc.22, EB: the stop reads its restore back. No real wait: MSFS answers at once.
            Delay = (_, _) =>
            {
                if (SimTakesWrites && Sim.Writes.Count > 0)
                {
                    SimValue = Sim.Writes[^1].Value;
                    Sim.Push(Angle, SimValue.Value);
                }

                return Task.CompletedTask;
            },
        };

        public void Restart()
        {
            Service.Dispose();
            Service = Create();
        }

        /// <summary>One tick at this speed, 0.2 s later. MSFS takes a write of the app at once.</summary>
        public async Task StepAsync(double groundSpeedKt, bool onGround = true)
        {
            Now += TimeSpan.FromMilliseconds(200);
            _ = Service.Status; // the app listens first (it subscribes on its first read), then MSFS sends
            Sim.Push("GROUND VELOCITY", groundSpeedKt);
            Sim.Push("SIM ON GROUND", onGround ? 1 : 0);
            if (SimValue is { } value)
            {
                Sim.Push(Angle, value);
            }

            var before = Sim.Writes.Count;
            await Service.TickAsync();
            if (SimTakesWrites && Sim.Writes.Count > before)
            {
                SimValue = Sim.Writes[^1].Value;
            }
        }

        /// <summary>The values written to MSFS, in order. Each write is of the one SimVar.</summary>
        public double[] Written()
        {
            Assert.All(Sim.Writes, write => Assert.Equal(Angle, write.Name));
            return [.. Sim.Writes.Select(write => write.Value)];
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

    // ---- the switch, the allow-list ----

    [Fact]
    public void TheCapIsOffByDefault()
        => Assert.Equal(MsfsNosewheelSteeringMode.Off, new SteeringOptions().MsfsNosewheelSteering);

    [Fact]
    public void TheSimWriteAllowList_HasTheAngleLimit_AndNoRudderOrSteeringAxis()
    {
        Assert.True(SimWriteGate.IsAllowed(Angle));
        Assert.False(SimWriteGate.IsAllowed("RUDDER POSITION"));
        Assert.False(SimWriteGate.IsAllowed("RUDDER PEDAL POSITION"));
        Assert.False(SimWriteGate.IsAllowed("STEER INPUT CONTROL"));
        Assert.False(SimWriteGate.IsAllowed("GEAR CENTER STEER ANGLE"));
        Assert.False(SimWriteGate.IsAllowed("GEAR STEER ANGLE PCT"));
    }

    [Fact]
    public async Task WithTheOptionOff_ATakeOffWritesNothing()
    {
        await using var rig = new Rig(_dir, enabled: false);

        await rig.StepAsync(60);
        await rig.StepAsync(140);
        await rig.StepAsync(160, onGround: false);

        Assert.Empty(rig.Written());
        Assert.False(rig.FileThere);
        Assert.Equal("off", rig.Service.Status.State);
    }

    // ---- the hysteresis ----

    [Fact]
    public async Task Above130_TheCapIsWritten_Below120_TheSessionValueGoesBack_AndBetweenNothingChanges()
    {
        await using var rig = new Rig(_dir);

        await rig.StepAsync(100);
        await rig.StepAsync(130); // "above 130": 130 itself is not
        Assert.Empty(rig.Written());
        Assert.Equal("armed", rig.Service.Status.State);

        await rig.StepAsync(131);
        Assert.Equal([0.0], rig.Written());
        Assert.Equal("capped", rig.Service.Status.State);
        Assert.True(rig.FileThere);

        await rig.StepAsync(125); // a rejected take-off, on the way down: still capped
        await rig.StepAsync(120); // "below 120": 120 itself is not
        Assert.Equal([0.0], rig.Written());

        await rig.StepAsync(119);
        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);

        await rig.StepAsync(125); // between the two speeds on the way up: not capped
        Assert.Equal([0.0, Session], rig.Written());

        await rig.StepAsync(131);
        Assert.Equal([0.0, Session, 0.0], rig.Written());

        var events = await rig.PayloadsAsync(SteeringCapCore.CapEvent);
        Assert.Equal(["capped", "released", "capped"], events.Select(e => e.GetProperty("state").GetString()));
        Assert.Equal(["above-130", "below-120", "above-130"], events.Select(e => e.GetProperty("reason").GetString()));
        Assert.Equal([0.0, Session, 0.0], events.Select(e => e.GetProperty("valueRad").GetDouble()));
        Assert.Equal([131.0, 119.0, 131.0], events.Select(e => e.GetProperty("gsKt").GetDouble()));
    }

    [Fact]
    public async Task InTheAirTheCapStays_AndALandingReleasesItBelow120()
    {
        await using var rig = new Rig(_dir);

        await rig.StepAsync(135);
        await rig.StepAsync(150, onGround: false);
        await rig.StepAsync(90, onGround: false); // slow in the air (a strong headwind): still capped
        await rig.StepAsync(135);                 // touch-down
        Assert.Equal([0.0], rig.Written());

        await rig.StepAsync(118);
        Assert.Equal([0.0, Session], rig.Written());
    }

    [Fact]
    public async Task AStartInTheAir_CapsAtOnce()
    {
        await using var rig = new Rig(_dir);

        await rig.StepAsync(110, onGround: false);

        Assert.Equal([0.0], rig.Written());
        var cap = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.CapEvent));
        Assert.Equal("airborne", cap.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task TheValueThatGoesBack_IsTheOneReadAtTheSessionStart_NotAConstant()
    {
        await using var rig = new Rig(_dir, simValue: Math.PI);

        await rig.StepAsync(140);
        await rig.StepAsync(100);

        Assert.Equal([0.0, Math.PI], rig.Written());
    }

    [Fact]
    public async Task AnAngleLimitOfZeroAtTheStart_LeavesNothingToDo()
    {
        await using var rig = new Rig(_dir, simValue: 0);

        await rig.StepAsync(140);
        await rig.StepAsync(100);

        Assert.Empty(rig.Written());
        Assert.Equal("no-angle", rig.Service.Status.State);
    }

    [Fact]
    public async Task BeforeMsfsSendsTheValue_NothingIsWritten()
    {
        await using var rig = new Rig(_dir, simValue: null);

        await rig.StepAsync(140);

        Assert.Empty(rig.Written());
        Assert.Equal("no-value", rig.Service.Status.State);
    }

    // ---- no write with a tug on the aircraft ----

    [Theory]
    [InlineData("prosim")]   // ProSim's groundservice.pushback is not idle
    [InlineData("frozen")]   // L:FSDT_VAR_Frozen: GSX holds the aircraft
    [InlineData("pin")]      // L:FSDT_GSX_BYPASS_PIN: the pin is in
    public async Task WithATugOnTheAircraft_NoCapIsWritten_AndARestoreWaitsUntilTheTugHasGone(string reading)
    {
        await using var rig = new Rig(_dir);
        void Tug(bool on)
        {
            switch (reading)
            {
                case "prosim": rig.Flight.Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = true, PushbackActive = on }; break;
                case "frozen": rig.Sim.Push("L:FSDT_VAR_Frozen", on ? 1 : 0); break;
                default: rig.Sim.Push("L:FSDT_GSX_BYPASS_PIN", on ? 1 : 0); break;
            }
        }

        Tug(true);
        await rig.StepAsync(140); // not a real case; the rule has no exception
        Assert.Empty(rig.Written());

        Tug(false);
        await rig.StepAsync(140);
        Assert.Equal([0.0], rig.Written());

        Tug(true);
        await rig.StepAsync(100); // the release is due
        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off; // and so is the restore of "option off"
        await rig.StepAsync(100);
        Assert.Equal([0.0], rig.Written());
        Assert.Equal("restore-waits", rig.Service.Status.State);
        Assert.True(rig.FileThere);

        Tug(false);
        await rig.StepAsync(100);
        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);
    }

    // ---- the foreign-writer guard ----

    [Fact]
    public async Task AnotherWriterWhileCapped_StopsTheCap_RestoresNothing_AndLeavesARecord()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(140);
        Assert.Equal([0.0], rig.Written());
        await rig.StepAsync(140); // rc.22, EB: the 0 is read back - from here a change is another program

        rig.SimValue = 0.35; // not the 0 of the app, not the value from before its write
        await rig.StepAsync(140);

        Assert.Equal("foreign-writer", rig.Service.Status.State);
        Assert.Equal(0.35, rig.Service.Status.ForeignSeenRad);
        Assert.False(rig.FileThere); // nothing is owed: the next start must not write either

        await rig.StepAsync(100);            // the release speed
        await rig.StepAsync(160, onGround: false);
        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off; // the option off
        await rig.StepAsync(50);
        await rig.Service.StopAsync(CancellationToken.None);  // the stop of the app
        Assert.Equal([0.0], rig.Written());  // no write after the fault, a restore included

        var foreign = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
        Assert.Equal(0.0, foreign.GetProperty("expectedRad").GetDouble());
        Assert.Equal(0.35, foreign.GetProperty("seenRad").GetDouble());
        Assert.True(foreign.GetProperty("wasCapped").GetBoolean());
        Assert.Equal(140.0, foreign.GetProperty("gsKt").GetDouble());
    }

    [Fact]
    public async Task AnotherWriterBeforeAnyCap_StopsTheCap_AndNoCapIsWritten()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(20);

        rig.SimValue = 1.2; // RudderFix started
        await rig.StepAsync(30);
        await rig.StepAsync(140);

        Assert.Empty(rig.Written());
        Assert.Equal("foreign-writer", rig.Service.Status.State);
        var foreign = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
        Assert.False(foreign.GetProperty("wasCapped").GetBoolean());
        Assert.Equal(Session, foreign.GetProperty("expectedRad").GetDouble());
    }

    [Fact]
    public async Task AWriterThatPutsItsValueBackEachFrame_IsFoundAfterTheSecondWrite()
    {
        await using var rig = new Rig(_dir);
        rig.SimTakesWrites = false; // the other program wins: MSFS keeps 2.5

        await rig.StepAsync(140);
        Assert.Equal([0.0], rig.Written());

        // For one second the value from before the write is "MSFS has not sent the new one yet".
        for (var i = 0; i < 4; i++)
        {
            await rig.StepAsync(140);
        }

        Assert.Equal("capped", rig.Service.Status.State);
        Assert.Equal([0.0], rig.Written());

        // rc.22, EB: then the 0 is written one more time, and one second later the fault is known.
        for (var i = 0; i < 7; i++)
        {
            await rig.StepAsync(140);
        }

        Assert.Equal("foreign-writer", rig.Service.Status.State);
        Assert.Equal([0.0, 0.0], rig.Written()); // two writes, not one each tick
        Assert.False(rig.Service.LimitNotNormal); // MSFS has the session value: the limit is normal
        Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
    }

    [Fact]
    public async Task AfterAForeignWriter_TheOptionOffAndOn_StartsAgainWithANewSessionValue()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(140);
        await rig.StepAsync(140); // the 0 is read back
        rig.SimValue = 0.35;
        await rig.StepAsync(140);
        Assert.Equal("foreign-writer", rig.Service.Status.State);

        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off;
        await rig.StepAsync(20);
        rig.SimValue = 3.0; // the other program is closed; MSFS has its value
        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.RemoveAbove130;
        await rig.StepAsync(20);
        Assert.Equal("armed", rig.Service.Status.State);

        await rig.StepAsync(140);
        await rig.StepAsync(100);
        Assert.Equal([0.0, 0.0, 3.0], rig.Written());
    }

    // ---- the restore paths ----

    /// <summary>Each condition that ends a cap with the aircraft still above the release
    /// speed puts the session value back. (Below 120 kt: the hysteresis test.)</summary>
    [Theory]
    [InlineData("option-off")]
    [InlineData("stop")]
    public async Task EachRestorePath_PutsTheSessionValueBack(string reason)
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);
        Assert.Equal([0.0], rig.Written());
        Assert.True(rig.FileThere);

        if (reason == "option-off")
        {
            rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off;
            await rig.StepAsync(160, onGround: false);
        }
        else
        {
            await rig.Service.StopAsync(CancellationToken.None);
        }

        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);
        var last = (await rig.PayloadsAsync(SteeringCapCore.CapEvent))[^1];
        Assert.Equal("restored", last.GetProperty("state").GetString());
        Assert.Equal(reason, last.GetProperty("reason").GetString());
        Assert.Equal(Session, last.GetProperty("valueRad").GetDouble());
    }

    [Fact]
    public async Task AnMsfsDisconnectWhileCapped_RestoresWhenMsfsIsBackWithTheZeroStillThere()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);

        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected);
        await rig.StepAsync(160, onGround: false);
        Assert.Equal([0.0], rig.Written()); // no link: no write
        Assert.Equal("restore-waits", rig.Service.Status.State);
        Assert.True(rig.FileThere);

        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
        await rig.StepAsync(160, onGround: false); // the same flight: the 0 is still there

        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);
        var last = (await rig.PayloadsAsync(SteeringCapCore.CapEvent))[^1];
        Assert.Equal("restored", last.GetProperty("state").GetString());
        Assert.Equal("sim-disconnect", last.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AnMsfsRestartWhileCapped_HasItsOwnValueAgain_SoNothingIsWritten()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);
        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected);
        await rig.StepAsync(0);

        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
        rig.SimValue = 3.0; // a new MSFS session, perhaps another aircraft: its value, not ours
        await rig.StepAsync(0);

        Assert.Equal([0.0], rig.Written());
        Assert.False(rig.FileThere);
        Assert.Equal("armed", rig.Service.Status.State);
        Assert.Equal(3.0, rig.Service.Status.SessionRad);
        var last = (await rig.PayloadsAsync(SteeringCapCore.CapEvent))[^1];
        Assert.Equal("dropped", last.GetProperty("state").GetString());
    }

    [Fact]
    public async Task AfterACrash_TheNextStartPutsTheSessionValueBack_AlsoWithTheOptionOff()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);
        Assert.True(rig.FileThere);

        rig.Restart(); // no StopAsync: the app died with the 0 in MSFS
        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off;
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.StepAsync(160, onGround: false);

        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);
        var last = (await rig.PayloadsAsync(SteeringCapCore.CapEvent))[^1];
        Assert.Equal("restored", last.GetProperty("state").GetString());
        Assert.Equal("startup-recovery", last.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AfterACrash_WithMsfsNotConnectedYet_TheRestoreWaitsForIt()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);
        rig.Restart();
        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected);
        await rig.Service.StartAsync(CancellationToken.None);

        await rig.StepAsync(160, onGround: false);
        Assert.Equal([0.0], rig.Written());
        Assert.True(rig.FileThere);

        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
        await rig.StepAsync(160, onGround: false);
        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task AfterACrash_WhenMsfsHasItsOwnValueAgain_TheNextStartWritesNothing()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);
        rig.Restart();
        rig.SimValue = Session; // MSFS was started again too
        await rig.Service.StartAsync(CancellationToken.None);

        await rig.StepAsync(0);

        Assert.Equal([0.0], rig.Written());
        Assert.False(rig.FileThere);
        Assert.Equal("armed", rig.Service.Status.State);
    }

    [Fact]
    public async Task AStopWithATugOnTheAircraft_WritesNothing_AndTheNextStartRestores()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(160, onGround: false);
        rig.Sim.Push("L:FSDT_VAR_Frozen", 1);

        await rig.Service.StopAsync(CancellationToken.None);
        Assert.Equal([0.0], rig.Written());
        Assert.True(rig.FileThere);

        rig.Restart();
        rig.Sim.Push("L:FSDT_VAR_Frozen", 0);
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.StepAsync(0);
        Assert.Equal([0.0, Session], rig.Written());
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task AStopWithNoCap_WritesNothing()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(60);

        await rig.Service.StopAsync(CancellationToken.None);

        Assert.Empty(rig.Written());
    }

    [Fact]
    public async Task TheStateFileIsThere_OnlyWhileTheZeroOfTheAppIsInMsfs()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(60);
        Assert.False(rig.FileThere);

        await rig.StepAsync(140);
        var saved = JsonDocument.Parse(File.ReadAllText(rig.StatePath)).RootElement;
        Assert.Equal(Session, saved.GetProperty("sessionValueRad").GetDouble());

        await rig.StepAsync(100);
        Assert.False(rig.FileThere);
    }
}
