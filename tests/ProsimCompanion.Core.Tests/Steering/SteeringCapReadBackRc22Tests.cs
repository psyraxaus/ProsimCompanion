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
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Crew;
using Xunit;

namespace ProsimCompanion.Core.Tests.Steering;

/// <summary>
/// rc.22, EB: each write of the steering cap is read back. The flight of 2026-12-22: the cap
/// wrote 3.14159 rad below 120 kt, MSFS had 0.05483 rad (3.14 degrees), the app said "another
/// program" and stopped, and the aircraft had 3 degrees of steering until the pilot found a
/// way out. A wrong value right after a write of the app is the app's own write: it is
/// written again, the limit is "not normal" until MSFS has the session value, and the pilot
/// has a button.
/// </summary>
public sealed class SteeringCapReadBackRc22Tests : IDisposable
{
    private const string Angle = "NOSEWHEEL MAX STEERING ANGLE";
    private const double Session = Math.PI;

    /// <summary>What MSFS made of 3.14159 on the flight: the number taken as degrees.</summary>
    private static double AsDegrees(double written) => written * Math.PI / 180.0;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-steering-rb-" + Guid.NewGuid().ToString("N"));

    public SteeringCapReadBackRc22Tests() => Directory.CreateDirectory(_dir);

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

    /// <summary>The cap with an MSFS that can take a write wrong.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public Rig(string dir, bool enabled = true, double simValue = Session)
        {
            StatePath = Path.Combine(dir, "steering-cap.json");
            Log = new JsonlEventLog(Path.Combine(dir, "log-" + Guid.NewGuid().ToString("N")), NullLogger<JsonlEventLog>.Instance);
            Options.MsfsNosewheelSteering = enabled ? MsfsNosewheelSteeringMode.RemoveAbove130 : MsfsNosewheelSteeringMode.Off;
            Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
            Tug = new GroundTugWatch(Sim, Flight);
            _ = Tug.Active;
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
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 1, 44, 0, TimeSpan.Zero);
        public double SimValue { get; set; }
        public int LimitChanges { get; private set; }

        /// <summary>What MSFS stores for a write of the app. Default: the value as written.</summary>
        public Func<double, double> SimTakes { get; set; } = written => written;

        private int _applied;

        public SteeringCapService Create()
        {
            var service = new SteeringCapService(
                OptionsSupport.Monitor(Options), Connections,
                new SteeringCapStateFile(NullLogger<SteeringCapStateFile>.Instance, StatePath),
                Log, NullLogger<SteeringCapService>.Instance, Tug, Sim, () => Now)
            {
                // The stop and the button read back with no real wait: MSFS answers at once.
                Delay = (_, _) =>
                {
                    Apply();
                    Sim.Push(Angle, SimValue);
                    return Task.CompletedTask;
                },
            };
            service.LimitNotNormalChanged += (_, _) => LimitChanges++;
            return service;
        }

        public void Restart()
        {
            Service.Dispose();
            Service = Create();
        }

        /// <summary>MSFS takes the writes it did not take yet.</summary>
        private void Apply()
        {
            for (; _applied < Sim.Writes.Count; _applied++)
            {
                SimValue = SimTakesSent is { } sent
                    ? sent(Sim.UnitWrites[_applied].Unit, Sim.UnitWrites[_applied].Value)
                    : SimTakes(Sim.Writes[_applied].Value);
            }
        }

        /// <summary>What MSFS stores (radians) for a write as it was sent: the unit and the
        /// number. Null = <see cref="SimTakes"/> over an MSFS that obeys the unit.</summary>
        public Func<string, double, double>? SimTakesSent { get; set; }

        /// <summary>One tick at this speed, 0.2 s later. MSFS sends what it has, then takes a new write.</summary>
        public async Task StepAsync(double groundSpeedKt, bool onGround = true)
        {
            Now += TimeSpan.FromMilliseconds(200);
            _ = Service.Status;
            Sim.Push("GROUND VELOCITY", groundSpeedKt);
            Sim.Push("SIM ON GROUND", onGround ? 1 : 0);
            Sim.Push(Angle, SimValue);
            await Service.TickAsync();
            Apply();
        }

