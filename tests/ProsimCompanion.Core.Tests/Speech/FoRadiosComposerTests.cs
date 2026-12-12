using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The FO works the radios (owner request 2026-10-25). Every expected line here is the
/// SayIntentions copilot's own, from the owner's 2026-10-25 EKCH→EFHK transcript — plus the
/// callsign closing each transmission (owner request 2026-10-29) and the 2026-10-29 EGLL
/// corrections (winds calm, thousands separators, broadcasts).</summary>
public sealed class FoRadiosComposerTests
{
    private const string Callsign = "Finnair-niner-six-two";

    [Theory]
    [InlineData("Finnair-niner-six-two, Taxi to holding point runway 22R via Yankee, Alpha, hold-short-of runway 12.", "Kastrup Ground",
        "Taxi to holding point runway 22R via Yankee, Alpha, hold short of runway 12, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, cross-runway one-two, then continue taxi via A1", "Kastrup Ground",
        "Cross runway one-two, then continue taxi via Alpha-one, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Kastrup Tower, Runway 22R, winds 160 at 28 gusting 40, cleared for takeoff.", "Kastrup Tower",
        "Runway 22R, cleared for takeoff, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Kastrup Departure, Identified. climb FL070", "Kastrup Departure",
        "Climb FL70, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, climb Flight-level-140", "Kastrup Departure",
        "Climb FL140, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Copenhagen Control, Identified. Hej, climb FL290", "Copenhagen Control",
        "Climb FL290, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Push and start approved. Face North-East.", "Kastrup Ground",
        "Push and start approved. Face North-East, Finnair-niner-six-two.")]
    // EGLL 2026-10-29 (Speedbird 850): "Winds calm" is winds too, and 6,000 keeps its comma.
    [InlineData("Finnair-niner-six-two, Runway 27R, Winds calm, cleared for takeoff.", "Heathrow Tower",
        "Runway 27R, cleared for takeoff, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Heathrow Radar, climb altitude 6,000", "Heathrow Radar",
        "Climb altitude 6,000, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, London Control, Good morning, climb FL330", "London Control",
        "Climb FL330, Finnair-niner-six-two.")]
    // LKPR/EGLL 2026-10-31 (Speedbird 861): bare taxiway letters are spelled like the glued ones.
    [InlineData("Finnair-niner-six-two, Taxi to holding point runway 24 via Z, T, A.", "Ruzyne Ground",
        "Taxi to holding point runway 24 via Zulu, Tango, Alpha, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Taxi to Terminal 5A Gate 506 via A. Good day.", "Heathrow Ground",
        "Taxi to Terminal 5A Gate 506 via Alpha, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, taxi via B2 and C, hold short of A3", "Heathrow Ground",
        "Taxi via Bravo-two and Charlie, hold short of Alpha-three, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Expect the ILS runway 09L approach into Heathrow via LAM transition.", "London Control",
        "Expect the ILS runway 09L approach into Heathrow via LAM transition, Finnair-niner-six-two.")]
    public void Readback_MatchesTheCopilotsOwnLine_AndEndsWithTheCallsign(string atc, string station, string expected)
    {
        var readback = ReadbackComposer.Compose(atc, Callsign, station);

        Assert.NotNull(readback);
        Assert.Equal(ReadbackKind.Readback, readback.Kind);
        Assert.Equal(expected, readback.Transmit);
    }

    [Fact]
    public void Readback_WithoutACallsign_IsTheBareInstruction()
        => Assert.Equal("Climb FL140.", ReadbackComposer.Compose("climb Flight-level-140", null, null)!.Transmit);

