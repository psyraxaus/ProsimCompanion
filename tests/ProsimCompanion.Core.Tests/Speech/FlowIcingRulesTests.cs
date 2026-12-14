using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.Monitoring;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit AX (rc.19, 2026-12-15): the icing advisory with the defaults. From the flight of
/// 2026-12-14: an advisory at FL369 (SAT about -66 °C) and at FL300, resolved and raised
/// again five times in 30 s; and nothing said on the ground at OAT -11 °C in snow.
/// </summary>
public sealed class FlowIcingRulesTests : IDisposable
{
    private readonly SopOptions _sop = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakeFlightSource _source = new();
    private readonly FakePhaseSource _phase = new();
    private readonly HeroWeatherStore _weather = new();
    private readonly FlowMonitor _monitor;
    private long _now = 1_000_000;

    public FlowIcingRulesTests()
    {
        _sop.FlowMonitor.RateLimitSeconds = 0; // the rate limit must not be what keeps it quiet
        _monitor = new FlowMonitor(
            SpeechTestSupport.SopMonitor(_sop),
            SpeechTestSupport.SpeechMonitor(new SpeechOptions()),
            _arbiter,
            _source,
            _phase,
            SpeechTestSupport.TempEventLog(),
            NullLogger<FlowMonitor>.Instance,
            weather: _weather);
    }

    public void Dispose() => _monitor.Dispose();

    private int Advisories => _arbiter.Requests.Count(r => r.Tag == "icingConditions");