        public async Task StepsAsync(int count, double groundSpeedKt, bool onGround = true)
        {
            for (var i = 0; i < count; i++)
            {
                await StepAsync(groundSpeedKt, onGround);
            }
        }

        /// <summary>The 12-22 flight up to the landing roll: capped at 130 kt, in the air, down again at 125 kt.</summary>
        public async Task FlyToTheLandingRollAsync()
        {
            await StepAsync(60);
            await StepAsync(131);
            await StepsAsync(3, 160, onGround: false);
            await StepAsync(125);
            Assert.Equal("capped", Service.Status.State);
            Assert.Equal(0.0, SimValue);
        }

        /// <summary>The released write and its one write again arrive wrong; one second later the limit is not normal.</summary>
        public async Task ToNotNormalAsync()
        {
            await StepAsync(119.9);
            await StepAsync(118);
            await StepsAsync(6, 110);
            Assert.True(Service.LimitNotNormal);
        }

        public double[] Written() => [.. Sim.Writes.Select(write => write.Value)];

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

    // ---- the flight of 2026-12-22 ----

    [Fact]
    public async Task TheFlight_ARestoreThatArrivesWrongOneTime_IsWrittenAgain_AndRecoversByItself()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();

        var wrong = 1;
        rig.SimTakes = written => wrong-- > 0 ? AsDegrees(written) : written;

        await rig.StepAsync(119.9);                 // released: 3.14159 is written
        Assert.Equal(0.05483, rig.SimValue, 5);     // MSFS has 3.14 degrees, as on the flight
        await rig.StepAsync(118.7);                 // the read-back is wrong: written one more time
        await rig.StepAsync(117);                   // read back

        Assert.Equal(Session, rig.SimValue, 5);
        Assert.Equal("armed", rig.Service.Status.State);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal(0, rig.LimitChanges);          // no banner, no line of the First Officer
        Assert.False(rig.FileThere);
        Assert.Equal([0.0, Session, Session], rig.Written());

