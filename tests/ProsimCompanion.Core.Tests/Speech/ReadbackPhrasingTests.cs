using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Read-backs sound like a pilot (EGLL→EFHK on rc.13, 2026-12-10). The ATC lines are
/// the ones of that flight's session log.</summary>
public sealed class ReadbackPhrasingTests
{
    private const string Callsign = "Testair-niner-seven-two";

    private static string? Transmit(string atc, string? station = null)
        => ReadbackComposer.Compose($"{Callsign}, {atc}", Callsign, station)?.Transmit;

    // ---- 1: flight levels in words -----------------------------------------------------------

    [Theory]
    [InlineData("descend Flight-level-1-hundred", "Descend FL100, Testair-niner-seven-two.")]            // 03:00:15Z
    [InlineData("descend flight level one hundred", "Descend FL100, Testair-niner-seven-two.")]
    [InlineData("descend FL one zero zero", "Descend FL100, Testair-niner-seven-two.")]
    [InlineData("climb flight level three five zero", "Climb FL350, Testair-niner-seven-two.")]
    [InlineData("climb Flight-level-three-niner-zero", "Climb FL390, Testair-niner-seven-two.")]
    [InlineData("descend flight level two hundred", "Descend FL200, Testair-niner-seven-two.")]
    [InlineData("climb Flight-level-140", "Climb FL140, Testair-niner-seven-two.")]                       // the digit form, as before
    public void FlightLevelInWords_IsReadBackAsFl(string atc, string expected)
        => Assert.Equal(expected, Transmit(atc));