    [Theory]
    [InlineData("Finnair-niner-six-two, Contact Tower on 119.355 . Have a Good evening", "Tower", 119_355, "Contacting Tower on 119.355, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Contact Kastrup Departure on 120.255", "Kastrup Departure", 120_255, "Contacting Kastrup Departure on 120.255, Finnair-niner-six-two.")]
    [InlineData("Finnair-niner-six-two, Contact Copenhagen Control on 119.555.", "Copenhagen Control", 119_555, "Contacting Copenhagen Control on 119.555, Finnair-niner-six-two.")]
    public void Handoff_IsContacting_WithStationAndKhz(string atc, string station, int khz, string expected)
    {
        var readback = ReadbackComposer.Compose(atc, Callsign, "Kastrup Ground");

        Assert.NotNull(readback);
        Assert.Equal(ReadbackKind.Handoff, readback.Kind);
        Assert.Equal(expected, readback.Transmit);
        Assert.Equal(station, readback.HandoffStation);
        Assert.Equal(khz, readback.HandoffKhz);
    }

    [Theory]
    [InlineData("Finnair-niner-six-two, Identified. Good evening")]
    [InlineData("Finnair-niner-six-two, Sweden Control, Identified. God kvall")]
    [InlineData("Finnair-niner-six-two, Kastrup Departure, Identified.")]
    [InlineData("Finnair-niner-six-two, Heathrow Tower, Roger")]
    // Broadcasts (EGLL 2026-10-29: both were read back as "QNH 1028").
    [InlineData("All aircraft be advised, information Sierra is now current. QNH 1028.")]
    [InlineData("Attention all aircraft, Uniform now current QNH 1028.")]
    [InlineData("All stations, Heathrow Tower, runway change to 27L in ten minutes.")]
    [InlineData("")]
    public void CheckInRepliesAndBroadcasts_NeedNoReadback(string atc)
        => Assert.Null(ReadbackComposer.Compose(atc, Callsign, "Sweden Control"));

    [Theory]
    [InlineData("311", "three-one-one")]
    [InlineData("Stand 546R", "Stand 546R")] // the label is the template's job (AtcRequestTemplate strips it first)
    [InlineData("546R", "five-four-six-Romeo")]
    [InlineData("B16", "Bravo-one-six")]
    [InlineData("35", "three-five")]
    // A long name keeps its words and spells the trailing designator (EGLL 2026-10-31).
    [InlineData("PIER 2 GATE STAND 208", "PIER 2 GATE STAND two-zero-eight")]
    [InlineData("Terminal 5A Gate 506", "Terminal 5A Gate five-zero-six")]
    [InlineData("North apron", "North apron")]
    [InlineData("", "")]
    public void Stand_IsSpelledDigitByDigit_WhenCompact(string stand, string expected)
        => Assert.Equal(expected, RadioSpeech.Stand(stand));

    [Fact]
    public void Spoken_SpellsLevelsFrequenciesAndRunways()
    {
        Assert.Equal("Climb flight level one four zero.", RadioSpeech.Spoken("Climb FL140."));
        Assert.Equal("Contacting Tower on one one niner decimal three five five.", RadioSpeech.Spoken("Contacting Tower on 119.355."));
        Assert.Equal("Runway two two right, cleared for takeoff.", RadioSpeech.Spoken("Runway 22R, cleared for takeoff."));
        Assert.Equal("Squawk seven three five six.", RadioSpeech.Spoken("Squawk 7356."));
        Assert.Equal("Good evening, Finnair niner six two, maintaining flight level three seven zero.",
            RadioSpeech.Spoken("Good evening, Finnair-niner-six-two, maintaining FL370."));
    }

    [Theory]
    [InlineData("Finnair-niner-six-two, Kastrup Departure, Identified. climb FL070", "FL70")]
    [InlineData("Finnair-niner-six-two, climb Flight-level-140", "FL140")]
    [InlineData("Finnair-niner-six-two, descend to 5,000 feet, QNH 1013", "5,000 feet")]
    [InlineData("Cleared to Helsinki Vantaa via the KEMA5C departure. Initial climb to FL070. Departure on 120.255. Squawk 7356.", "FL70")]
    [InlineData("Finnair-niner-six-two, Contact Tower on 119.355", null)]
    // EGLL 2026-10-31: altitude clearances and "continue descent" cleared nothing, so the
    // tower check-in at 1,200 ft was still "for FL70".
    [InlineData("Finnair-niner-six-two, descend altitude 6,000 feet. QNH 1031.", "6,000 feet")]
    [InlineData("Finnair-niner-six-two, descend altitude 3,500 feet", "3,500 feet")]
    [InlineData("Finnair-niner-six-two, Good afternoon. Continue descent to FL070", "FL70")]
    public void ClearedLevel_IsReadFromTheInstruction(string atc, string? expected)
        => Assert.Equal(expected, ClearedLevelParser.Parse(atc));

