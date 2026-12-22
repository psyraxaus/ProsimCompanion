using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using Xunit;
using Xunit.Abstractions;

namespace ProsimCompanion.Core.Tests.Flight;

/// <summary>
/// rc.22, ED (finding E8 of the rc.21 flight, EFHK 2026-12-21 23:41:39Z): a pause of 3 s with
/// a GSX refuelling at 28 kg/s was judged "respawn - fuel changed 84 kg". The flight reset
/// from Preflight, the ground preparation ran again and a new First Officer was drawn.
/// </summary>
public sealed class FlightPauseRefuelRc22Tests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 23, 40, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tick = FlightStateEngine.TickInterval;
    private static readonly GeoPoint Stand = GeoPoint.FromRaw(60.3187, 24.9655)!.Value;
    private static readonly FlightStateOptions Options = FlightStateOptions.Default;

    private const string Recording = "efhk-refuel-pause-2026-12-21-1.0.0-rc21.jsonl";

    private sealed class NullFlightSource : IFlightDataSource
    {
        public FlightDataSnapshot Sample() => new() { IsValid = false };
    }

    private static FlightDataSnapshot AtStand(double fuelKg, GeoPoint? position = null) => new()
    {
        IsValid = true,
        IsReady = true,
        OnGround = true,
        AircraftPowered = true,
        ParkBrakeSet = true,
        GearDown = true,
        Position = position ?? Stand,
        FuelOnBoardKg = fuelKg,
    };

    private static FlightStateEngine Create(out SimSessionStore session, out GroundOpsSignals groundOps)
    {
        session = new SimSessionStore();
        groundOps = new GroundOpsSignals();
        session.Publish(new SimSessionSnapshot(SimSessionPhase.InSession, SimRunning: true, Paused: false, CameraState: null, SimVersion: null));
        return new FlightStateEngine(
            new NullFlightSource(), session, NullLogger<FlightStateEngine>.Instance,
            new FixedOptionsMonitor<FlightStateOptions>(Options), groundOps);
    }

    private static void Pause(SimSessionStore session)
        => session.Publish(new SimSessionSnapshot(SimSessionPhase.NotInSession, SimRunning: true, Paused: true, CameraState: 34, SimVersion: null));

    private static void Resume(SimSessionStore session)
        => session.Publish(new SimSessionSnapshot(SimSessionPhase.InSession, SimRunning: true, Paused: false, CameraState: null, SimVersion: null));

    /// <summary>Live ticks for <paramref name="seconds"/>, the fuel moving at <paramref name="rateKgPerSecond"/>.</summary>
    private static (DateTimeOffset Now, double FuelKg) Live(
        FlightStateEngine engine, DateTimeOffset from, double fuelKg, double rateKgPerSecond, double seconds)
    {
        var now = from;
        var fuel = fuelKg;
        for (var end = from + TimeSpan.FromSeconds(seconds); now <= end; now += Tick)
        {
            engine.ProcessTick(AtStand(fuel), now);
            fuel += rateKgPerSecond * Tick.TotalSeconds;
        }

        return (now - Tick, fuel - (rateKgPerSecond * Tick.TotalSeconds));
    }

    /// <summary>A pause of <paramref name="seconds"/>, then one live tick with <paramref name="after"/>.</summary>
    private static List<FlightPauseChange> PauseAndResume(
        FlightStateEngine engine, SimSessionStore session, DateTimeOffset lastLive, FlightDataSnapshot held, double seconds, FlightDataSnapshot after)
    {
        var pauses = new List<FlightPauseChange>();
        engine.PauseChanged += pauses.Add;
        Pause(session);
        var now = lastLive + Tick;
        for (var end = lastLive + TimeSpan.FromSeconds(seconds); now < end; now += Tick)
        {
            engine.ProcessTick(held, now);
        }

        Resume(session);
        engine.ProcessTick(after, lastLive + TimeSpan.FromSeconds(seconds));
        return pauses;
    }

    // ---- the pure rule ----

    [Fact]
    public void TheFault_FuelOnly_WithNothingKnownOfTheFuel_IsARespawn()
    {
        Assert.False(FlightStateEngine.IsSameFlight(AtStand(5039), AtStand(5123), Options, out var detail));

        Assert.Equal("moved 0 m (within 50 m), fuel changed 84 kg (beyond 50 kg)", detail);
    }

    [Fact]
    public void AFuelChange_DoesNotCount_WhileAGsxRefuellingIsActive_AndTheAircraftIsWhereItWas()
    {
        var fuel = new PauseFuelContext(RefuelService: true, TrendKgPerSecond: null, SinceLastSample: TimeSpan.FromSeconds(3));

        Assert.True(FlightStateEngine.IsSameFlight(AtStand(5039), AtStand(5123), Options, fuel, out var detail));

        Assert.Equal("moved 0 m (within 50 m), fuel changed 84 kg (not counted: a GSX refuelling is active or just ended)", detail);
    }

    [Fact]
    public void AFuelChange_DoesNotCount_WhenItFollowsTheRateOfBeforeThePause()
    {
        var fuel = new PauseFuelContext(RefuelService: false, TrendKgPerSecond: 28, SinceLastSample: TimeSpan.FromSeconds(3.3));

        Assert.True(FlightStateEngine.IsSameFlight(AtStand(5039), AtStand(5123), Options, fuel, out var detail));

        Assert.Contains("not counted: it follows the 28 kg/s of the 30 s before the pause", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(84, 28, 3, true)]      // the flight
    [InlineData(0, 28, 3, true)]       // the refuelling ended in the pause
    [InlineData(134, 28, 3, true)]     // the expected 84 and the 50 kg of the limit
    [InlineData(135, 28, 3, false)]    // more than the rate gives
    [InlineData(-51, 28, 3, false)]    // fuel goes out while the rate says in
    [InlineData(-300, -10, 30, true)]  // a defuelling
    [InlineData(300, -10, 30, false)]
    [InlineData(2000, 0, 200, false)]  // no rate: a jump is a jump
    [InlineData(40, 0, 200, true)]
    public void FuelFollowsTrend_IsBetweenNoChangeAndTheExpectedChange_WiderByTheLimit(
        double changeKg, double rate, double seconds, bool follows)
        => Assert.Equal(follows, FlightStateEngine.FuelFollowsTrend(changeKg, rate, TimeSpan.FromSeconds(seconds), 50));

    [Fact]
    public void WithAnotherPosition_OrNoPosition_TheFuelCountsAsBefore()
    {
        var fuel = new PauseFuelContext(RefuelService: true, TrendKgPerSecond: 28, SinceLastSample: TimeSpan.FromSeconds(3));
        var elsewhere = AtStand(5123, GeoPoint.FromRaw(60.3287, 24.9655));

        Assert.False(FlightStateEngine.IsSameFlight(AtStand(5039), elsewhere, Options, fuel, out var detail));
        Assert.Contains("fuel changed 84 kg (beyond 50 kg)", detail, StringComparison.Ordinal);

        var noPosition = AtStand(5123) with { Position = null };
        Assert.False(FlightStateEngine.IsSameFlight(AtStand(5039), noPosition, Options, fuel, out detail));
        Assert.Equal("no position to compare, fuel changed 84 kg (beyond 50 kg)", detail);
    }

    [Fact]
    public void TheFuelTrend_NeedsFiveSecondsOfHistory()
    {
        var short4 = new[] { (T0, 5000.0), (T0.AddSeconds(4), 5112.0) };
        var long10 = new[] { (T0, 5000.0), (T0.AddSeconds(5), 5140.0), (T0.AddSeconds(10), 5280.0) };

        Assert.Null(FlightStateEngine.FuelTrendKgPerSecond([]));
        Assert.Null(FlightStateEngine.FuelTrendKgPerSecond(short4));
        Assert.Equal(28.0, FlightStateEngine.FuelTrendKgPerSecond(long10));
    }

    // ---- the engine ----

    [Fact]
    public void APause_InARefuellingThatGsxReported_IsResumed_AndThePhaseIsKept()
    {
        using var engine = Create(out var session, out var groundOps);
        var (now, fuel) = Live(engine, T0, 5000, 0, 3);
        Assert.Equal(FlightPhase.Preflight, engine.CurrentPhase);

        // The service goes Active and the pause comes before the fuel moved: no trend yet.
        groundOps.RaiseRefuelServiceActive();
        var pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, AtStand(fuel + 84));

        Assert.Equal([FlightPauseEvent.Paused, FlightPauseEvent.Resumed], pauses.Select(p => p.Kind));
        Assert.Contains("not counted: a GSX refuelling is active or just ended", pauses[^1].Detail, StringComparison.Ordinal);
        Assert.Equal(FlightPhase.Preflight, engine.CurrentPhase);
        Assert.False(engine.IsPaused);
    }

    [Fact]
    public void APause_WithFuelThatComesInAtTheRateOfBefore_IsResumed_WithNoGsxReport()
    {
        using var engine = Create(out var session, out _);
        var (now, fuel) = Live(engine, T0, 5000, 28, 40);

        var pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, AtStand(fuel + 84));

        Assert.Equal(FlightPauseEvent.Resumed, pauses[^1].Kind);
        Assert.Contains("not counted: it follows the 28 kg/s", pauses[^1].Detail, StringComparison.Ordinal);
        Assert.Equal(FlightPhase.Preflight, engine.CurrentPhase);
    }

    [Fact]
    public void ARefuellingThatEndedAShortTimeBeforeThePause_StillCounts_ALongTimeBeforeDoesNot()
    {
        using var engine = Create(out var session, out var groundOps);
        var (now, fuel) = Live(engine, T0, 5000, 0, 3);
        groundOps.RaiseRefuelServiceActive();
        groundOps.RaiseRefuelCompleted();
        (now, fuel) = Live(engine, now + Tick, fuel, 0, 40);

        var pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, AtStand(fuel + 84));
        Assert.Equal(FlightPauseEvent.Resumed, pauses[^1].Kind);

        // 100 s later the same jump has no refuelling and no rate to explain it.
        (now, fuel) = Live(engine, now + TimeSpan.FromSeconds(4), fuel + 84, 0, 100);
        pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, AtStand(fuel + 84));

        Assert.Equal(FlightPauseEvent.Ended, pauses[^1].Kind);
        Assert.StartsWith("respawn", pauses[^1].Detail, StringComparison.Ordinal);
        Assert.Equal(FlightPhase.Unknown, engine.CurrentPhase);
    }

    [Fact]
    public void AFuelJump_WithNoRefuellingAndNoRate_IsStillARespawn()
    {
        using var engine = Create(out var session, out _);
        var (now, fuel) = Live(engine, T0, 5000, 0, 40);

        var pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, AtStand(fuel + 84));

        Assert.Equal(FlightPauseEvent.Ended, pauses[^1].Kind);
        Assert.Contains("fuel changed 84 kg (beyond 50 kg)", pauses[^1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ACycleReset_EndsARefuellingThatNeverReportedItsEnd()
    {
        using var engine = Create(out var session, out var groundOps);
        var (now, fuel) = Live(engine, T0, 5000, 0, 3);
        groundOps.RaiseRefuelServiceActive();
        groundOps.RaiseFlightCycleReset(FlightCycleResetKind.NewPlan);
        (now, fuel) = Live(engine, now + Tick, fuel, 0, 3);

        var pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, AtStand(fuel + 84));

        Assert.Equal(FlightPauseEvent.Ended, pauses[^1].Kind);
    }

    [Fact]
    public void InARefuelling_ARespawnAtAnotherStand_IsStillARespawn()
    {
        using var engine = Create(out var session, out var groundOps);
        var (now, fuel) = Live(engine, T0, 5000, 28, 40);
        groundOps.RaiseRefuelServiceActive();

        var elsewhere = AtStand(fuel + 84, GeoPoint.FromRaw(60.3287, 24.9655));
        var pauses = PauseAndResume(engine, session, now, AtStand(fuel), 3, elsewhere);

        Assert.Equal(FlightPauseEvent.Ended, pauses[^1].Kind);
        Assert.Contains("beyond 50 m", pauses[^1].Detail, StringComparison.Ordinal);
    }

    // ---- the flight ----

    /// <summary>The slice 23:39:00Z to 23:44:59Z of the session of the flight (flight samples,
    /// phase changes, GSX service events and the pause). The live rc.21 engine went Preflight
    /// -> Unknown -> Preflight at the pause; the replay must hold Preflight.</summary>
    [Fact]
    public void TheRecordingOfTheFlight_HoldsPreflightAcrossThePauseInTheRefuelling()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Flight", "Recordings", Recording);
        var result = FlightReplay.RunFile(path);
        output.WriteLine(result.Describe());

        Assert.Equal(1, result.PauseRoundTrips);
        Assert.DoesNotContain(result.Commits, c => c.RuleId == FlightStateEngine.SessionEndedRuleId);
        Assert.Equal(["Unknown -> Preflight", "Preflight -> Departure"], result.Commits.Select(c => c.Edge));

        // What the live engine did, for the record.
        Assert.Contains(result.RecordedCommits, c => c.Edge == "Preflight -> Unknown");
    }

    /// <summary>The same slice with the GSX service events taken out: the fuel rate of the
    /// samples alone (28 kg/s) holds the phase.</summary>
    [Fact]
    public void TheRecordingOfTheFlight_WithNoGsxEvents_HoldsPreflightByTheFuelRate()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Flight", "Recordings", Recording);
        var lines = File.ReadLines(path).Where(line => !line.Contains("\"service\":\"Refueling\"", StringComparison.Ordinal));

        var result = FlightReplay.Run(lines);

        Assert.Equal(1, result.PauseRoundTrips);
        Assert.DoesNotContain(result.Commits, c => c.RuleId == FlightStateEngine.SessionEndedRuleId);
    }
}
