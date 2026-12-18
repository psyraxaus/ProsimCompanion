using ProsimCompanion.Core.Speech;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit BM (2026-12-19): three read-back items from the rc.19 flights, with the ATC lines
/// of the sessions as the inputs. (1) A separate "Expect ..." sentence with no time or limit
/// and an "... acknowledged" sentence are not read back. (2) ATC's explanation of a mistake
/// and the "New instructions:" marker are not read back. (3) A speed limit said as a
/// statement is read back as an instruction.
/// </summary>
public sealed class AtcReadbackRc19FollowUpTests
{
    private const string Testair421 = "Testair-four-two-one";
    private const string Testair357 = "Testair-three-five-seven";

    private static Readback Compose(string atc, string callsign)
        => ReadbackComposer.Compose(atc, callsign, null)!;

    // ---- 1: 2026-12-18 03:53:40Z, Helsinki Control ----

    [Fact]
    public void ExpectLower_AndArrivalAcknowledged_AreNotReadBack()
    {
        var readback = Compose(
            "Testair-four-two-one, Continue descent to FL220. Expect lower closer to destination. XILA6P arrival acknowledged", Testair421);

        Assert.Equal(ReadbackKind.Readback, readback.Kind);
        Assert.Equal("Continue descent FL220, Testair-four-two-one.", readback.Transmit);
        Assert.Equal("Continue descent flight level two two zero, Testair four two one.", readback.Spoken);
    }

    [Theory]
    [InlineData("Descend to FL120. Expect further clearance at 25.", "Descend FL120. Expect further clearance at 25, Testair-four-two-one.")]
    [InlineData("Hold short of runway 22L. Expect departure in 2 minutes.", "Hold short of runway 22L. Expect departure in 2 minutes, Testair-four-two-one.")]
    [InlineData("Climb FL100, expect higher in 5 minutes.", "Climb FL100, expect higher in 5 minutes, Testair-four-two-one.")]
    public void AnExpectWithATimeOrALimit_StaysInTheReadBack(string atc, string transmit)
        => Assert.Equal(transmit, Compose($"{Testair421}, {atc}", Testair421).Transmit);

    [Theory]
    [InlineData("Descend FL100. Expect vectors for the ILS runway 22L.", "Descend FL100, Testair-four-two-one.")]
    [InlineData("Turn left heading 250. Gate F38 confirmed.", "Turn left heading 250, Testair-four-two-one.")]
    [InlineData("Okay. Descend FL110.", "Descend FL110, Testair-four-two-one.")]
    public void InformationBesideAClearance_IsDropped(string atc, string transmit)
        => Assert.Equal(transmit, Compose($"{Testair421}, {atc}", Testair421).Transmit);

    [Theory]
    [InlineData("XILA6P arrival acknowledged.")]
    [InlineData("Okay.")]
    public void InformationAlone_IsRogerOrNothing(string atc)
    {
        var readback = ReadbackComposer.Compose($"{Testair421}, {atc}", Testair421, null);
        Assert.True(readback is null || readback.Kind == ReadbackKind.Acknowledge, readback?.Transmit);
    }

    [Fact]
    public void AClearanceThatEndsWithConfirmed_IsStillReadBack()
        => Assert.Equal(
            "Cleared ILS approach runway 22L confirmed, Testair-four-two-one.",
            Compose($"{Testair421}, Cleared ILS approach runway 22L confirmed.", Testair421).Transmit);

    // ---- 2: 2026-12-18 04:20:37Z ----

    [Fact]
    public void TheExplanationOfAWrongTurn_IsNotReadBack_OnlyTheNewInstruction()
    {
        var readback = Compose(
            "Testair-four-two-one, That's not the route. Zulu-Juliet was a left turn, toward Yankee, but you turned onto Zulu-Foxtrot. Okay. New instructions: taxi to Terminal 5 Gate F38 via ZF, Z, U, Y, X, ZQ",
            Testair421);

        Assert.Equal(ReadbackKind.Readback, readback.Kind);
        Assert.Equal(
            "Taxi to Terminal 5 Gate Foxtrot-three-eight via Zulu-Foxtrot, Zulu, Uniform, Yankee, X-ray, Zulu-Quebec, Testair-four-two-one.",
            readback.Transmit);
        Assert.DoesNotContain("left turn", readback.Spoken, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("instructions", readback.Spoken, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("You missed the turn onto Yankee. Hold position.", "Hold position, Testair-four-two-one.")]
    [InlineData("That was the wrong taxiway. Turn right on Zulu, hold short of runway 22L.", "Turn right on Zulu, hold short of runway 22L, Testair-four-two-one.")]
    public void AnExplanationWithoutTheMarker_IsDropped_TheInstructionStays(string atc, string transmit)
        => Assert.Equal(transmit, Compose($"{Testair421}, {atc}", Testair421).Transmit);

    [Fact]
    public void OnlyAnExplanation_IsRoger()
        => Assert.Equal(
            "Roger, Testair-four-two-one.",
            Compose($"{Testair421}, Zulu-Juliet was a left turn, toward Yankee, but you turned onto Zulu-Foxtrot.", Testair421).Transmit);

    [Theory]
    [InlineData("Turn left heading 250.")]
    [InlineData("Taxi to holding point runway 22L via Alpha, Bravo.")]
    [InlineData("Cross runway 15, turn right on Yankee.")]
    public void AnInstructionWithTurnInIt_IsNotAnExplanation(string atc)
        => Assert.Equal(ReadbackKind.Readback, Compose($"{Testair421}, {atc}", Testair421).Kind);

    // ---- 3: 2026-12-15 02:08:44Z, Helsinki Radar ----

    [Fact]
    public void YouNeedToBeBelow250Knots_IsReadBackAsASpeedInstruction()
    {
        var readback = Compose("Testair-three-five-seven, You need to be below 250 knots", Testair357);

        Assert.Equal(ReadbackKind.Readback, readback.Kind);
        Assert.Equal("Speed below 250 knots, Testair-three-five-seven.", readback.Transmit);
        Assert.Equal(readback.Spoken, RadioSpeech.Spoken(readback.Transmit, RadioPhraseology.Icao, Testair357));
    }

    [Theory]
    [InlineData("You need to be at 210 knots or less.", "Speed 210 knots or less, Testair-three-five-seven.")]
    [InlineData("I need you below 220 knots.", "Speed below 220 knots, Testair-three-five-seven.")]
    [InlineData("You should be under 250 knots.", "Speed under 250 knots, Testair-three-five-seven.")]
    public void OtherStatementForms_OfASpeedLimit(string atc, string transmit)
        => Assert.Equal(transmit, Compose($"{Testair357}, {atc}", Testair357).Transmit);

    [Fact]
    public void TheInstructionForm_IsAsBefore()
        => Assert.Equal(
            "Reduce speed below 250 knots, Testair-three-five-seven.",
            Compose("Testair-three-five-seven, Reduce speed below 250 knots", Testair357).Transmit);
}