    [Theory]
    [InlineData("FL210", 21_000.0)]
    [InlineData("FL70", 7_000.0)]
    [InlineData("3,500 feet", 3_500.0)]
    [InlineData("6,000 feet", 6_000.0)]
    [InlineData("", null)]
    [InlineData("KEMA5C", null)]
    public void ClearedLevel_Feet(string level, double? expected)
        => Assert.Equal(expected, ClearedLevelParser.Feet(level));

    [Fact]
    public void CheckIn_OmitsAClearedLevelAlreadyPassed()
    {
        // On final at 1,200 ft the last flight-level clearance is behind us: no "for FL70".
        Assert.Equal("Good evening, Finnair-niner-six-two, descending through 1,200 on LAKU8M, inbound runway 15.",
            CheckInComposer.Compose(Context(FlightPhase.Approach, false, 1_230, "FL70"))!.Transmit);
        // Climbing through FL180 cleared FL100 is a level-off already passed — not "for FL100".
        Assert.Equal("Good evening, Finnair-niner-six-two, climbing through FL180 on KEMA5C.",
            CheckInComposer.Compose(Context(FlightPhase.Climb, false, 18_040, "FL100"))!.Transmit);
        // A cleared altitude still below us in the descent is read as before.
        Assert.Equal("Good evening, Finnair-niner-six-two, descending through 4,000 for 3,500 feet on LAKU8M, inbound runway 15.",
            CheckInComposer.Compose(Context(FlightPhase.Approach, false, 4_030, "3,500 feet"))!.Transmit);
    }

    private static CheckInContext Context(FlightPhase phase, bool onGround, double altitude, string? cleared)
        => new("Good evening", Callsign, phase, onGround, altitude, cleared, "KEMA5C", "LAKU8M", "22R", "15", "B16");

    [Fact]
    public void CheckIn_Climb_MatchesTheCopilot()
    {
        Assert.Equal("Good evening, Finnair-niner-six-two, climbing through 2,500 on KEMA5C.",
            CheckInComposer.Compose(Context(FlightPhase.InitialClimb, false, 2_480, null))!.Transmit);
        Assert.Equal("Good evening, Finnair-niner-six-two, climbing through FL180 for FL210 on KEMA5C.",
            CheckInComposer.Compose(Context(FlightPhase.Climb, false, 18_040, "FL210"))!.Transmit);
        Assert.Equal("Good evening, Finnair-niner-six-two, climbing through FL250 for FL370 on KEMA5C.",
            CheckInComposer.Compose(Context(FlightPhase.Climb, false, 25_200, "FL370"))!.Transmit);
    }

    [Fact]
    public void CheckIn_LevelByVerticalSpeed_MaintainsEvenInClimbPhase()
    {
        // EHAM 2026-11-01: level at FL240 with "when ready descend FL160" in hand, phase still Climb.
        var level = Context(FlightPhase.Climb, false, 24_010, "FL160") with { VerticalSpeedFpm = -40 };
        Assert.Equal("Good evening, Finnair-niner-six-two, maintaining FL240.", CheckInComposer.Compose(level)!.Transmit);

        // Already going down on that clearance before the phase engine says Descent.
        var descending = Context(FlightPhase.Cruise, false, 23_400, "FL160") with { VerticalSpeedFpm = -1_800 };
        Assert.Equal("Good evening, Finnair-niner-six-two, descending through FL230 for FL160 on LAKU8M.",
            CheckInComposer.Compose(descending)!.Transmit);

        // A climb in progress keeps the climb wording; an unknown vertical speed keeps the phase's.
        var climbing = Context(FlightPhase.Climb, false, 18_040, "FL210") with { VerticalSpeedFpm = 1_500 };
        Assert.Equal("Good evening, Finnair-niner-six-two, climbing through FL180 for FL210 on KEMA5C.", CheckInComposer.Compose(climbing)!.Transmit);
    }