        var mismatch = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
        Assert.Equal(3.14159, mismatch.GetProperty("wroteRad").GetDouble());
        Assert.Equal(0.05483, mismatch.GetProperty("readRad").GetDouble());
        Assert.Equal(1, mismatch.GetProperty("attempt").GetInt32());
    }

    /// <summary>MSFS 2024 as the rig test of 2026-12-22 showed it: SimConnect converts a
    /// degrees write to radians, then MSFS stores the number it gets as degrees.</summary>
    private static double Msfs2024(string unit, double number)
        => (unit == "degrees" ? number * Math.PI / 180.0 : number) * Math.PI / 180.0;

    /// <summary>rc.22, EA2: the sequence of the flight with the quirk. The cap sends 0 and
    /// 180 through the radians definition and MSFS has 180 degrees at the first write.</summary>
    [Fact]
    public async Task TheFlight_WithTheRawDegreesWrite_PutsThe180DegreesBack_AtTheFirstWrite()
    {
        await using var rig = new Rig(_dir);
        rig.SimTakesSent = Msfs2024;
        await rig.FlyToTheLandingRollAsync();     // the cap: 0 is 0 in each unit

        await rig.StepAsync(119.9);
        await rig.StepAsync(118.7);
        await rig.StepsAsync(10, 60);

        Assert.Equal(Math.PI, rig.SimValue, 9);     // 180 degrees: the flight had 3.14
        Assert.Equal("armed", rig.Service.Status.State);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal(
            [("radians", 0.0), ("radians", 180.0)],
            rig.Sim.UnitWrites.Select(write => (write.Unit, Math.Round(write.Value, 9))));
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    /// <summary>What commit EA did (180 through a degrees definition) gives 3.14 degrees on
    /// this MSFS, the same as the flight. The model of the test agrees with the rig.</summary>
    [Fact]
    public void TheRigModel_GivesWhatTheRigShowed()
    {
        Assert.Equal(1.0, Msfs2024("radians", 1.0) * 180.0 / Math.PI, 9);
        Assert.Equal(0.017, Msfs2024("degrees", 1.0) * 180.0 / Math.PI, 3);
        Assert.Equal(3.142, Msfs2024("degrees", 180.0) * 180.0 / Math.PI, 3);
        Assert.Equal(3.142, Msfs2024("radians", Math.PI) * 180.0 / Math.PI, 3);
        Assert.Equal(180.0, Msfs2024(SteeringCapCore.WriteUnit, SteeringCapCore.WriteNumber(Math.PI)) * 180.0 / Math.PI, 9);
    }

    /// <summary>A small session value (0.6 degrees) goes back as 0.6, not as 0.0105.</summary>
    [Fact]
    public async Task ASmallSessionValue_GoesBackAsItsDegreeNumber()
    {
        const double small = 0.6 * Math.PI / 180.0;
        await using var rig = new Rig(_dir, simValue: small);
        rig.SimTakesSent = Msfs2024;
        await rig.FlyToTheLandingRollAsync();

        await rig.StepAsync(119.9);
        await rig.StepsAsync(10, 60);

        Assert.Equal(small, rig.SimValue, 9);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal(("radians", 0.6), (rig.Sim.UnitWrites[^1].Unit, Math.Round(rig.Sim.UnitWrites[^1].Value, 9)));
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    /// <summary>An MSFS that obeys the unit of the definition would store 180 radians. The
    /// read-back sees it: the limit is not normal, it is not silent.</summary>
    [Fact]
    public async Task AnMsfsThatObeysTheUnit_IsSeenByTheReadBack()
    {
        await using var rig = new Rig(_dir);
        rig.SimTakesSent = (unit, number) => unit == "degrees" ? number * Math.PI / 180.0 : number;
        await rig.FlyToTheLandingRollAsync();

        await rig.ToNotNormalAsync();

        Assert.Equal(SteeringCapStatus.StateWriteMismatch, rig.Service.Status.State);
        Assert.NotEmpty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    /// <summary>The button and the retry use the same write: the state of the rig after the
    /// test of 2026-12-22 (3.142 degrees) goes back to 180 degrees.</summary>
    [Fact]
    public async Task TheButton_OnTheRigMsfs_Writes180_ThroughTheRadiansDefinition()
    {
        await using var rig = new Rig(_dir, enabled: false, simValue: 0.05483);
        rig.SimTakesSent = Msfs2024;
        await rig.StepAsync(0);

        var result = await rig.Service.RestoreNormalAsync();

        Assert.True(result.Ok);
        Assert.Equal(Math.PI, rig.SimValue, 9);
        Assert.Equal([("radians", 180.0)], rig.Sim.UnitWrites.Select(write => (write.Unit, Math.Round(write.Value, 9))));
    }

    [Fact]
    public async Task TheRetry_OnTheRigMsfs_Writes180_ThroughTheRadiansDefinition()
    {
        await using var rig = new Rig(_dir);
        var refused = true;
        rig.SimTakesSent = (unit, number) => refused && number > 1 ? 0.05483 : Msfs2024(unit, number);
        await rig.FlyToTheLandingRollAsync();
        await rig.ToNotNormalAsync();

        refused = false;
        await rig.StepsAsync(15, 10);

        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal(Math.PI, rig.SimValue, 9);
        Assert.All(rig.Sim.UnitWrites.Skip(1), write => Assert.Equal(("radians", 180.0), (write.Unit, Math.Round(write.Value, 9))));
    }
    [Fact]
    public async Task TheFlight_IsNotAForeignWriter()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        rig.SimTakes = AsDegrees; // each write of the app arrives wrong

        await rig.StepAsync(119.9);
        await rig.StepsAsync(40, 60);

        Assert.NotEqual("foreign-writer", rig.Service.Status.State);
        Assert.Null(rig.Service.Status.ForeignSeenRad);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
    }

    [Fact]
    public async Task ARestoreThatStaysWrong_IsNotNormal_IsWrittenEachTwoSeconds_AndRecoversWhenMsfsTakesIt()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        rig.SimTakes = AsDegrees;

        await rig.StepAsync(119.9);   // write 1
        await rig.StepAsync(118);     // wrong: write 2
        Assert.False(rig.Service.LimitNotNormal);
        await rig.StepsAsync(6, 110); // the same wrong value for 1 s: the limit is not normal
        Assert.True(rig.Service.LimitNotNormal);
        Assert.Equal(1, rig.LimitChanges);
        var status = rig.Service.Status;
        Assert.Equal(SteeringCapStatus.StateWriteMismatch, status.State);
        Assert.Equal(Session, status.WroteRad!.Value, 5);
        Assert.Equal(0.05483, status.CurrentRad!.Value, 5);
        Assert.True(rig.FileThere);   // a crash now: the next start knows the value is wrong
        Assert.True(JsonDocument.Parse(File.ReadAllText(rig.StatePath)).RootElement.GetProperty("restoreUnverified").GetBoolean());

        // 20 s of taxi: one write each 2 s (and 0.2 s for its read-back), not one each tick.
        var before = rig.Written().Length;
        await rig.StepsAsync(100, 15);
        var retries = rig.Written().Length - before;
        Assert.InRange(retries, 8, 10);
        Assert.All(rig.Written().Skip(1), value => Assert.Equal(Session, value));
        Assert.Equal(1, rig.LimitChanges); // said one time

        rig.SimTakes = written => written; // MSFS takes the value now
        await rig.StepsAsync(15, 10);

        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal(2, rig.LimitChanges);
        Assert.Equal(Session, rig.SimValue, 5);
        Assert.Equal("armed", rig.Service.Status.State);
        Assert.False(rig.FileThere);

        var mismatches = await rig.PayloadsAsync(SteeringCapCore.MismatchEvent);
        Assert.Equal(Enumerable.Range(1, mismatches.Count), mismatches.Select(m => m.GetProperty("attempt").GetInt32()));
    }

    [Fact]
    public async Task WithTheLimitNotNormal_NoWriteInTheAir_AndNoWriteWithATug()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        rig.SimTakes = AsDegrees;
        await rig.ToNotNormalAsync();
        Assert.True(rig.Service.LimitNotNormal);
        var writes = rig.Written().Length;

        await rig.StepsAsync(30, 150, onGround: false); // a go-around
        Assert.Equal(writes, rig.Written().Length);

        rig.Sim.Push("L:FSDT_VAR_Frozen", 1);            // a tug
        await rig.StepsAsync(30, 0);
        Assert.Equal(writes, rig.Written().Length);
        Assert.True(rig.Service.LimitNotNormal);

        rig.Sim.Push("L:FSDT_VAR_Frozen", 0);
        await rig.StepsAsync(12, 0);
        Assert.True(rig.Written().Length > writes);
    }

    [Fact]
    public async Task AfterTheLimitWasNotNormal_ThereIsNoNewCap_BeforeTheAircraftWasBelow120OnTheGround()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        rig.SimTakes = AsDegrees;
        await rig.ToNotNormalAsync();
        Assert.True(rig.Service.LimitNotNormal);

        rig.SimTakes = written => written;
        await rig.StepsAsync(15, 20);     // recovered at taxi speed
        Assert.False(rig.Service.LimitNotNormal);

        await rig.StepAsync(140);         // the next take-off: a new try
        Assert.Equal(0.0, rig.Written()[^1]);
    }

    [Fact]
    public async Task AStopWithTheLimitNotNormal_LeavesTheFile_AndTheNextStartWritesTheSessionValue()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        rig.SimTakes = AsDegrees;
        await rig.ToNotNormalAsync();

        await rig.Service.StopAsync(CancellationToken.None);
        Assert.True(rig.FileThere);

        rig.SimTakes = written => written;
        rig.Restart();
        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off; // also with the option off
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.StepsAsync(3, 0);

        // 0.05483 is not the 0 of the app and not the session value: it is not "MSFS has its own value".
        Assert.Equal(Session, rig.SimValue, 5);
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task AStop_ReadsItsRestoreBack_AndWritesAgainWhenItArrivedWrong()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(60);
        await rig.StepAsync(140);
        await rig.StepAsync(140);
        var wrong = 1;
        rig.SimTakes = written => wrong-- > 0 ? AsDegrees(written) : written;

        await rig.Service.StopAsync(CancellationToken.None);

        Assert.Equal([0.0, Session, Session], rig.Written());
        Assert.Equal(Session, rig.SimValue, 5);
        Assert.False(rig.FileThere);
    }

    // ---- a foreign writer is still a foreign writer ----

    [Fact]
    public async Task AChangeWithNoWriteOfTheApp_AfterAReadBack_IsStillAnotherProgram()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        await rig.StepAsync(119.9);  // released
        await rig.StepAsync(110);    // read back
        Assert.Equal("armed", rig.Service.Status.State);

        await rig.StepsAsync(10, 30);
        rig.SimValue = 0.35;         // nobody of the app wrote this
        await rig.StepAsync(30);

        Assert.Equal("foreign-writer", rig.Service.Status.State);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal([0.0, Session], rig.Written()); // nothing is written back
        await rig.StepsAsync(20, 30);
        Assert.Equal([0.0, Session], rig.Written());
        var foreign = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
        Assert.Equal(0.35, foreign.GetProperty("seenRad").GetDouble());
    }

    [Fact]
    public async Task ASlowMsfs_ThatSendsTheNewValueInsideOneSecond_IsNoMismatch()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(60);
        var held = new Queue<double>();
        rig.SimTakes = written =>
        {
            held.Enqueue(written);
            return rig.SimValue; // not yet
        };

        await rig.StepAsync(140);          // the 0 is written
        await rig.StepsAsync(3, 140);      // 0.6 s: MSFS still sends the old value
        Assert.Equal("capped", rig.Service.Status.State);
        rig.SimValue = held.Dequeue();     // now it sends the 0
        await rig.StepAsync(140);

        Assert.Equal("capped", rig.Service.Status.State);
        Assert.Equal([0.0], rig.Written());
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    // ---- "Restore normal steering" ----

    [Fact]
    public async Task TheButton_WithTheOptionOff_WritesTheNormalValue_ReadsItBack_AndLeavesARecord()
    {
        await using var rig = new Rig(_dir, enabled: false, simValue: 0.05483); // the state of the flight, the app started new
        await rig.StepAsync(0);
        Assert.True(rig.Service.Status.CanRestore);

        var result = await rig.Service.RestoreNormalAsync();

        Assert.True(result.Ok);
        Assert.Equal(Math.PI, result.ToRad, 5);    // no session value known: 180 degrees
        Assert.Equal(Math.PI, rig.SimValue, 5);
        Assert.Equal([Math.PI], rig.Written());
        var record = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ManualRestoreEvent));
        Assert.Equal(3.14159, record.GetProperty("toRad").GetDouble());
        Assert.True(record.GetProperty("ok").GetBoolean());
        Assert.True(record.TryGetProperty("fromRad", out _));
    }

    [Fact]
    public async Task TheButton_AfterAForeignWriter_WritesTheSessionValue_NotAConstant()
    {
        await using var rig = new Rig(_dir, simValue: 2.5);
        await rig.StepAsync(30);
        rig.SimValue = 0.35;
        await rig.StepAsync(30);
        Assert.Equal("foreign-writer", rig.Service.Status.State);

        var result = await rig.Service.RestoreNormalAsync();

        Assert.True(result.Ok);
        Assert.Equal(0.35, result.FromRad!.Value, 5);
        Assert.Equal(2.5, result.ToRad);
        Assert.Equal(2.5, rig.SimValue);
        Assert.Equal("foreign-writer", rig.Service.Status.State); // the cap itself starts again with the option off and on
    }

    [Fact]
    public async Task TheButton_EndsTheNotNormalState()
    {
        await using var rig = new Rig(_dir);
        await rig.FlyToTheLandingRollAsync();
        rig.SimTakes = AsDegrees;
        await rig.ToNotNormalAsync();
        Assert.True(rig.Service.LimitNotNormal);

        rig.SimTakes = written => written;
        var result = await rig.Service.RestoreNormalAsync();

        Assert.True(result.Ok);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Equal(2, rig.LimitChanges);
        Assert.False(rig.FileThere);
        await rig.StepsAsync(5, 20);
        Assert.Equal("armed", rig.Service.Status.State);
    }

    [Fact]
    public async Task TheButton_WhenMsfsDoesNotTakeTheValue_SaysSo()
    {
        await using var rig = new Rig(_dir, enabled: false, simValue: 0.05483);
        await rig.StepAsync(0);
        rig.SimTakes = AsDegrees;

        var result = await rig.Service.RestoreNormalAsync();

        Assert.Equal("mismatch", result.Outcome);
        Assert.Equal(0.05483, result.ReadRad!.Value, 5);
        var record = Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ManualRestoreEvent));
        Assert.False(record.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task TheButton_WritesNothing_WithATug_AndWithMsfsNotConnected()
    {
        await using var rig = new Rig(_dir);
        await rig.StepAsync(0);

        rig.Sim.Push("L:FSDT_VAR_Frozen", 1);
        Assert.False(rig.Service.Status.CanRestore);
        Assert.Equal("tug", (await rig.Service.RestoreNormalAsync()).Outcome);

        rig.Sim.Push("L:FSDT_VAR_Frozen", 0);
        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected);
        Assert.False(rig.Service.Status.CanRestore);
        Assert.Equal("no-sim", (await rig.Service.RestoreNormalAsync()).Outcome);

        Assert.Empty(rig.Written());
    }

    // ---- the First Officer's line ----

    private sealed class FakeCap : ISteeringCapStatus
    {
        public SteeringCapStatus Status => new(true, "armed", null, null, null, null);

        public bool LimitNotNormal { get; private set; }

        public event EventHandler? LimitNotNormalChanged;

        public void Set(bool notNormal)
        {
            LimitNotNormal = notNormal;
            LimitNotNormalChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [Fact]
    public async Task TheFirstOfficer_SaysTheLineOneTime_AtTheFirstFault()
    {
        var cap = new FakeCap();
        var arbiter = new FakeArbiter();
        var log = SpeechTestSupport.TempEventLog();
        using var advisory = new SteeringLimitAdvisoryService(arbiter, log, NullLogger<SteeringLimitAdvisoryService>.Instance, cap);
        advisory.Start();

        cap.Set(true);
        cap.Set(false);
        cap.Set(true);

        var line = Assert.Single(arbiter.Requests);
        Assert.Equal("Nose-wheel steering limit is not normal \u2014 check steering.", line.Text);
        Assert.Equal(SteeringLimitAdvisoryService.Tag, line.Tag);
        Assert.Equal(SpeechPriority.High, line.Priority);
        Assert.Null(line.Ttl); // late is better than not said

        await log.DisposeAsync();
        Assert.Single(File.ReadAllLines(log.Path), text => text.Contains(SteeringLimitAdvisoryService.AdvisoryEvent, StringComparison.Ordinal));
    }

    [Fact]
    public void TheFirstOfficersLine_HasNoSwitch_TheGroundVoicesSwitchIsNotRead()
    {
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "src", "ProsimCompanion.Speech", "Crew", "SteeringLimitAdvisoryService.cs"));

        Assert.DoesNotContain("GroundVoicesEnabled", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IOptionsMonitor", source, StringComparison.Ordinal);
    }

    /// <summary>The cap has one write to MSFS, in one place (the unit of the write is decided there).</summary>
    [Fact]
    public void TheCap_HasOneWriteCall()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Core", "Steering", "SteeringCap.cs"));

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(source, @"\.WriteAsync\("));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ProsimCompanion.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
