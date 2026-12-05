using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Weather;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Issue #149: the fact sheet is built from the stores, omits what it does not
/// know, and every number it prints is in the allowed set.</summary>
public sealed class FoFactSheetTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 3, 13, 20, 0, TimeSpan.Zero);

    private sealed class Live(double? fob, double? zfw, double? gw) : ILiveAircraftFacts
    {
        public double? FuelOnBoardKg => fob;
        public double? ZeroFuelWeightKg => zfw;
        public double? GrossWeightKg => gw;
    }

    private static FoFactInputs Full() => new(
        new FlightStateView(FlightPhase.Cruise, new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 37012, GroundSpeedKt = 447.6, IndicatedAirspeedKt = 271,
            VerticalSpeedFpm = -30, OatC = -52.4, FmsCruiseAltFt = 37000,
        }, true, true),
        new FlightProgressSnapshot
        {
            DistanceToGoNm = 312.4, DistanceFlownNm = 468, EtaUtc = Now.AddMinutes(45), EtaBasis = ProgressBasis.Position,
            MinutesToTod = 25.4,
        },
        new FlightTimesSnapshot(Now.AddMinutes(-80), Now.AddMinutes(-70), null, null),
        new OfpData
        {
            Callsign = "BAW552", FlightNumber = "552", OriginIcao = "EGLL", OriginName = "London Heathrow",
            DestinationIcao = "LIRF", DestinationName = "Rome Fiumicino", AlternateIcao = "LIRN",
            PlannedRunwayOut = "27R", PlannedRunwayIn = "16L", CruiseFlightLevel = 370, CostIndex = "25",
            FuelPlanRampKg = 8120, FuelPlanLandingKg = 3050, FuelMinTakeoffKg = 7000, PaxCount = 150,
            ScheduledOutUtc = Now.AddMinutes(-90), EstimatedEnroute = TimeSpan.FromMinutes(130),
        },
        new LoadsheetSnapshot(LoadsheetSnapshot.EmptySlot, new LoadsheetSlotView(LoadsheetSlotStatus.Sent, 1, null, 58800, 66900, 28, 27, 8100, 148, null)),
        new Live(6200, 58800, 65000),
        new HeroWeatherSnapshot(
            WeatherCard.Empty(WeatherCardRole.Local),
            WeatherCard.From(WeatherCardRole.Destination, "LIRF", "Rome Fiumicino",
                WxProbe.Found(new WxFacts("METAR LIRF …", 270, 12, 9999, 1013.2, 24, "B", "16L", 2500))),
            Now, false),
        new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 410),
        [new TechLogDefect { Title = "APU bleed inoperative", Category = MelCategory.C, DueDate = "2026-10-13" }],
        Now);

    [Fact]
    public void Build_ListsEveryKnownFact_AsLabelledLines()
    {
        var sheet = FoFactSheetBuilder.Build(Full());
        var text = sheet.Text;

        Assert.Contains("- Flight phase: cruise", text, StringComparison.Ordinal);
        Assert.Contains("- Altitude: 37000 feet", text, StringComparison.Ordinal);
        Assert.Contains("- Fuel on board: 6200 kilograms (6.2 tonnes)", text, StringComparison.Ordinal);
        Assert.Contains("- Planned landing fuel: 3050 kilograms (3.1 tonnes)", text, StringComparison.Ordinal);
        Assert.Contains("- Final loadsheet zero fuel weight: 58800 kilograms (58.8 tonnes)", text, StringComparison.Ordinal);
        Assert.Contains("- Passengers on the loadsheet: 148", text, StringComparison.Ordinal);
        Assert.Contains("- Destination: Rome Fiumicino (LIRF)", text, StringComparison.Ordinal);
        Assert.Contains("- Alternate: LIRN", text, StringComparison.Ordinal);
        Assert.Contains("- Planned cruise level: flight level 370", text, StringComparison.Ordinal);
        Assert.Contains("- Distance to destination: 312 nautical miles (great-circle direct)", text, StringComparison.Ordinal);
        Assert.Contains("- Estimated arrival: 14:05 zulu", text, StringComparison.Ordinal);
        Assert.Contains("- Time to destination: 45 minutes", text, StringComparison.Ordinal);
        Assert.Contains("- Time to top of descent: about 25 minutes (3 to 1 estimate)", text, StringComparison.Ordinal);
        Assert.Contains("- Takeoff time: 12:10 zulu", text, StringComparison.Ordinal);
        Assert.Contains("- Time airborne so far: 1 hours 10 minutes", text, StringComparison.Ordinal);
        Assert.Contains("- Time now: 13:20 zulu", text, StringComparison.Ordinal);
        Assert.Contains("- Destination weather (LIRF): wind 270 degrees at 12 knots, visibility 10 kilometres or more, ceiling 2500 feet, temperature 24 degrees, QNH 1013, ATIS information B, runway in use 16L", text, StringComparison.Ordinal);
        Assert.Contains("- Briefed minimums: decision altitude 410 feet", text, StringComparison.Ordinal);
        Assert.Contains("- Open tech log items: 1", text, StringComparison.Ordinal);
        Assert.Contains("- Tech log item: APU bleed inoperative (MEL category C, due 2026-10-13)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Local weather", text, StringComparison.Ordinal);      // card had no observation
        Assert.DoesNotContain("Landing time", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_EveryPrintedNumber_IsAllowed_AndSoAreTheSpokenForms()
    {
        var sheet = FoFactSheetBuilder.Build(Full());
        var allowed = sheet.AllowedNumbers;

        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(sheet.Text, @"\d+(?:\.\d+)?"))
        {
            // Dates and clock times print as text with digits the verifier would also see.
            var value = double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture);
            if (m.Value is "2026" or "10" or "13" or "05" or "20")
            {
                continue;
            }

            Assert.True(allowed.Any(a => Math.Abs(a - value) < 0.06), $"printed number {m.Value} is not in the allowed set");
        }

        Assert.Contains(6.2, allowed);        // "six point two tonnes"
        Assert.Contains(1405, allowed);       // "fourteen zero five"
        Assert.Contains(14, allowed);
        Assert.Contains(5, allowed);
        Assert.Contains(70, allowed);         // "seventy minutes airborne"
        Assert.Contains(1.2, allowed);        // "one point two hours"
        Assert.Contains(370, allowed);
        Assert.Contains(37000, allowed);
    }

    private static FoFactInputs WithRunways(string plannedOut, string? activeRunway)
        => Full() with
        {
            Ofp = new OfpData { PlannedRunwayOut = plannedOut },
            Weather = new HeroWeatherSnapshot(
                WeatherCard.Empty(WeatherCardRole.Local),
                WeatherCard.From(WeatherCardRole.Destination, "LIRF", "Rome Fiumicino",
                    WxProbe.Found(new WxFacts("METAR LIRF …", 270, 12, 9999, 1013.2, 24, "B", activeRunway, 2500))),
                Now, false),
        };

    private static string Value(FoFactSheet sheet, string label)
        => Assert.Single(sheet.Facts, f => f.Label.StartsWith(label, StringComparison.Ordinal)).Value;

    /// <summary>The raw designator stays and the words to say sit beside it, so the model does
    /// not read the side letter as a NATO word ("one six Romeo", lab test 2026-12-05).</summary>
    [Theory]
    [InlineData("16R", "16R (say: one six right)")]
    [InlineData("27L", "27L (say: two seven left)")]
    [InlineData("09", "09 (say: zero niner)")]     // the app's digit table says "niner"
    [InlineData("RW34C", "RW34C (say: three four center)")]
    public void Build_PlannedRunway_ShowsTheSpokenForm(string runway, string expected)
    {
        var sheet = FoFactSheetBuilder.Build(WithRunways(runway, null));

        Assert.Equal(expected, Value(sheet, "Planned departure runway"));
    }

    [Fact]
    public void Build_AtisRunwayInUse_ShowsTheSpokenForm()
    {
        var sheet = FoFactSheetBuilder.Build(WithRunways("27R", "16R"));

        Assert.EndsWith("ATIS information B, runway in use 16R (say: one six right)", Value(sheet, "Destination weather"), StringComparison.Ordinal);
    }

    [Fact]
    public void Build_RunwayNumber_IsStillAllowed()
    {
        var sheet = FoFactSheetBuilder.Build(WithRunways("16R", "34C"));

        Assert.Contains(16, sheet.AllowedNumbers);
        Assert.Contains(34, sheet.AllowedNumbers);
    }

    /// <summary>No digits, a letter that is not a side, or more than one runway: the value is
    /// what it was before — the spoken form would be wrong or would name the first runway only.</summary>
    [Theory]
    [InlineData("XX")]
    [InlineData("16X")]
    [InlineData("123")]
    [InlineData("27L, 27R")]
    [InlineData("16L/16R")]
    public void Build_RunwayThatIsNotOnePlainDesignator_IsUnchanged(string runway)
    {
        var sheet = FoFactSheetBuilder.Build(WithRunways(runway, runway));

        Assert.Equal(runway, Value(sheet, "Planned departure runway"));
        Assert.EndsWith("runway in use " + runway, Value(sheet, "Destination weather"), StringComparison.Ordinal);
        Assert.DoesNotContain("say:", sheet.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_EmptyRunway_AddsNoFact()
    {
        var sheet = FoFactSheetBuilder.Build(WithRunways("", ""));

        Assert.DoesNotContain(sheet.Facts, f => f.Label.StartsWith("Planned departure runway", StringComparison.Ordinal));
        Assert.DoesNotContain("runway in use", sheet.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_WithNothing_IsAlmostEmpty_AndNeverGuesses()
    {
        var sheet = FoFactSheetBuilder.Build(new FoFactInputs(null, null, null, null, null, null, null, null, null, Now));

        var only = Assert.Single(sheet.Facts);
        Assert.Equal("Time now", only.Label);
        Assert.False(sheet.IsEmpty);
        Assert.Equal("- Time now: 13:20 zulu", sheet.Text);
    }

    [Fact]
    public void Build_OnTheGround_OmitsTheAirborneFigures_AndUsesPlannedPaxWithoutAFinal()
    {
        var inputs = Full() with
        {
            Flight = new FlightStateView(FlightPhase.Preflight, new FlightDataSnapshot { IsValid = true, OnGround = true, OatC = 15 }, false, true),
            Loadsheet = LoadsheetSnapshot.Empty,
            Times = FlightTimesSnapshot.Empty,
            OpenDefects = [],
        };

        var text = FoFactSheetBuilder.Build(inputs).Text;

        Assert.Contains("- Flight phase: preflight at the gate", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Altitude", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Ground speed", text, StringComparison.Ordinal);
        Assert.Contains("- Planned passengers: 150", text, StringComparison.Ordinal);
        Assert.DoesNotContain("loadsheet", text, StringComparison.Ordinal);
        Assert.Contains("- Open tech log items: none", text, StringComparison.Ordinal);
    }
}
