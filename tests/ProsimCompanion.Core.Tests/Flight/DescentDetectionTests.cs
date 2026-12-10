using System.Globalization;
using System.Text.Json;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using Xunit;

namespace ProsimCompanion.Core.Tests.Flight;

/// <summary>
/// Cruise → Descent (EGLL→EFHK on rc.13, 2026-12-10): one sample of -655 fpm in cruise
/// turbulence committed Descent for 34 s, and a steady 400 fpm from FL370 was not a descent
/// until FL341. The engine cases run through <see cref="FlightReplay"/> so the settle is
/// measured on the engine's own clock.
/// </summary>
public sealed class DescentDetectionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);

    /// <summary>Second at which every scripted flight leaves level cruise. Cruise itself is
    /// committed a few seconds after second 0 (first airborne classification).</summary>
    private const int Leave = 60;

    private static FlightSample Sample(double altitudeFt, double verticalSpeedFpm, double fmsFt = 37000) => new()
    {
        Phase = "Cruise",
        OnGround = false,
        Powered = true,
        EnginesRunning = true,
        EnginesRunningRaw = true,
        BeaconOn = true,
        IasKt = 270,
        GroundSpeedKt = 450,
        RadioAltitudeFt = 30000,
        AltitudeAglFt = 30000,
        AltitudeFt = altitudeFt,
        VerticalSpeedFpm = verticalSpeedFpm,
        FmsCruiseAltFt = fmsFt,
        RawPushbackState = 3,
    };

    private static FlightReplayResult Replay(IEnumerable<(int At, FlightSample Sample)> samples)
        => FlightReplay.Run(samples.Select(s => JsonSerializer.Serialize(new
        {
            timestamp = T0.AddSeconds(s.At).ToString("o", CultureInfo.InvariantCulture),
            type = "flight-sample",
            payload = s.Sample,
        })));

    /// <summary>Level at 37,000 ft, one sample a second (the engine runs on sample lines), until
    /// <see cref="Leave"/>; then the given samples.</summary>
    private static IEnumerable<(int At, FlightSample Sample)> CruiseThen(IEnumerable<(int At, FlightSample Sample)> then)
        => Enumerable.Range(0, Leave).Select(t => (t, Sample(37000, 0))).Concat(then);

    /// <summary>A steady sink from 37,000 ft, one sample a second, down to <paramref name="toFt"/>.</summary>
    private static IEnumerable<(int At, FlightSample Sample)> Sink(double fpm, double toFt)
    {
        for (var t = 0; ; t++)
        {
            var altitude = 37000 - (fpm * t / 60);
            if (altitude < toFt)
            {
                yield break;
            }

            yield return (Leave + t, Sample(altitude, -fpm));
        }
    }

    [Fact]
    public void Cruise_OneSampleOfSinkThenLevel_StaysCruise()
    {
        // The recorded samples: 01:21:04Z 37030 ft/-619, 01:21:05Z 37020 ft/-577, then -180.
        var result = Replay(CruiseThen(
        [
            (Leave, Sample(37030, -655)),
            (Leave + 1, Sample(37020, -577)),
            (Leave + 2, Sample(37015, -180)),
            (Leave + 3, Sample(37026, 33)),
        ]).Concat(Enumerable.Range(Leave + 4, 60).Select(t => (t, Sample(37026, 0)))));

        var only = Assert.Single(result.Commits);
        Assert.Equal(FlightPhase.Cruise, only.Current);
    }

    [Fact]
    public void Cruise_SinkHeldForTheSettle_IsDescentAtTheSettle()
    {
        var result = Replay(CruiseThen(Sink(fpm: 700, toFt: 36700)));

        var descent = Assert.Single(result.Commits, c => c.Current == FlightPhase.Descent);
        Assert.Equal("descent", descent.RuleId);
        Assert.Equal(T0.AddSeconds(Leave + FlightStateOptions.Default.CruiseToDescentSettleSeconds), descent.At);
    }

    [Fact]
    public void Cruise_SlowSink_IsDescentOnceTheAltitudeLossIsHeldForTheSettle()
    {
        // 400 fpm never meets the 500 fpm entry rate. 1,000 ft are gone 150 s after leaving.
        var result = Replay(CruiseThen(Sink(fpm: 400, toFt: 35600)));

        var descent = Assert.Single(result.Commits, c => c.Current == FlightPhase.Descent);
        Assert.Equal("descent-altitude-loss", descent.RuleId);
        Assert.Equal(T0.AddSeconds(Leave + 150 + FlightStateOptions.Default.CruiseToDescentSettleSeconds), descent.At);
        Assert.Equal("1,067 ft below cruise, descending 400 fpm", descent.Reason);
    }

    [Fact]
    public void Cruise_SlowSinkThatLevelsOffAboveTheLoss_StaysCruise()
    {
        var result = Replay(CruiseThen(Sink(fpm: 400, toFt: 36500)
            .Concat(Enumerable.Range(Leave + 76, 120).Select(t => (t, Sample(36500, 0))))));

        var only = Assert.Single(result.Commits);
        Assert.Equal(FlightPhase.Cruise, only.Current);
    }

    // ---- The rule table alone ----

    private static FlightDataSnapshot Airborne(double altitudeFt, double verticalSpeedFpm) => new()
    {
        IsValid = true,
        AircraftPowered = true,
        AnyEngineRunning = true,
        AltitudeFt = altitudeFt,
        RadioAltitudeFt = 30000,
        VerticalSpeedFpm = verticalSpeedFpm,
        FmsCruiseAltFt = 37000,
    };

    private static PhaseDecision? Decide(FlightDataSnapshot s, FlightPhase current, FlightStateOptions? o = null)
        => FlightPhaseEvaluator.Decide(s, current, o ?? FlightStateOptions.Default);

    [Fact]
    public void DescentRate_FromCruise_CarriesTheCruiseToDescentSettle()
    {
        var decision = Decide(Airborne(37020, -655), FlightPhase.Cruise);

        Assert.Equal("descent", decision?.RuleId);
        Assert.Equal(TimeSpan.FromSeconds(10), decision?.Debounce);
    }

    [Fact]
    public void DescentRate_FromClimb_KeepsTheDefaultDebounce()
    {
        var decision = Decide(Airborne(20000, -655), FlightPhase.Climb);

        Assert.Equal("descent", decision?.RuleId);
        Assert.Equal(TimeSpan.FromSeconds(FlightStateOptions.Default.DefaultDebounceSeconds), decision?.Debounce);
    }

    [Fact]
    public void AltitudeLoss_IsMeasuredFromTheCruiseEntryAltitude_NotALoweredFmsCruiseAltitude()
    {
        // 02:40:30Z on the flight: 35,641 ft at -392 fpm, the FMS cruise level already FL280.
        var sample = Airborne(35641, -392) with { FmsCruiseAltFt = 28000, CruiseEntryAltitudeFt = 37067 };

        var decision = Decide(sample, FlightPhase.Cruise);

        Assert.Equal(FlightPhase.Descent, decision?.Target);
        Assert.Equal("descent-altitude-loss", decision?.RuleId);
        Assert.Equal("1,426 ft below cruise, descending 392 fpm", decision?.Reason);
        Assert.Equal(TimeSpan.FromSeconds(FlightStateOptions.Default.CruiseToDescentSettleSeconds), decision?.Debounce);
    }

    [Fact]
    public void AltitudeLoss_WithoutACruiseEntryAltitude_UsesTheFmsCruiseAltitude()
    {
        Assert.Equal("descent-altitude-loss", Decide(Airborne(35900, -400), FlightPhase.Cruise)?.RuleId);
        Assert.Null(Decide(Airborne(35900, -400) with { FmsCruiseAltFt = 0 }, FlightPhase.Cruise));
    }

    [Theory]
    [InlineData(36100, -400)] // not 1,000 ft down yet
    [InlineData(35900, -250)] // 1,100 ft down but inside the level band: a level-off, not a descent
    public void AltitudeLoss_NeedsBothTheLossAndTheSink(double altitudeFt, double verticalSpeedFpm)
        => Assert.Null(Decide(Airborne(altitudeFt, verticalSpeedFpm) with { CruiseEntryAltitudeFt = 37000 }, FlightPhase.Cruise));

    [Fact]
    public void AltitudeLoss_AppliesFromCruiseOnly()
        => Assert.NotEqual(FlightPhase.Descent, Decide(Airborne(35900, -400) with { CruiseEntryAltitudeFt = 37000 }, FlightPhase.Climb)?.Target);

    [Fact]
    public void AltitudeLoss_HonoursTheOption()
    {
        var options = new FlightStateOptions { DescentAltitudeLossFt = 2000, CruiseToDescentSettleSeconds = 20 };
        var sample = Airborne(35900, -400) with { CruiseEntryAltitudeFt = 37000 };

        Assert.Null(Decide(sample, FlightPhase.Cruise, options));
        Assert.Equal(TimeSpan.FromSeconds(20), Decide(sample with { AltitudeFt = 34900 }, FlightPhase.Cruise, options)?.Debounce);
    }
}