    [Fact]
    public void CheckIn_Cruise_MaintainsTheLevel()
        => Assert.Equal("Good evening, Finnair-niner-six-two, maintaining FL370.",
            CheckInComposer.Compose(Context(FlightPhase.Cruise, false, 37_010, "FL370"))!.Transmit);

    [Fact]
    public void CheckIn_DescentAndApproach_UseTheStarAndRunway()
    {
        Assert.Equal("Good evening, Finnair-niner-six-two, descending through FL200 for FL120 on LAKU8M.",
            CheckInComposer.Compose(Context(FlightPhase.Descent, false, 20_100, "FL120"))!.Transmit);
        Assert.Equal("Good evening, Finnair-niner-six-two, descending through 4,000 for 3,000 feet on LAKU8M, inbound runway 15.",
            CheckInComposer.Compose(Context(FlightPhase.Approach, false, 4_030, "3,000 feet"))!.Transmit);
    }

    [Fact]
    public void CheckIn_Ground_TaxiOutAndTaxiIn()
    {
        Assert.Equal("Good evening, Finnair-niner-six-two, taxiing to holding point runway 22R.",
            CheckInComposer.Compose(Context(FlightPhase.TaxiOut, true, 20, null))!.Transmit);
        Assert.Equal("Good evening, Finnair-niner-six-two, runway 15 vacated, request taxi to stand Bravo-one-six.",
            CheckInComposer.Compose(Context(FlightPhase.TaxiIn, true, 180, null))!.Transmit);
        Assert.Equal("Good evening, Finnair niner six two, runway 15 vacated, request taxi to stand Bravo one six.",
            CheckInComposer.Compose(Context(FlightPhase.TaxiIn, true, 180, null))!.Spoken);
    }

    [Fact]
    public void CheckIn_NoGreeting_NoCallsign()
    {
        var noGreeting = CheckInComposer.Compose(Context(FlightPhase.Cruise, false, 37_000, null) with { Greeting = null });
        Assert.Equal("Finnair-niner-six-two, maintaining FL370.", noGreeting!.Transmit);
        Assert.Null(CheckInComposer.Compose(Context(FlightPhase.Cruise, false, 37_000, null) with { Callsign = "" }));
    }

    [Theory]
    [InlineData(2_480, "2,500")]
    [InlineData(9_960, "10,000")]
    [InlineData(10_000, "FL100")]
    [InlineData(18_040, "FL180")]
    [InlineData(37_010, "FL370")]
    public void LevelText_FeetBelowTenThousand_FlightLevelsAbove(double altitude, string expected)
        => Assert.Equal(expected, CheckInComposer.LevelText(altitude));

    // EGLL 2026-11-01 (owner report): at the holding point the Tower check-in must not say
    // "taxiing to" — SI's tower answered that with the taxi clearance again.
    [Fact]
    public void CheckIn_TaxiOut_ReportsTheHoldingPoint_ByDistanceAndSpeed()
    {
        var far = Context(FlightPhase.TaxiOut, true, 20, null) with { DistanceToDepartureRunwayNm = 1.2, GroundSpeedKt = 12 };
        Assert.Equal("Good evening, Finnair-niner-six-two, taxiing to holding point runway 22R.", CheckInComposer.Compose(far)!.Transmit);

        var rolling = far with { DistanceToDepartureRunwayNm = 0.2 };
        Assert.Equal("Good evening, Finnair-niner-six-two, approaching holding point runway 22R.", CheckInComposer.Compose(rolling)!.Transmit);

        var stopped = rolling with { GroundSpeedKt = 0 };
        Assert.Equal("Good evening, Finnair-niner-six-two, at holding point runway 22R.", CheckInComposer.Compose(stopped)!.Transmit);

        // The hand-over rule's own figure decides "within".
        Assert.Equal("Good evening, Finnair-niner-six-two, taxiing to holding point runway 22R.",
            CheckInComposer.Compose(stopped with { HoldingPointDistanceNm = 0.1 })!.Transmit);

        // No geometry (no FMS airport, no DFD): the old wording, never a guess.
        Assert.Equal("Good evening, Finnair-niner-six-two, taxiing to holding point runway 22R.",
            CheckInComposer.Compose(stopped with { DistanceToDepartureRunwayNm = null })!.Transmit);
        Assert.Equal("Good evening, Finnair-niner-six-two, at the holding point.",
            CheckInComposer.Compose(stopped with { DepartureRunway = null })!.Transmit);
    }