    [Fact]
    public void HoldClearance_WithAFlightLevelInWords_HasNoFlightLevelWordForm()
    {
        // 03:06:26Z.
        var transmit = Transmit(
            "Cleared to LAKUT, maintain Flight-level-1-hundred, hold west as published, expect approach clearance before two zero four three.");

        Assert.Equal(
            "Cleared to LAKUT, maintain FL100, hold west as published, expect approach clearance before two zero four three, Testair-niner-seven-two.",
            transmit);
        Assert.DoesNotContain("Flight-level-", transmit, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Flight-level-1-hundred", "FL100")]
    [InlineData("flight level one hundred", "FL100")]
    [InlineData("FL one zero zero", "FL100")]
    [InlineData("flight level niner zero", "FL090")]
    [InlineData("flight level 100", "flight level 100")]              // digits: the composer's own pattern takes it
    [InlineData("maintain flight level one hundred, hold west", "maintain FL100, hold west")]
    [InlineData("flight level one hundred five zero", "flight level one hundred five zero")]
    [InlineData("flight level change", "flight level change")]
    [InlineData("heading one zero five", "heading one zero five")]
    public void SpokenFlightLevel_Normalize(string text, string expected)
        => Assert.Equal(expected, SpokenFlightLevel.Normalize(text));

    [Fact]
    public void ClearedLevel_ReadsAFlightLevelInWords()
        => Assert.Equal("FL100", ClearedLevelParser.Parse("Testair-niner-seven-two, descend Flight-level-1-hundred"));

    // ---- 2: "notify if" / "advise when" are not instructions ---------------------------------

    [Fact]
    public void NotifyIf_IsNotReadBack()
    {
        // 02:37:40Z: read back as "Expect the LAKU8M arrival. Notify if you're ready to descend before that, …".
        var readback = ReadbackComposer.Compose(
            $"{Callsign}, Expect the LAKU8M arrival. I'll have you descending in about twenty minutes. Notify if you're ready to descend before that.",
            Callsign, "Helsinki Control");

        // rc.19: the "Expect ..." message itself is not read back either - the callsign only.
        Assert.Equal("Testair-niner-seven-two.", readback!.Transmit);
        Assert.DoesNotContain("notify if", readback.Transmit, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Notify when you are ready to descend.")]
    [InlineData("Advise if you need a lower level.")]
    [InlineData("Advise when ready to copy the clearance.")]
    public void NotifyOrAdviseIfOrWhen_Alone_GetsRoger(string atc)
    {
        var readback = ReadbackComposer.Compose($"{Callsign}, {atc}", Callsign, null);

        Assert.Equal(ReadbackKind.Acknowledge, readback!.Kind);
        Assert.Equal("Roger, Testair-niner-seven-two.", readback.Transmit);
    }

    [Fact]
    public void AdviseReady_WithNoIfOrWhen_StaysAnInstruction()
        => Assert.Equal("Descend FL100, advise ready for the approach, Testair-niner-seven-two.",
            Transmit("descend FL100, advise ready for the approach"));

    // ---- 3: "You're cleared" / "your arrival" ------------------------------------------------

    [Fact]
    public void YouAreCleared_BecomesCleared_AndYourBecomesThe()
    {
        // 03:14:32Z: read back as "You're cleared to leave the hold at LAKUT. Resume your arrival, …".
        var transmit = Transmit("We've got things all sorted out. You're cleared to leave the hold at LAKUT. Resume your arrival.");

        Assert.Equal("Cleared to leave the hold at LAKUT. Resume the arrival, Testair-niner-seven-two.", transmit);
    }

    [Theory]
    [InlineData("You are cleared for takeoff runway 15.", "Cleared for takeoff runway 15, Testair-niner-seven-two.")]
    [InlineData("You’re cleared to land runway 15.", "Cleared to land runway 15, Testair-niner-seven-two.")]
    [InlineData("Runway 15, you're cleared to land.", "Runway 15, cleared to land, Testair-niner-seven-two.")]
    [InlineData("Descend FL100 at your discretion.", "Descend FL100 at your discretion, Testair-niner-seven-two.")]
    public void YouAre_AtTheFrontOrAfterAComma_IsDropped(string atc, string expected)
        => Assert.Equal(expected, Transmit(atc));

    // ---- 4: two-letter taxiways after "via" --------------------------------------------------

    [Fact]
    public void TaxiRoute_TwoLetterTaxiways_AreSpelled()
    {
        // 03:30:14Z: read back as "… via Yankee, AC, AV, AT, …".
        var readback = ReadbackComposer.Compose(
            $"{Callsign}, Taxi to Terminal 2 Gate W46 via Y, AC, AV, AT. Good evening.", Callsign, "Helsinki Ground");

        Assert.Equal(
            "Taxi to Terminal 2 Gate Whiskey-four-six via Yankee, Alpha-Charlie, Alpha-Victor, Alpha-Tango, Testair-niner-seven-two.",
            readback!.Transmit);
        Assert.Contains("via Yankee, Alpha Charlie, Alpha Victor, Alpha Tango", readback.Spoken, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Taxi to holding point runway 22R via AV2, Y and AC.",
        "Taxi to holding point runway 22R via Alpha-Victor-two, Yankee and Alpha-Charlie, Testair-niner-seven-two.")]
    [InlineData("Taxi via AC AV, hold short of runway 15.",
        "Taxi via Alpha-Charlie Alpha-Victor, hold short of runway 15, Testair-niner-seven-two.")]
    // Never outside the "via" list: ILS, QNH, ATC, RNAV, a runway designator, a level.
    [InlineData("Cleared ILS approach runway 22R, QNH 1013.", "Cleared ILS approach runway 22R, QNH 1013, Testair-niner-seven-two.")]
    [InlineData("Cleared RNAV approach runway 04L via LAKUT, maintain FL100.",
        "Cleared RNAV approach runway 04L via LAKUT, maintain FL100, Testair-niner-seven-two.")]
    [InlineData("Taxi via Y, contact ATC on the ground frequency for runway 22R.",
        "Taxi via Yankee, contact ATC on the ground frequency for runway 22R, Testair-niner-seven-two.")]
    public void TaxiRoute_OnlyTheViaListIsSpelled(string atc, string expected)
        => Assert.Equal(expected, Transmit(atc));

    // ---- 5: the check-in names the approach --------------------------------------------------

    private static CheckInContext Arrival(string? approach) => new(
        Greeting: "Good evening",
        Callsign: Callsign,
        Phase: FlightPhase.Approach,
        OnGround: false,
        AltitudeFt: 2100,
        ClearedLevel: "2,000 feet",
        Sid: null,
        Star: "LAKU8M",
        DepartureRunway: null,
        ArrivalRunway: "15",
        Gate: null,
        StarSpoken: "Lakut eight Mike",
        VerticalSpeedFpm: -700,
        Approach: approach);

    [Fact]
    public void CheckIn_AfterTheApproachClearance_NamesTheApproach_NotTheArrivalRoute()
    {
        // 03:21:38Z cleared for the ILS runway 15 approach; 03:25:08Z the Tower check-in said
        // "… on Lakut eight Mike, inbound runway 15."
        var state = ArrivalApproach.None.After(
            $"{Callsign}, turn left heading 105, descend altitude 2,000 feet until established, cleared for the ILS runway 15 approach.");

        Assert.Equal("the ILS runway 15", state.CheckInPhrase("15"));
        Assert.Equal(
            "Good evening, Testair-niner-seven-two, descending through 2,100 for 2,000 feet on the ILS runway 15.",
            CheckInComposer.Compose(Arrival(state.CheckInPhrase("15")))!.Transmit);
    }

    [Fact]
    public void CheckIn_AfterAHeadingVector_SaysVectorsForTheExpectedApproach()
    {
        var state = ArrivalApproach.None
            .After($"{Callsign}, expect the ILS runway 15 approach.")
            .After($"{Callsign}, turn right heading 090.");

        Assert.Equal("vectors for the ILS runway 15", state.CheckInPhrase("15"));
        Assert.Equal(
            "Good evening, Testair-niner-seven-two, descending through 2,100 for 2,000 feet on vectors for the ILS runway 15.",
            CheckInComposer.Compose(Arrival(state.CheckInPhrase("15")))!.Transmit);
    }

    [Fact]
    public void CheckIn_WithNothingReadBack_NamesTheArrivalRoute_AsBefore()
    {
        Assert.Null(ArrivalApproach.None.CheckInPhrase("15"));
        Assert.Null(ArrivalApproach.None.After($"{Callsign}, expect the ILS runway 15 approach.").CheckInPhrase("15"));
        Assert.Equal(
            "Good evening, Testair-niner-seven-two, descending through 2,100 for 2,000 feet on Lakut eight Mike, inbound runway 15.",
            CheckInComposer.Compose(Arrival(null))!.Transmit);
    }

    [Theory]
    [InlineData("turn left heading 060, vectors for the ILS runway 18R approach", null, "vectors for the ILS runway 18R")]
    [InlineData("fly heading 270", "22L", "vectors for runway 22L")]
    [InlineData("fly heading 270", null, "vectors")]
    [InlineData("cleared ILS approach", "15", "the ILS runway 15")]
    [InlineData("cleared ILS approach", null, "the ILS approach")]
    [InlineData("cleared RNAV runway 04 left approach", "15", "the RNAV runway 04L")]
    [InlineData("cleared visual approach runway 15", null, "the visual approach runway 15")]
    [InlineData("cleared for the localizer approach runway 22R", null, "the localizer runway 22R")]
    [InlineData("cleared direct to the VOR, expect approach clearance before two zero four three", "15", null)]
    [InlineData("descend FL100", "15", null)]
    public void ArrivalApproach_OneLine(string atc, string? arrivalRunway, string? expected)
        => Assert.Equal(expected, ArrivalApproach.None.After(atc).CheckInPhrase(arrivalRunway));

    [Fact]
    public void ArrivalApproach_TheClearanceOutranksTheVector_AndALaterClearanceReplacesIt()
    {
        var state = ArrivalApproach.None
            .After("turn left heading 105")
            .After("cleared for the ILS runway 15 approach")
            .After("turn right heading 150");
        Assert.Equal("the ILS runway 15", state.CheckInPhrase("15"));

        Assert.Equal("the RNAV runway 22L", state.After("cleared RNAV approach runway 22L").CheckInPhrase("15"));
        Assert.Same(state, state.After(null));
    }
}
