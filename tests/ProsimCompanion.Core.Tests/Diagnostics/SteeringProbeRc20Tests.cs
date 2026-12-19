using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using Xunit;

namespace ProsimCompanion.Core.Tests.Diagnostics;

/// <summary>rc.20, CL: the nose-wheel steering probe. Logging only; the facts for the
/// steering limiter that comes later. The probe must never write to MSFS or ProSim.</summary>
public sealed class SteeringProbeRc20Tests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-steer-" + Guid.NewGuid().ToString("N"));

    public SteeringProbeRc20Tests() => Directory.CreateDirectory(_dir);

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

    private static SteeringReading Reading(bool? onGround, double speedKt = 0, double tiller = 0, double? maxAngleRad = null)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [SteeringProbeCore.GroundSpeedKt] = speedKt,
            ["prosimTillerTotal"] = tiller,
        };
        if (onGround is { } flag)
        {
            values[SteeringProbeCore.OnGround] = flag ? 1 : 0;
        }

        if (maxAngleRad is { } angle)
        {
            values[SteeringProbeCore.MaxAngleRad] = angle;
        }

        return new SteeringReading(values);
    }

    /// <summary>Runs ticks of 100 ms and counts the samples.</summary>
    private static int Samples(SteeringProbeCore core, ref DateTimeOffset now, int ticks, Func<int, SteeringReading> reading)
    {
        var count = 0;
        for (var i = 0; i < ticks; i++)
        {
            now += SteeringProbeCore.FastPeriod;
            if (core.ProcessTick(true, reading(i), now).Sample)
            {
                count++;
            }
        }

        return count;
    }

    // ---- the core ----

    [Fact]
    public void Parked_NothingMoves_OneSampleASecond()
    {
        var core = new SteeringProbeCore();
        var now = T0;

        Assert.Equal(5, Samples(core, ref now, 50, _ => Reading(onGround: true)));
    }

    [Fact]
    public void Taxiing_TenSamplesASecond()
    {
        var core = new SteeringProbeCore();
        var now = T0;

        Assert.Equal(50, Samples(core, ref now, 50, _ => Reading(onGround: true, speedKt: 12)));
    }

    [Fact]
    public void Parked_TheTillerMoves_TenSamplesASecond_AndBackToOneWhenItStops()
    {
        var core = new SteeringProbeCore();
        var now = T0;

        var moving = Samples(core, ref now, 20, i => Reading(onGround: true, tiller: i * 0.05));
        var still = Samples(core, ref now, 30, _ => Reading(onGround: true, tiller: 0.95));

        Assert.InRange(moving, 19, 20);        // the first tick has nothing to compare with
        Assert.InRange(still, 2, 4);
    }

    [Fact]
    public void BelowHalfAKnot_IsNotMoving()
    {
        var core = new SteeringProbeCore();
        var now = T0;

        Assert.Equal(5, Samples(core, ref now, 50, _ => Reading(onGround: true, speedKt: 0.4)));
    }

    [Fact]
    public void AfterLiftOff_SamplesGoOnForThirtySeconds_ThenStop()
    {
        var core = new SteeringProbeCore();
        var now = T0;
        Samples(core, ref now, 10, _ => Reading(onGround: true, speedKt: 140));

        var first30 = Samples(core, ref now, 300, _ => Reading(onGround: false, speedKt: 150));
        var after = Samples(core, ref now, 100, _ => Reading(onGround: false, speedKt: 160));

        Assert.InRange(first30, 299, 300);
        Assert.Equal(0, after);
    }

    [Fact]
    public void AppStartedInTheAir_NoSamples()
    {
        var core = new SteeringProbeCore();
        var now = T0;

        Assert.Equal(0, Samples(core, ref now, 50, _ => Reading(onGround: false, speedKt: 250)));
    }

    [Fact]
    public void NoOnGroundValue_NoSimLink_NoSamples()
    {
        var core = new SteeringProbeCore();
        var now = T0;

        Assert.Equal(0, Samples(core, ref now, 50, _ => Reading(onGround: null, speedKt: 10)));
    }

    [Fact]
    public void OptionOff_NoSamples_AndTheBaseLineIsForgotten()
    {
        var core = new SteeringProbeCore();
        core.ProcessTick(true, Reading(true, maxAngleRad: 1.3), T0);

        Assert.Equal(SteeringTick.None, core.ProcessTick(false, Reading(true, speedKt: 10, maxAngleRad: 0.13), T0.AddSeconds(1)));

        // On again: the first value is a new base line, not a change.
        Assert.Null(core.ProcessTick(true, Reading(true, maxAngleRad: 0.13), T0.AddSeconds(2)).MaxAngleChange);
    }

    [Fact]
    public void TheMaxAngle_FirstValueIsTheBaseLine_AChangeIsReported_ASmallShiftIsNot()
    {
        var core = new SteeringProbeCore();
        Assert.Null(core.ProcessTick(true, Reading(true, maxAngleRad: 1.3090), T0).MaxAngleChange);
        Assert.Null(core.ProcessTick(true, Reading(true, maxAngleRad: 1.3092), T0.AddSeconds(1)).MaxAngleChange);

        // 75 degrees to 7.5 degrees: what the forum tool did to the owner's tiller.
        var change = core.ProcessTick(true, Reading(true, maxAngleRad: 0.1309), T0.AddSeconds(2)).MaxAngleChange;

        Assert.NotNull(change);
        Assert.Equal(1.3092, change.FromRad, 4);
        Assert.Equal(0.1309, change.ToRad, 4);
    }

    [Fact]
    public void TheMaxAngle_ChangeIsReportedInTheAirToo_WithNoSample()
    {
        var core = new SteeringProbeCore();
        core.ProcessTick(true, Reading(false, maxAngleRad: 1.3), T0);

        var tick = core.ProcessTick(true, Reading(false, maxAngleRad: 3.14159), T0.AddSeconds(1));

        Assert.False(tick.Sample);
        Assert.NotNull(tick.MaxAngleChange);
    }

    // ---- the shell ----

    private sealed class Rig : IAsyncDisposable
    {
        public Rig(string dir, bool on)
        {
            Options.RecordSteeringSamples = on;
            Log = new JsonlEventLog(dir, NullLogger<JsonlEventLog>.Instance);
            Service = new SteeringProbeService(OptionsSupport.Monitor(Options), Log, NullLogger<SteeringProbeService>.Instance, Sim, Prosim);
        }

        public DiagnosticsOptions Options { get; } = new();
        public TableSimVars Sim { get; } = new();
        public FakeDataRefs Prosim { get; } = new();
        public JsonlEventLog Log { get; }
        public SteeringProbeService Service { get; }

        public async Task<List<JsonElement>> PayloadsAsync(string type)
        {
            var path = Log.Path;
            await Log.DisposeAsync();
            return [.. File.ReadAllLines(path)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .Where(e => e.GetProperty("type").GetString() == type)
                .Select(e => e.GetProperty("payload"))];
        }

        public ValueTask DisposeAsync()
        {
            Service.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task OptionOn_OnTheGround_ASampleHasTheMsfsAndTheProSimValues_WithTheirUnits()
    {
        await using var rig = new Rig(_dir, on: true);
        rig.Service.Tick(T0);                                   // opens the subscriptions
        rig.Sim.Push("SIM ON GROUND", 1);
        rig.Sim.Push("GROUND VELOCITY", 8.4);
        rig.Sim.Push("STEER INPUT CONTROL", 0);
        rig.Sim.Push("RUDDER POSITION", 0.62);
        rig.Sim.Push("GEAR CENTER STEER ANGLE", 4.65);
        rig.Sim.Push("NOSEWHEEL MAX STEERING ANGLE", 1.30900);  // radians = 75 degrees
        rig.Prosim.Values[ProsimDataRefNames.FcInputTillerTotal.Name] = 0.62;
        rig.Prosim.Values[ProsimDataRefNames.HydNwsOnGreen.Name] = true;
        rig.Prosim.Values[ProsimDataRefNames.FcMipAntiSkid.Name] = 1;

        rig.Service.Tick(T0.AddMilliseconds(100));

        var sample = Assert.Single(await rig.PayloadsAsync(SteeringProbeCore.SampleEvent));
        Assert.Equal(10, sample.GetProperty("rateHz").GetInt32());
        Assert.True(sample.GetProperty("onGround").GetBoolean());
        Assert.Equal(8.4, sample.GetProperty("groundSpeedKt").GetDouble());
        Assert.Equal(0, sample.GetProperty("steerInputControl").GetDouble());
        Assert.Equal(0.62, sample.GetProperty("rudderPosition").GetDouble());
        Assert.Equal(4.65, sample.GetProperty("gearCenterSteerAngleDeg").GetDouble());
        Assert.Equal(1.309, sample.GetProperty("nosewheelMaxSteeringAngleRad").GetDouble());
        Assert.Equal(75, sample.GetProperty("nosewheelMaxSteeringAngleDeg").GetDouble());
        Assert.Equal(0.62, sample.GetProperty("prosimTillerTotal").GetDouble());
        Assert.Equal(1, sample.GetProperty("prosimNwsOnGreen").GetDouble());
        Assert.Equal(1, sample.GetProperty("prosimAntiSkidNws").GetDouble());
        Assert.False(sample.TryGetProperty("n1Engine1", out _));   // MSFS gave no value: the field is left out
    }

    [Fact]
    public async Task AnotherWriterChangesTheMaxAngle_OneEventWithBothValues()
    {
        await using var rig = new Rig(_dir, on: true);
        rig.Service.Tick(T0);
        rig.Sim.Push("SIM ON GROUND", 1);
        rig.Sim.Push("NOSEWHEEL MAX STEERING ANGLE", 1.30900);
        rig.Service.Tick(T0.AddMilliseconds(100));

        rig.Sim.Push("NOSEWHEEL MAX STEERING ANGLE", 0.13090);
        rig.Service.Tick(T0.AddMilliseconds(200));
        rig.Service.Tick(T0.AddMilliseconds(300));

        var change = Assert.Single(await rig.PayloadsAsync(SteeringProbeCore.MaxAngleEvent));
        Assert.Equal(75, change.GetProperty("fromDeg").GetDouble());
        Assert.Equal(7.5, change.GetProperty("toDeg").GetDouble());
        Assert.Equal(0.1309, change.GetProperty("toRad").GetDouble());
        Assert.True(change.GetProperty("onGround").GetBoolean());
    }

    [Fact]
    public async Task OptionOff_NoSubscription_NoEvent()
    {
        await using var rig = new Rig(_dir, on: false);
        rig.Sim.Push("SIM ON GROUND", 1);

        for (var i = 0; i < 20; i++)
        {
            rig.Service.Tick(T0.AddMilliseconds(100 * i));
        }

        Assert.Empty(await rig.PayloadsAsync(SteeringProbeCore.SampleEvent));
    }

    [Fact]
    public async Task TheProbeNeverWrites_NotToMsfs_NotToProSim()
    {
        await using var rig = new Rig(_dir, on: true);
        rig.Service.Tick(T0);
        rig.Sim.Push("SIM ON GROUND", 1);
        rig.Sim.Push("GROUND VELOCITY", 15);
        rig.Sim.Push("NOSEWHEEL MAX STEERING ANGLE", 1.309);
        for (var i = 1; i <= 50; i++)
        {
            rig.Sim.Push("NOSEWHEEL MAX STEERING ANGLE", 1.309 - (i * 0.02));
            rig.Service.Tick(T0.AddMilliseconds(100 * i));
        }

        rig.Options.RecordSteeringSamples = false;
        rig.Service.Tick(T0.AddSeconds(6));

        Assert.Empty(rig.Sim.Writes);
        Assert.Empty(rig.Prosim.Writes);
        Assert.NotEmpty(await rig.PayloadsAsync(SteeringProbeCore.SampleEvent));
    }

    [Fact]
    public void TheShellSource_HasNoWriteCall()
    {
        // A guard for the next edit: this file must stay read-only.
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Core", "Diagnostics", "SteeringProbe.cs"));
        var code = string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        Assert.DoesNotContain("WriteAsync(", code, StringComparison.Ordinal);
        Assert.DoesNotContain("PressMomentaryAsync(", code, StringComparison.Ordinal);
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