    [Theory]
    // LGTS 2026-12-11 (rc.15, FIN1897): instructions always, advice never. The first four are the
    // flight's own lines; the next three are its good read-backs, which must stay as they were.
    [InlineData("Finnair-one-eight-niner-seven, Speed 210 knots or less for sequencing.",
        "Speed 210 knots or less, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, Cleared ALIK2F arrival, rest of clearance unchanged. When you're a little closer, grab the ATIS at MAKEDONIA for your arrival runway.",
        "Cleared ALIK2F arrival, rest of clearance unchanged, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, 10 miles from FI16. Turn right heading 140. Descend altitude 3,500 feet until established on the localizer. Cleared for the ILS runway 16 approach.",
        "Turn right heading 140. Descend altitude 3,500 feet until established on the localizer. Cleared for the ILS runway 16 approach, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, Traffic, twelve o'clock, 3 miles, Airbus, 5,000.",
        "Looking out, Finnair-one-eight-niner-seven.", ReadbackKind.Acknowledge)]
    [InlineData("Finnair-one-eight-niner-seven, climb Flight-level-170",
        "Climb FL170, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, Taxi to Terminal 2 Gate 10B via Alpha, hold-short-of runway 28.",
        "Taxi to Terminal 2 Gate one-zero-Bravo via Alpha, hold short of runway 28, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)] // sayintentions.readback 06:11:29Z, as transmitted
    // The same rules on lines of the same kind.
    [InlineData("Finnair-one-eight-niner-seven, Reduce speed to 180 knots due to traffic.",
        "Reduce speed to 180 knots, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, Turn left heading 270 for spacing, descend FL090.",
        "Turn left heading 270, descend FL90, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, Traffic, two o'clock, 5 miles, opposite direction. Turn right heading 090.",
        "Turn right heading 090, looking out, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, 12 miles from touchdown.",
        "Roger, Finnair-one-eight-niner-seven.", ReadbackKind.Acknowledge)]
    [InlineData("Finnair-one-eight-niner-seven, Climb FL100, report when you're level.",
        "Climb FL100, report when you're level, Finnair-one-eight-niner-seven.", ReadbackKind.Readback)]
    [InlineData("Finnair-one-eight-niner-seven, Expect vectors for spacing.",
        "Roger, Finnair-one-eight-niner-seven.", ReadbackKind.Acknowledge)]
    public void InstructionsAlways_AdviceNever(string atc, string expected, ReadbackKind kind)
    {
        var readback = ReadbackComposer.Compose(atc, "Finnair-one-eight-niner-seven", "Makedonia Approach");
        Assert.NotNull(readback);
        Assert.Equal(expected, readback.Transmit);
        Assert.Equal(kind, readback.Kind);
    }

    [Fact]
    public void IdentifiedAndAGreeting_StillNeedNoTransmission()
        => Assert.Null(ReadbackComposer.Compose("Finnair-one-eight-niner-seven, Identified. Good morning", "Finnair-one-eight-niner-seven", "Helsinki Radar"));

    // EGLL→EHAM 2026-11-01 00:51Z (owner report): ATC's own intentions are not read back.
    [Theory]
    [InlineData("Speedbird-four-three-two, Expect the REDF1A arrival. I'll have you descending in about 5 minutes. Say the word if you want to descend sooner.",
        "Expect the REDF1A arrival, Speedbird-four-three-two.", ReadbackKind.Readback)]
    [InlineData("Speedbird-four-three-two, I'll have you descending in about 5 minutes.", "Roger, Speedbird-four-three-two.", ReadbackKind.Acknowledge)]
    [InlineData("Speedbird-four-three-two, I'll call your descent shortly, let me know if you need lower.", "Roger, Speedbird-four-three-two.", ReadbackKind.Acknowledge)]
    [InlineData("Speedbird-four-three-two, I'll have you descending shortly, maintain FL290 for now.", "Maintain FL290 for now, Speedbird-four-three-two.", ReadbackKind.Readback)]
    public void AtcIntentions_AreAcknowledged_NotReadBack(string atc, string expected, ReadbackKind kind)
    {
        var readback = ReadbackComposer.Compose(atc, "Speedbird-four-three-two", "London Control");
        Assert.NotNull(readback);
        Assert.Equal(expected, readback.Transmit);
        Assert.Equal(kind, readback.Kind);
    }

    // EHAM 2026-11-01 01:05Z (owner report): "have you got information Victor?" is answered.
    [Theory]
    [InlineData("Speedbird-four-three-two, Schiphol Approach, Identified. Good morning. Expect the ILS runway 18R approach into Schiphol. And have you got information Victor?", "V",
        "Expect the ILS runway 18R approach into Schiphol, information Victor, Speedbird-four-three-two.")]
    [InlineData("Speedbird-four-three-two, Expect the ILS runway 18R approach into Schiphol. And have you got information Victor?", "U",
        "Expect the ILS runway 18R approach into Schiphol, negative, we have information Uniform, will pick up Victor, Speedbird-four-three-two.")]
    [InlineData("Speedbird-four-three-two, do you have information Victor?", null, "Negative, request information Victor, Speedbird-four-three-two.")]
    [InlineData("Speedbird-four-three-two, confirm you have the latest ATIS information V.", "V", "Information Victor, Speedbird-four-three-two.")]
    public void AtisQuestion_IsAnswered_NeverReadBack(string atc, string? ours, string expected)
    {
        var readback = ReadbackComposer.Compose(atc, "Speedbird-four-three-two", "Schiphol Approach", ours);
        Assert.NotNull(readback);
        Assert.Equal(expected, readback.Transmit);
        Assert.DoesNotContain("have you got", readback.Transmit, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Victor", "V", "information Victor")]
    [InlineData("V", "v", "information Victor")]
    [InlineData("Victor", "Uniform", "negative, we have information Uniform, will pick up Victor")]
    [InlineData("Oscar", "N", "negative, we have information November, will pick up Oscar")] // EFHK 2026-12-12 04:24:57Z
    [InlineData("Oscar", "Lima", "negative, we have information Lima, will pick up Oscar")]    // not the next letter: the same
    [InlineData("Victor", null, "negative, request information Victor")]
    public void AtisAnswer_Shapes(string asked, string? ours, string expected)
        => Assert.Equal(expected, ReadbackComposer.AtisAnswer(asked, ours));

    // EHAM 2026-11-01 01:07Z: ATC explaining itself is not read back either.
    [Fact]
    public void AtcExplanations_AreDropped_FromTheReadback()
    {
        var readback = ReadbackComposer.Compose(
            "Speedbird-four-three-two, Turn left heading 060, vectors for the ILS runway 18R approach. This will give you room to descend.",
            "Speedbird-four-three-two", "Schiphol Approach");
        Assert.Equal("Turn left heading 060, vectors for the ILS runway 18R approach, Speedbird-four-three-two.", readback!.Transmit);
        Assert.Equal(ReadbackKind.Readback, readback.Kind);
    }

    // ---- LGTS-EFHK 2026-12-12 on rc.16 (FIN1898, session-20261212-003340) ----

    private const string Finnair = "Finnair-one-eight-niner-eight";

    // The check-in of the flight said "... on Intor niner Bravo"; the read-backs said "INTO9B".
    private static SpokenProcedures FlightProcedures(string star = "INTOR9B")
    {
        var spoken = new ProsimCompanion.Core.Speech.SpokenText();
        return new SpokenProcedures(
            Sid: "NEPO1F",
            SidSpoken: spoken.Procedure("NEPO1F", "LGTS"),
            Star: star,
            StarSpoken: spoken.Procedure(star, "EFHK"),
            Resolve: (identifier, arrival) => spoken.Procedure(identifier, arrival ? "EFHK" : "LGTS"));
    }

    [Fact]
    public void WhatTheProcedureSpeechReturns_ForTheFlightsStar()
    {
        var spoken = new ProsimCompanion.Core.Speech.SpokenText();

        // No fix named INTO: the base is said as a word. flight.json's INTOR9B gives the
        // check-in's words.
        Assert.Equal("Into niner Bravo", spoken.Procedure("INTO9B", "EFHK"));
        Assert.Equal("Intor niner Bravo", spoken.Procedure("INTOR9B", "EFHK"));
    }

    [Theory]
    // 03:37:31Z
    [InlineData("Finnair-one-eight-niner-eight, Expect the INTO9B arrival. I'll call your descent in roughly twenty minutes.",
        "Expect the INTO9B arrival, Finnair-one-eight-niner-eight.",
        "Expect the Intor niner Bravo arrival, Finnair one eight niner eight.")]
    // 03:57:06Z
    [InlineData("Finnair-one-eight-niner-eight, When ready descend Flight-level-3-hundred. Cleared for the INTO9B arrival.",
        "When ready descend FL300. Cleared for the INTO9B arrival, Finnair-one-eight-niner-eight.",
        "When ready descend flight level three zero zero. Cleared for the Intor niner Bravo arrival, Finnair one eight niner eight.")]
    public void TheFlightsStar_IsSpokenInWords_AndTransmittedAsWritten(string atc, string transmit, string spoken)
    {
        var readback = ReadbackComposer.Compose(atc, Finnair, "Helsinki Control", procedures: FlightProcedures());

        Assert.NotNull(readback);
        Assert.Equal(transmit, readback.Transmit);   // SayIntentions gets the identifier
        Assert.Equal(spoken, readback.Spoken);
    }

    [Fact]
    public void TheFlightsStar_WithTheSameSpellingAsAtc_IsSpokenInItsOwnWords()
    {
        var readback = ReadbackComposer.Compose(
            "Finnair-one-eight-niner-eight, Expect the INTO9B arrival.", Finnair, null, procedures: FlightProcedures("INTO9B"));

        Assert.Equal("Expect the Into niner Bravo arrival, Finnair one eight niner eight.", readback!.Spoken);
    }

    [Theory]
    // Another procedure than the flight's, named before "arrival" / "departure": the shared procedure speech.
    [InlineData("Finnair-one-eight-niner-eight, Expect the LAKUT2M arrival.", "Expect the Lakut two Mike arrival, Finnair one eight niner eight.")]
    [InlineData("Finnair-one-eight-niner-eight, Cleared the ARGES1G departure, climb FL140.", "Cleared the Arges one Golf departure, climb flight level one four zero, Finnair one eight niner eight.")]
    // The flight's own SID, wherever it stands.
    [InlineData("Finnair-one-eight-niner-eight, Cleared to Helsinki via NEPO1F, squawk 2471.", "Cleared to Helsinki via Nepo one Foxtrot, squawk two four seven one, Finnair one eight niner eight.")]
    // The same shape and no procedure: untouched.
    [InlineData("Finnair-one-eight-niner-eight, Expect the ILS CAT3 approach runway 04L.", "Expect the ILS CAT3 approach runway zero four left, Finnair one eight niner eight.")]
    public void OtherProcedureShapedTokens_AreWordsOnlyBeforeAProcedureWord(string atc, string spoken)
    {
        var readback = ReadbackComposer.Compose(atc, Finnair, null, procedures: FlightProcedures());

        Assert.Equal(spoken, readback!.Spoken);
        Assert.DoesNotContain("niner Bravo", readback.Transmit, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutProcedureWords_TheReadbackIsSpokenAsBefore()
    {
        var readback = ReadbackComposer.Compose("Finnair-one-eight-niner-eight, Expect the INTO9B arrival.", Finnair, null);

        Assert.Equal("Expect the INTO9B arrival, Finnair one eight niner eight.", readback!.Spoken);
    }

    [Theory]
    [InlineData("INTO9B", "INTOR9B", true)]
    [InlineData("INTOR9B", "INTO9B", true)]
    [InlineData("INTO9B", "into9b", true)]
    [InlineData("INTO9B", "INTO9C", false)]
    [InlineData("INTO8B", "INTOR9B", false)]
    [InlineData("LAKUT2M", "INTOR9B", false)]
    [InlineData("INTO9B", null, false)]
    public void AtcsToken_NamesTheFlightsProcedure_WhenOnlyTheBaseIsCutElsewhere(string token, string? identifier, bool same)
        => Assert.Equal(same, SpokenProcedures.Same(token, identifier));

    // 01:25:01Z: the read-back was "Hold short of runway 34, landing traffic, an ATR 1 mile final, ...".
    [Theory]
    [InlineData("Finnair-one-eight-niner-eight, hold-short-of runway 34, landing traffic, an ATR 1 mile final",
        "Hold short of runway 34, Finnair-one-eight-niner-eight.")]
    [InlineData("Finnair-one-eight-niner-eight, hold-short-of runway 34, traffic on short final.",
        "Hold short of runway 34, Finnair-one-eight-niner-eight.")]
    [InlineData("Finnair-one-eight-niner-eight, hold-short-of runway 34, an Airbus 2 mile final",
        "Hold short of runway 34, Finnair-one-eight-niner-eight.")]
    [InlineData("Finnair-one-eight-niner-eight, Taxi to holding point runway 34 via Alpha, hold-short-of runway 28, landing traffic, a company Airbus.",
        "Taxi to holding point runway 34 via Alpha, hold short of runway 28, Finnair-one-eight-niner-eight.")]
    // An instruction after the traffic stays.
    [InlineData("Finnair-one-eight-niner-eight, hold-short-of runway 34, landing traffic, an ATR 1 mile final, expect departure in 2 minutes",
        "Hold short of runway 34, expect departure in 2 minutes, Finnair-one-eight-niner-eight.")]
    // No traffic: as before.
    [InlineData("Finnair-one-eight-niner-eight, Taxi to Terminal 2 Gate 10B via Alpha, hold-short-of runway 28.",
        "Taxi to Terminal 2 Gate one-zero-Bravo via Alpha, hold short of runway 28, Finnair-one-eight-niner-eight.")]
    public void TrafficInformationAfterAHoldShort_IsNotReadBack(string atc, string transmit)
    {
        var readback = ReadbackComposer.Compose(atc, Finnair, "Makedonia Ground");

        Assert.NotNull(readback);
        Assert.Equal(transmit, readback.Transmit);
        Assert.Equal(ReadbackKind.Readback, readback.Kind);
    }

    // 04:24:48Z Helsinki Radar asked for Oscar; the app held November.
    [Fact]
    public void AnOlderAtisLetter_IsAnsweredHonestly_WithThePickup()
    {
        var readback = ReadbackComposer.Compose(
            "Finnair-one-eight-niner-eight, Helsinki Radar, Identified. Expect the ILS runway 04L approach. Confirm you have information Oscar",
            Finnair, "Helsinki Radar", "N");

        Assert.Equal(
            "Expect the ILS runway 04L approach, negative, we have information November, will pick up Oscar, Finnair-one-eight-niner-eight.",
            readback!.Transmit);
    }
}
