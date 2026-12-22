using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Steering;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using Xunit;

namespace ProsimCompanion.Core.Tests.Steering;

/// <summary>
/// rc.22, EC: "MSFS nose-wheel steering" = "Follow ProSim's nose wheel". The owner on the
/// flight of 2026-12-22: "small pedal inputs swing the nose too much" on the take-off roll
/// (at 76 kt ProSim's nose wheel had 0.1 degrees and the MSFS nose gear 0.27). On the ground
/// from 40 kt the MSFS limit is ProSim's own angle plus a margin; 0 from 130 kt and in the
/// air; below 35 kt and on each stop path the session value. Each write is the degree number
/// through the radians definition (EA2) and is read back in radians (EB).
/// </summary>
public sealed class SteeringFollowRc22Tests : IDisposable
{
    private const string Angle = "NOSEWHEEL MAX STEERING ANGLE";
    private const double Session = Math.PI;
    private static readonly string Nosewheel = ProsimDataRefNames.FcNosewheel.Name;

    private static double Deg(double rad) => rad * 180.0 / Math.PI;

    private static double Rad(double deg) => deg * Math.PI / 180.0;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-steering-follow-" + Guid.NewGuid().ToString("N"));

    public SteeringFollowRc22Tests() => Directory.CreateDirectory(_dir);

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

    /// <summary>The cap in follow mode with an MSFS (the raw-degrees MSFS of the rig, in the
    /// shared fake) and a ProSim that gives its nose-wheel angle.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public Rig(string dir, MsfsNosewheelSteeringMode mode = MsfsNosewheelSteeringMode.FollowProsim, double simValue = Session)
        {
            StatePath = Path.Combine(dir, "steering-cap.json");
            Log = new JsonlEventLog(Path.Combine(dir, "log-" + Guid.NewGuid().ToString("N")), NullLogger<JsonlEventLog>.Instance);
            Options.MsfsNosewheelSteering = mode;
            Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
            Connections.Set(Subsystems.Prosim, ConnectionState.Connected);
            Tug = new GroundTugWatch(Sim, Flight);
            _ = Tug.Active;
            Service = Create();
            SimValue = simValue;
        }