    /// <summary>One sample per second for <paramref name="seconds"/>.</summary>
    private void Run(FlightDataSnapshot s, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            _now += 1000;
            _source.Snapshot = s;
            _monitor.ProcessSample(s, _now);
        }
    }

    private static FlightDataSnapshot Air(double tatC, double satC, bool inCloud = true, double altitudeFt = 30_000)
        => new() { IsValid = true, OnGround = false, TatC = tatC, OatC = satC, InCloud = inCloud, AltitudeFt = altitudeFt };

    private static FlightDataSnapshot Ground(double oatC)
        => new() { IsValid = true, OnGround = true, TatC = oatC, OatC = oatC, InCloud = false };

    private void DepartureMetar(PrecipKind precip)
        => _weather.Update(s => s with
        {
            Local = WeatherCard.Empty(WeatherCardRole.Local) with
            {
                Icao = "EFRO",
                Status = WxProbeStatus.Found,
                Facts = WxFacts.None with { RawMetar = "EFRO 142050Z 02008KT 2000 -SN BKN012 M11/M13 Q1003", Precip = precip },
            },
        });

    [Fact]
    public void Defaults_AreMinus40_10s_30s()
    {
        var w = new SopWeatherOptions();
        Assert.Equal(-40, w.IcingSatMinC);
        Assert.Equal(10, w.IcingRaiseSeconds);
        Assert.Equal(30, w.IcingResolveSeconds);
        Assert.False(w.IcingBeforeTakeoff);
    }

    [Fact]
    public void Fl370_SatMinus66_InCloud_NoAdvisory()
    {
        _phase.SetPhase(FlightPhase.Cruise);

        Run(Air(tatC: -42, satC: -66, altitudeFt: 37_000), 120);

        Assert.Equal(0, Advisories);
    }

    [Fact]
    public void Tat0_InCloud_Advisory_AfterTheRaiseTime()
    {
        _phase.SetPhase(FlightPhase.Climb);
        var icing = Air(tatC: 0, satC: -8, altitudeFt: 9_000);

        Run(icing, 10);
        Assert.Equal(0, Advisories); // not yet: 10 s after the first reading

        Run(icing, 2);
        Assert.Equal(1, Advisories);
    }

    [Fact]
    public void SatJustAboveTheFloor_StillAdvises_AndJustBelowDoesNot()
    {
        _phase.SetPhase(FlightPhase.Cruise);
        Run(Air(tatC: -18, satC: -41), 60);
        Assert.Equal(0, Advisories);

        Run(Air(tatC: -18, satC: -39), 15);
        Assert.Equal(1, Advisories);
    }

    [Fact]
    public void Flicker_AtACloudEdge_GivesOneRaise()
    {
        // 2026-12-14 02:15:34Z at FL300: resolve / re-raise at 41, 46, 50, 51, 52 s.
        _phase.SetPhase(FlightPhase.Descent);
        var inCloud = Air(tatC: -5, satC: -30);
        var clear = inCloud with { InCloud = false };

        Run(inCloud, 12);
        Assert.Equal(1, Advisories);

        for (var i = 0; i < 10; i++)
        {
            Run(clear, 3);
            Run(inCloud, 4);
        }

        Assert.Equal(1, Advisories);

        // Out of the cloud for more than the resolve time, then in again: a new advisory.
        Run(clear, 35);
        Run(inCloud, 12);
        Assert.Equal(2, Advisories);
    }

    [Fact]
    public void ShortCloud_BelowTheRaiseTime_GivesNothing()
    {
        _phase.SetPhase(FlightPhase.Descent);
        var inCloud = Air(tatC: -5, satC: -30);

        for (var i = 0; i < 10; i++)
        {
            Run(inCloud, 5);
            Run(inCloud with { InCloud = false }, 5);
        }

        Assert.Equal(0, Advisories);
    }

    [Fact]
    public void AntiIceOn_EndsTheAdvisoryAtOnce_NotAfterTheResolveTime()
    {
        _sop.Weather.IcingBeforeTakeoff = true;
        _phase.SetPhase(FlightPhase.TaxiOut);
        DepartureMetar(PrecipKind.Snow);
        var snow = Ground(-11);
        Run(snow, 12);
        Assert.Equal(1, Advisories);

        Run(snow with { EngineAntiIce1On = true, EngineAntiIce2On = true }, 1);

        // The advisory is closed: the reminder at the line-up has nothing to say.
        Assert.False(_monitor.RaiseIcingBeforeTakeoff("atc"));
    }

    [Theory]
    [InlineData(PrecipKind.Snow, true)]
    [InlineData(PrecipKind.Freezing, true)]
    [InlineData(PrecipKind.Other, true)]   // ice pellets / hail
    [InlineData(PrecipKind.Rain, false)]
    [InlineData(PrecipKind.None, false)]
    public void Ground_FrozenPrecipitationInTheDepartureMetar_CountsAsMoisture(PrecipKind precip, bool advised)
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        DepartureMetar(precip);

        Run(Ground(-11), 15);

        Assert.Equal(advised ? 1 : 0, Advisories);
    }

    [Fact]
    public void Ground_SnowMetar_TheReminderBeforeTakeoffWorksToo()
    {
        _sop.Weather.IcingBeforeTakeoff = true;
        _phase.SetPhase(FlightPhase.TaxiOut);
        DepartureMetar(PrecipKind.Snow);
        Run(Ground(-11), 15);

        Assert.True(_monitor.RaiseIcingBeforeTakeoff("atc"));
    }

    [Fact]
    public void Ground_SnowMetar_WarmDay_NoAdvisory_AndTheMetarDoesNotCountInFlight()
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        DepartureMetar(PrecipKind.Snow);
        Run(Ground(12), 15);
        Assert.Equal(0, Advisories);

        // Airborne, clear of cloud: the departure METAR is not the air around the aircraft.
        _phase.SetPhase(FlightPhase.Climb);
        Run(Air(tatC: -5, satC: -12, inCloud: false), 30);
        Assert.Equal(0, Advisories);
    }

    [Fact]
    public void Ground_TheDestinationCard_IsNotTheDepartureMetar()
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        _weather.Update(s => s with
        {
            Local = WeatherCard.Empty(WeatherCardRole.Destination) with
            {
                Status = WxProbeStatus.Found,
                Facts = WxFacts.None with { RawMetar = "x", Precip = PrecipKind.Snow },
            },
        });

        Run(Ground(-11), 15);

        Assert.Equal(0, Advisories);
    }

    [Theory]
    [InlineData(-42, -66, true, true, false)]   // cold upper air
    [InlineData(0, -8, true, true, true)]
    [InlineData(11, 5, true, true, false)]      // too warm
    [InlineData(0, -8, false, true, false)]     // no moisture in flight
    [InlineData(-42, -66, true, false, true)]   // the SAT floor is not used on the ground
    public void IcingEnvironment_Pure(double tatC, double satC, bool inCloud, bool airborne, bool expected)
        => Assert.Equal(expected, FlowMonitor.IcingEnvironment(new SopWeatherOptions(), Air(tatC, satC, inCloud), airborne, groundPrecipitation: false));
}