        public string StatePath { get; }
        public SteeringOptions Options { get; } = new();
        public ConnectionStatusStore Connections { get; } = new();
        public TableSimVars Sim { get; } = new();
        public FakeDataRefs Prosim { get; } = new();
        public FakeFlightSource Flight { get; } = new() { Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = true } };
        public GroundTugWatch Tug { get; }
        public JsonlEventLog Log { get; }
        public SteeringCapService Service { get; private set; }
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 0, 28, 0, TimeSpan.Zero);
        public double SimValue { get; set; }

        /// <summary>What MSFS stores for a write of the app. Default: the value as written.</summary>
        public Func<double, double> SimTakes { get; set; } = written => written;

        /// <summary>MSFS sends a value this many steps after it took it (0 = at the next step).</summary>
        public int ReadLagSteps { get; set; }

        private readonly Queue<double> _onTheWay = new();
        private int _applied;

        public SteeringCapService Create()
        {
            var service = new SteeringCapService(
                OptionsSupport.Monitor(Options), Connections,
                new SteeringCapStateFile(NullLogger<SteeringCapStateFile>.Instance, StatePath),
                Log, NullLogger<SteeringCapService>.Instance, Tug, Sim, () => Now, Prosim)
            {
                Delay = (_, _) =>
                {
                    Apply();
                    Sim.Push(Angle, SimValue);
                    return Task.CompletedTask;
                },
            };
            return service;
        }

        public void Restart()
        {
            Service.Dispose();
            Service = Create();
        }

        private void Apply()
        {
            for (; _applied < Sim.Writes.Count; _applied++)
            {
                SimValue = SimTakes(Sim.Writes[_applied].Value);
            }
        }

        /// <summary>One tick: MSFS sends what it has, the app decides, MSFS takes a new write.</summary>
        public async Task StepAsync(double groundSpeedKt, double? prosimNosewheelDeg = 0, bool onGround = true, int ms = 100)
        {
            Now += TimeSpan.FromMilliseconds(ms);
            _ = Service.Status;
            Sim.Push("GROUND VELOCITY", groundSpeedKt);
            Sim.Push("SIM ON GROUND", onGround ? 1 : 0);
            if (prosimNosewheelDeg is { } nosewheel)
            {
                Prosim.Values[Nosewheel] = nosewheel;
            }
            else
            {
                Prosim.Values.Remove(Nosewheel);
            }

            _onTheWay.Enqueue(SimValue);
            while (_onTheWay.Count > ReadLagSteps + 1)
            {
                _onTheWay.Dequeue();
            }

            Sim.Push(Angle, _onTheWay.Peek());
            await Service.TickAsync();
            Apply();
        }

        public async Task StepsAsync(int count, double groundSpeedKt, double? prosimNosewheelDeg = 0, bool onGround = true, int ms = 100)
        {
            for (var i = 0; i < count; i++)
            {
                await StepAsync(groundSpeedKt, prosimNosewheelDeg, onGround, ms);
            }
        }

        public double[] WrittenDeg() => [.. Sim.Writes.Select(write => Math.Round(Deg(write.Value), 3))];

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

    // ---- the setting ----

    [Fact]
    public void TheSetting_IsOffByDefault_AndTheMarginIsHalfADegree()
    {
        var options = new SteeringOptions();
        Assert.Equal(MsfsNosewheelSteeringMode.Off, options.MsfsNosewheelSteering);
        Assert.Equal(0.5, options.FollowMarginDegrees);
        Assert.Equal(0.5, options.EffectiveFollowMarginDegrees);

        options.FollowMarginDegrees = 0;
        Assert.Equal(0.1, options.EffectiveFollowMarginDegrees);
        options.FollowMarginDegrees = 40;
        Assert.Equal(5, options.EffectiveFollowMarginDegrees);
        options.FollowMarginDegrees = double.NaN;
        Assert.Equal(0.5, options.EffectiveFollowMarginDegrees);
    }

    [Fact]
    public void TheModeNames_AreTheNamesOfTheSettingsFile()
    {
        Assert.Equal("off", SteeringCapStatus.ModeName(MsfsNosewheelSteeringMode.Off));
        Assert.Equal("removeAbove130", SteeringCapStatus.ModeName(MsfsNosewheelSteeringMode.RemoveAbove130));
        Assert.Equal("followProsim", SteeringCapStatus.ModeName(MsfsNosewheelSteeringMode.FollowProsim));
    }

    [Theory]
    [InlineData(0.0, 0.5, 0.5)]
    [InlineData(0.1, 0.5, 0.6)]
    [InlineData(-0.6, 0.5, 1.1)]
    [InlineData(6.0, 0.5, 6.5)]
    [InlineData(0.123, 0.2, 0.32)]
    public void TheLimit_IsTheSizeOfProSimsAngle_PlusTheMargin(double prosimDeg, double margin, double limitDeg)
        => Assert.Equal(limitDeg, Deg(SteeringCapCore.FollowLimitRad(prosimDeg, margin)), 9);

    // ---- the A320 schedule, end to end ----

    /// <summary>The take-off roll of the flight of 2026-12-22 (ground speed, ProSim's
    /// nose-wheel angle): the MSFS nose gear had up to 0.37 degrees where ProSim had 0.1.</summary>
    [Fact]
    public async Task TheTakeOffRoll_OfTheFlight_HoldsMsfsAtProSimsAnglePlusTheMargin()
    {
        await using var rig = new Rig(_dir);

        await rig.StepsAsync(5, 13, 6.0);              // taxi, full pedal: 6 degrees in ProSim
        await rig.StepsAsync(6, 30, 2.0);
        Assert.Empty(rig.Sim.Writes);                  // below 40 kt nothing is written
        Assert.Equal(Session, rig.SimValue);

        await rig.StepsAsync(6, 41, -0.3);
        Assert.Equal(0.8, Deg(rig.SimValue), 6);       // 0.3 + 0.5
        Assert.Equal(SteeringCapStatus.StateFollowing, rig.Service.Status.State);

        await rig.StepsAsync(6, 55, -0.6);
        Assert.Equal(1.1, Deg(rig.SimValue), 6);

        await rig.StepsAsync(6, 76, 0.1);              // pedal 0.04 to 0.05 at 76 kt
        Assert.True(Deg(rig.SimValue) <= 0.6 + 1e-9, $"limit {Deg(rig.SimValue)}");
        Assert.Equal(0.6, rig.Service.Status.LimitDeg);

        await rig.StepsAsync(6, 105, 0.1);             // the same limit: no write
        await rig.StepsAsync(6, 110, -0.3);
        Assert.Equal(0.8, Deg(rig.SimValue), 6);
        await rig.StepsAsync(6, 123, 0.0);
        Assert.Equal(0.5, Deg(rig.SimValue), 6);       // the margin alone

        await rig.StepsAsync(6, 131, 0.0);
        Assert.Equal(0.0, rig.SimValue);               // 130 kt and more: 0

        await rig.StepsAsync(6, 150, 0.0, onGround: false);
        Assert.Equal(0.0, rig.SimValue);               // lift-off: 0 stays
        Assert.Equal(0.0, rig.Service.Status.LimitDeg);

        // Each write is the degree number through the radians definition (EA2). A limit is
        // never under ProSim's angle plus the margin (while the angle moves it is more).
        Assert.All(rig.Sim.UnitWrites, write => Assert.Equal("radians", write.Unit));
        Assert.Equal(0.0, rig.Sim.UnitWrites[^1].Value);
        Assert.All(rig.Sim.UnitWrites.SkipLast(1), write => Assert.True(write.Value >= 0.5 - 1e-9, $"{write.Value}"));
        Assert.Empty(rig.Prosim.Writes);               // nothing is written to ProSim
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    [Fact]
    public async Task Below35Kt_NothingIsEverWritten_TaxiAndTillerAreNotTouched()
    {
        await using var rig = new Rig(_dir);

        for (var speed = 0.0; speed < 35; speed += 0.5)
        {
            await rig.StepAsync(speed, 75.0);          // the tiller: 75 degrees
        }

        await rig.StepsAsync(20, 34.9, -75.0);
        await rig.StepsAsync(20, 39.9, 20.0);          // not yet 40 kt

        Assert.Empty(rig.Sim.Writes);
        Assert.False(rig.FileThere);
        Assert.Equal("armed", rig.Service.Status.State);
        Assert.Null(rig.Service.Status.LimitDeg);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.FollowEvent));
    }

    [Fact]
    public async Task FollowStartsAt40Kt_AndEndsBelow35Kt()
    {
        await using var rig = new Rig(_dir);

        await rig.StepsAsync(2, 39.9, 1.0);
        Assert.Empty(rig.Sim.Writes);
        await rig.StepsAsync(2, 40, 1.0);
        Assert.Equal(1.5, Deg(rig.SimValue), 6);
        Assert.True(rig.FileThere);                    // a crash now: the next start puts the session value back

        await rig.StepsAsync(3, 36, 1.0);              // between the two speeds: still following
        Assert.Equal(1.5, Deg(rig.SimValue), 6);

        await rig.StepsAsync(2, 34.9, 1.0);
        Assert.Equal(Session, rig.SimValue);           // the session value is back
        Assert.Equal("armed", rig.Service.Status.State);
        Assert.False(rig.FileThere);

        await rig.StepsAsync(3, 37, 1.0);              // not 40 kt again: nothing
        Assert.Equal([1.5, 180.0], rig.WrittenDeg());
    }

    [Fact]
    public async Task TheLandingRoll_Has0Above130Kt_FollowsDownTo35Kt_ThenTheSessionValue()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(6, 140, 0.0, onGround: false);   // the app starts in the air: 0
        Assert.Equal(0.0, rig.SimValue);

        await rig.StepsAsync(6, 135, 0.0);             // touch-down above 130 kt: 0 stays
        Assert.Equal(0.0, rig.SimValue);
        await rig.StepsAsync(6, 129, 0.0);             // 2 kt under 130: still 0
        Assert.Equal(0.0, rig.SimValue);

        await rig.StepsAsync(6, 127, 0.0);
        Assert.Equal(0.5, Deg(rig.SimValue), 6);
        await rig.StepsAsync(6, 90, -1.2);
        Assert.Equal(1.7, Deg(rig.SimValue), 6);
        await rig.StepsAsync(6, 45, 4.0);
        Assert.Equal(4.5, Deg(rig.SimValue), 6);
        await rig.StepsAsync(6, 36, 5.5);
        Assert.Equal(6.0, Deg(rig.SimValue), 6);

        await rig.StepsAsync(6, 34, 6.0);
        Assert.Equal(Session, rig.SimValue);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.False(rig.FileThere);

        var cap = await rig.PayloadsAsync(SteeringCapCore.CapEvent);
        Assert.Equal(["capped", "released"], cap.Select(e => e.GetProperty("state").GetString()));
        Assert.Equal("below-35", cap[^1].GetProperty("reason").GetString());
    }

    // ---- a nose wheel that moves fast (owner addition, 2026-12-22) ----

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(4.0, 1.0)]     // 4 degrees a second: 1 degree more
    [InlineData(-20.0, 5.0)]   // the sign of the rate does not count
    [InlineData(40.0, 10.0)]
    [InlineData(200.0, 10.0)]  // not more than 10 degrees
    public void TheLimit_AlsoHasTheRateOfTheAngle_TimesAQuarterOfASecond(double rate, double extraDeg)
        => Assert.Equal(1.0 + 0.5 + extraDeg, Deg(SteeringCapCore.FollowLimitRad(1.0, 0.5, rate)), 9);

    /// <summary>The tiller goes from 0 to 60 degrees at 20 degrees a second, at 45 kt. MSFS
    /// has a new limit one to two samples (0.1 to 0.2 s) after ProSim's angle changed: the
    /// limit that is in MSFS is never under the angle ProSim has at that moment.</summary>
    [Theory]
    [InlineData(100, 0)]   // 10 ticks a second, MSFS has the limit at the next sample
    [InlineData(100, 1)]   // and 0.2 s late
    [InlineData(50, 0)]    // the timer of follow mode: 20 ticks a second
    [InlineData(50, 3)]    // 0.2 s late
    public async Task ATillerRampOf20DegreesASecond_At45Kt_TheMsfsLimitIsNeverUnderProSimsAngle(int tickMs, int lateTicks)
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(10, 45, 0.0, ms: tickMs);
        Assert.Equal(0.5, Deg(rig.SimValue), 6);

        // ProSim has a new value each 100 ms, as its dataref does.
        var limits = new List<double>();   // what the app wrote at each tick
        var angles = new List<double>();   // what ProSim had at each tick
        var ticksPerSample = 100 / tickMs;
        for (var tick = 0; tick < 6000 / tickMs; tick++)
        {
            var seconds = tick / ticksPerSample * 0.1;
            var angle = seconds <= 3 ? 20.0 * seconds : seconds <= 4 ? 60.0 : Math.Max(0, 60.0 - 20.0 * (seconds - 4)); // up, hold, back
            await rig.StepAsync(45, angle, ms: tickMs);
            angles.Add(angle);
            limits.Add(Deg(rig.SimValue));
        }

        // The limit MSFS has at a tick is the one the app wrote lateTicks + 1 ticks before.
        // The start of the ramp can not be known before its first sample is there: from
        // the moment MSFS has the first limit that was made with that sample, the limit is
        // never under ProSim's angle.
        var late = lateTicks + 1;
        var firstMove = angles.FindIndex(angle => angle > 0);
        for (var tick = firstMove + late; tick < angles.Count; tick++)
        {
            Assert.True(limits[tick - late] >= angles[tick] - 1e-9, $"tick {tick}: limit {limits[tick - late]} < ProSim {angles[tick]}");
        }

        Assert.InRange(limits.Max(), 65.5 - 1e-6, 70.5);           // 60 + margin + the rate part (5; not more than 10)
        await rig.StepsAsync(10, 45, 0.0, ms: tickMs);
        Assert.Equal(0.5, Deg(rig.SimValue), 6);                   // at rest: the margin alone
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    // ---- how often ----

    [Fact]
    public async Task ANewLimit_IsWrittenOnlyForAChangeOfMoreThanATenthOfADegree()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(2, 60, 1.0);
        Assert.Equal([1.5], rig.WrittenDeg());

        // The angle moves slowly (0.01 degrees each 100 ms: the rate adds 0.025 degrees).
        for (var angle = 1.0; angle < 1.065; angle += 0.01)
        {
            await rig.StepAsync(60, angle);            // up to 0.06 more: no write
        }

        await rig.StepsAsync(6, 60, 1.06);
        Assert.Equal([1.5], rig.WrittenDeg());

        for (var angle = 1.06; angle < 1.205; angle += 0.01)
        {
            await rig.StepAsync(60, angle);
        }

        await rig.StepsAsync(6, 60, 1.2);
        Assert.InRange(Deg(rig.SimValue), 1.6, 1.8);   // within one step of 1.2 + 0.5
        Assert.InRange(rig.Sim.Writes.Count, 2, 3);    // 1.5, then one or two steps of more than 0.1
    }

    [Fact]
    public async Task AtMost20WritesASecond()
    {
        await using var rig = new Rig(_dir);
        var angle = 1.0;
        for (var i = 0; i < 100; i++)                  // 1 s, a tick each 10 ms, a new angle each tick
        {
            angle += 0.2;
            await rig.StepAsync(60, angle, ms: 10);
        }

        Assert.InRange(rig.Sim.Writes.Count, 15, 20);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    // ---- MSFS sends the value late ----

    [Fact]
    public async Task ALimitThatChangesEachTick_WithAnMsfsThatAnswersLate_IsNoMismatch_AndNoOtherProgram()
    {
        await using var rig = new Rig(_dir) { ReadLagSteps = 2 };
        for (var i = 0; i < 60; i++)                   // 6 s at 10 a second
        {
            await rig.StepAsync(70, 2.0 * Math.Sin(i / 3.0));
        }

        Assert.True(rig.Sim.Writes.Count > 30);
        Assert.Equal(SteeringCapStatus.StateFollowing, rig.Service.Status.State);
        Assert.False(rig.Service.LimitNotNormal);
        Assert.Null(rig.Service.Status.ForeignSeenRad);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.MismatchEvent));
    }

    [Fact]
    public async Task ALimitThatGoesUpAndBack_WithAnMsfsThatAnswersLate_IsNoOtherProgram()
    {
        await using var rig = new Rig(_dir) { ReadLagSteps = 2 };
        await rig.StepsAsync(6, 70, 1.0);
        await rig.StepAsync(70, 1.5);                  // up
        await rig.StepAsync(70, 1.0);                  // and back to the value MSFS still sends
        await rig.StepsAsync(15, 70, 1.0);

        Assert.Equal(1.5, Deg(rig.SimValue), 6);
        Assert.Equal(SteeringCapStatus.StateFollowing, rig.Service.Status.State);
        Assert.Null(rig.Service.Status.ForeignSeenRad);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
    }

    // ---- never in a pushback or a tow ----

    [Fact]
    public async Task WithATug_NothingIsWritten()
    {
        await using var rig = new Rig(_dir);
        rig.Sim.Push("L:FSDT_VAR_Frozen", 1);
        await rig.StepsAsync(10, 60, 2.0);
        Assert.Empty(rig.Sim.Writes);

        rig.Sim.Push("L:FSDT_VAR_Frozen", 0);
        await rig.StepsAsync(2, 60, 2.0);
        Assert.Equal([2.5], rig.WrittenDeg());
    }

    // ---- each restore path ----

    [Fact]
    public async Task TheModeOff_PutsTheSessionValueBack()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);
        Assert.Equal(0.9, Deg(rig.SimValue), 6);

        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off;
        await rig.StepsAsync(3, 80, 0.4);

        Assert.Equal(Session, rig.SimValue);
        Assert.Equal("off", rig.Service.Status.State);
        Assert.False(rig.FileThere);
        var restored = (await rig.PayloadsAsync(SteeringCapCore.CapEvent))[^1];
        Assert.Equal("restored", restored.GetProperty("state").GetString());
        Assert.Equal("option-off", restored.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task TheStopOfTheApp_PutsTheSessionValueBack_AndReadsItBack()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);

        await rig.Service.StopAsync(CancellationToken.None);

        Assert.Equal(Session, rig.SimValue);
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task AfterACrash_TheNextStartPutsTheSessionValueBack_WhateverTheLimitWas()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);
        Assert.Equal(0.9, Deg(rig.SimValue), 6);
        Assert.True(rig.FileThere);
        var writes = rig.Sim.Writes.Count;

        rig.Restart();                                 // the app died with 0.9 degrees in MSFS
        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.Off;   // and the setting does not matter
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.StepsAsync(3, 0, 0.0);

        Assert.Equal(writes + 1, rig.Sim.Writes.Count);
        Assert.Equal(Session, rig.SimValue);
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task AfterACrash_WithTheSessionValueInMsfs_NothingIsWritten()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);
        var writes = rig.Sim.Writes.Count;

        rig.Restart();
        rig.SimValue = Session;                        // MSFS was started new
        await rig.Service.StartAsync(CancellationToken.None);
        await rig.StepsAsync(3, 0, 0.0);

        Assert.Equal(writes, rig.Sim.Writes.Count);
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task AfterAnMsfsDisconnect_TheSessionValueGoesBack()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);

        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Disconnected);
        await rig.StepsAsync(2, 80, 0.4);
        rig.Connections.Set(Subsystems.SimConnect, ConnectionState.Connected);
        await rig.StepsAsync(3, 20, 0.0);

        Assert.Equal(Session, rig.SimValue);
        Assert.False(rig.FileThere);
    }

    [Fact]
    public async Task WithNoValueOfProSim_TheSessionValueGoesBack_AndFollowStartsAgainWithAValue()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);
        Assert.Equal(0.9, Deg(rig.SimValue), 6);

        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Disconnected);
        await rig.StepsAsync(3, 80, 0.4);
        Assert.Equal(Session, rig.SimValue);           // MSFS steers as with the option off

        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        await rig.StepsAsync(3, 80, 0.4);
        Assert.Equal(0.9, Deg(rig.SimValue), 6);

        var cap = await rig.PayloadsAsync(SteeringCapCore.CapEvent);
        Assert.Equal("prosim-unknown", cap[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ZeroInTheAir_NeedsNoProSim()
    {
        await using var rig = new Rig(_dir);
        rig.Connections.Set(Subsystems.Prosim, ConnectionState.Disconnected);

        await rig.StepsAsync(3, 150, null, onGround: false);

        Assert.Equal(0.0, rig.SimValue);
    }

    // ---- another program; a write that does not arrive ----

    [Fact]
    public async Task AnotherProgram_IsStillSeen_AndTheAppStops()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(15, 80, 0.4);             // the limit is read back and stays

        rig.SimValue = 1.2;                            // RudderFix writes its value
        await rig.StepsAsync(3, 80, 0.4);

        Assert.Equal("foreign-writer", rig.Service.Status.State);
        var writes = rig.Sim.Writes.Count;
        await rig.StepsAsync(10, 80, 2.0);
        Assert.Equal(writes, rig.Sim.Writes.Count);    // nothing more is written
        Assert.Single(await rig.PayloadsAsync(SteeringCapCore.ForeignEvent));
    }

    [Fact]
    public async Task AFollowWriteThatDoesNotArrive_IsAMismatch_ThenTheLimitIsNotNormal_AndTheSessionValueIsTried()
    {
        await using var rig = new Rig(_dir);
        rig.SimTakes = written => written < 3 ? written * 0.5 : written;   // MSFS takes a small limit wrong

        await rig.StepsAsync(12, 80, 0.4);             // write, write again, 1 s: not normal
        Assert.True(rig.Service.LimitNotNormal);
        Assert.Equal(0.45, Deg(rig.SimValue), 6);
        await rig.StepsAsync(30, 80, 0.4);             // the session value each 2 s

        Assert.Equal(Session, rig.SimValue);           // the retry of the session value arrived
        Assert.False(rig.Service.LimitNotNormal);
        var writes = rig.Sim.Writes.Count;
        await rig.StepsAsync(20, 80, 0.4);             // no new follow before the aircraft was below 35 kt
        Assert.Equal(writes, rig.Sim.Writes.Count);

        rig.SimTakes = written => written;
        await rig.StepsAsync(6, 30, 0.0);
        await rig.StepsAsync(6, 60, 0.4);
        Assert.Equal(0.9, Deg(rig.SimValue), 6);       // a new take-off roll is a new try

        var mismatches = await rig.PayloadsAsync(SteeringCapCore.MismatchEvent);
        Assert.Equal([1, 2], mismatches.Select(m => m.GetProperty("attempt").GetInt32()));
    }

    [Fact]
    public void TheReadBackToleranceOfAFollowWrite_IsUnderAThirdOfTheWriteStep()
    {
        Assert.Equal(0.0005, SteeringCapCore.FollowReadBackToleranceRad);
        Assert.True(SteeringCapCore.FollowReadBackToleranceRad < SteeringCapCore.FollowStepRad / 3);
        Assert.Equal(0.1, Deg(SteeringCapCore.FollowStepRad), 9);
        Assert.Equal(TimeSpan.FromMilliseconds(50), SteeringCapCore.FollowWriteEvery);
    }

    // ---- the events ----

    [Fact]
    public async Task SteeringFollow_IsRecordedOnAStateChange_AndOneTimeASecondWhileFollowing()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(5, 20, 0.1);              // off: no event
        await rig.StepsAsync(30, 76, 0.1);             // 3 s of following
        await rig.StepsAsync(10, 135, 0.0);            // 1 s of 0
        await rig.StepsAsync(10, 150, 0.0, onGround: false);
        await rig.StepsAsync(3, 120, 0.0);             // down again: follows
        await rig.StepsAsync(3, 30, 0.0);              // off

        var events = await rig.PayloadsAsync(SteeringCapCore.FollowEvent);
        var states = events.Select(e => e.GetProperty("state").GetString()).ToList();
        Assert.Equal("following", states[0]);
        Assert.Equal(["zero", "following", "off"], states.Skip(states.IndexOf("zero")));
        Assert.InRange(states.Count(state => state == "following"), 4, 5);   // 3 s: 3 or 4, and the one after the 0
        var first = events[0];
        Assert.Equal(0.6, first.GetProperty("limitDeg").GetDouble());
        Assert.Equal(0.1, first.GetProperty("prosimNwDeg").GetDouble());
        Assert.Equal(76, first.GetProperty("gsKt").GetDouble());
        Assert.False(events[^1].TryGetProperty("limitDeg", out var none) && none.ValueKind != JsonValueKind.Null); // off: no limit of the app
    }

    [Fact]
    public async Task TheSteeringSample_HasTheModeAndTheLimit()
    {
        await using var rig = new Rig(_dir);
        var options = new DiagnosticsOptions { RecordSteeringSamples = true };
        using var probe = new SteeringProbeService(
            OptionsSupport.Monitor(options), rig.Log, NullLogger<SteeringProbeService>.Instance, rig.Sim, rig.Prosim, rig.Service);
        probe.Tick(rig.Now);
        await rig.StepsAsync(3, 76, 0.1);
        rig.Sim.Push("RUDDER POSITION", 0.026);

        probe.Tick(rig.Now.AddMilliseconds(100));

        var sample = (await rig.PayloadsAsync(SteeringProbeCore.SampleEvent))[^1];
        Assert.Equal("followProsim", sample.GetProperty("capMode").GetString());
        Assert.Equal(0.6, sample.GetProperty("capLimitDeg").GetDouble());
    }

    // ---- the other mode is as it was ----

    [Fact]
    public async Task RemoveAbove130_DoesNotFollow()
    {
        await using var rig = new Rig(_dir, MsfsNosewheelSteeringMode.RemoveAbove130);
        await rig.StepsAsync(5, 80, 2.0, ms: 200);
        Assert.Empty(rig.Sim.Writes);

        await rig.StepsAsync(2, 131, 0.0, ms: 200);
        Assert.Equal(0.0, rig.SimValue);
        Assert.Equal("capped", rig.Service.Status.State);
        Assert.Equal("removeAbove130", rig.Service.Status.Mode);
        Assert.Empty(await rig.PayloadsAsync(SteeringCapCore.FollowEvent));
    }

    [Fact]
    public async Task FromFollowToRemoveAbove130_OnTheRoll_PutsTheSessionValueBack()
    {
        await using var rig = new Rig(_dir);
        await rig.StepsAsync(3, 80, 0.4);

        rig.Options.MsfsNosewheelSteering = MsfsNosewheelSteeringMode.RemoveAbove130;
        await rig.StepsAsync(3, 80, 0.4);

        Assert.Equal(Session, rig.SimValue);
        Assert.Equal("armed", rig.Service.Status.State);
    }

    // ---- guards ----

    [Fact]
    public void TheCap_ReadsProSim_AndWritesNothingToIt()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Core", "Steering", "SteeringCap.cs"));
        Assert.DoesNotContain("_dataRefs.WriteAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_dataRefs!.WriteAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PressMomentaryAsync", source, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(source, @"\.WriteAsync\("));
        Assert.DoesNotContain("RudderPosition", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SteerInputControl", source, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ProsimCompanion.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
