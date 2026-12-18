using ProsimCompanion.Core.Speech;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit BF (rc.19, 2026-12-15): three items of pilot phraseology. (1) Runway designators
/// are two digits ("Holding point runway 3, ready for departure" on 2026-12-14; "4R").
/// (2) A message that is only "Expect ..." gets the callsign, no read-back. (3) An ATIS
/// letter is read back only when it is the letter the app holds.
/// </summary>
public sealed class AtcPhraseologyRc19Tests
{
    private const string Finnair = "Finnair-five-three-four";

    // ---- 1: runway designators ----

    [Theory]
    [InlineData("Tower, Finnair-five-three-four, holding point runway 3, ready for departure", "Tower, Finnair five three four, holding point runway zero three, ready for departure")]
    [InlineData("Tower, Finnair-five-three-four, holding point runway 03, ready for departure", "Tower, Finnair five three four, holding point runway zero three, ready for departure")]
    [InlineData("holding point runway 4R.", "holding point runway zero four right.")]
    [InlineData("holding point runway 04R.", "holding point runway zero four right.")]
    [InlineData("runway 22 vacated, request taxi.", "runway two two vacated, request taxi.")]
    [InlineData("Line up and wait runway 22L.", "Line up and wait runway two two left.")]
    [InlineData("Cleared ILS approach runway 9C.", "Cleared ILS approach runway zero niner center.")]
    [InlineData("Taxi via Alpha, hold short of 4R.", "Taxi via Alpha, hold short of zero four right.")]
    public void Icao_ARunwayIsTwoDigits_EachOneSpoken(string transmit, string spoken)
    {
        Assert.Equal(spoken, RadioSpeech.Spoken(transmit, RadioPhraseology.Icao));
        Assert.Equal(spoken, RadioSpeech.Spoken(transmit, RadioPhraseology.Uk));
    }

    [Theory]
    [InlineData("3", null, "zero three")]
    [InlineData("03", null, "zero three")]
    [InlineData("4", "R", "zero four right")]
    [InlineData("22", "L", "two two left")]
    [InlineData("36", "C", "three six center")]
    public void RunwayWords_PadToTwoDigits(string digits, string? side, string expected)
        => Assert.Equal(expected, RadioSpeech.RunwayWords(digits, side));

    [Fact]
    public void Faa_IsAsBefore_NoLeadingZeroIsAdded()
    {
        // FAA says "runway four right" (AIM 4-2-8): what is written is not padded.
        Assert.Equal("holding short runway 4R.", RadioSpeech.Spoken("holding short runway 4R.", RadioPhraseology.Faa));
        Assert.Equal("holding short runway zero four right.", RadioSpeech.Spoken("holding short runway 04R.", RadioPhraseology.Faa));
    }

    [Theory]
    [InlineData("Squawk 4521.", "Squawk four five two one.")]
    [InlineData("Contacting Tower on 118.700.", "Contacting Tower on one one eight decimal seven zero zero.")]
    [InlineData("Climb FL100.", "Climb flight level one zero zero.")]
    [InlineData("Taxi via A4 and B12.", "Taxi via A4 and B12.")]     // a taxiway name is not a runway
    public void OtherNumbers_AreNotTakenForARunway(string transmit, string spoken)
        => Assert.Equal(spoken, RadioSpeech.Spoken(transmit, RadioPhraseology.Icao));

    [Fact]
    public void TheTextSentToSayIntentions_IsNotChanged()
    {
        var readback = ReadbackComposer.Compose($"{Finnair}, line up and wait runway 4R.", Finnair, null)!;

        Assert.Equal("Line up and wait runway 4R, Finnair-five-three-four.", readback.Transmit);
        Assert.Equal("Line up and wait runway zero four right, Finnair five three four.", readback.Spoken);
    }

    // ---- 2: "Expect ..." ----

    [Theory]
    [InlineData("Expect the ILS approach runway 03.")]
    [InlineData("Expect runway 04R for departure.")]
    [InlineData("Expect vectors for the ILS runway 22L.")]
    [InlineData("Expect the INTO9B arrival.")]
    [InlineData("Rovaniemi Tower, good evening. Expect the ILS approach runway 03.")]
    [InlineData("Expect the INTO9B arrival. I'll call your descent in roughly twenty minutes.")]
    public void AMessageThatIsOnlyExpect_GetsTheCallsignOnly(string atc)
    {
        var readback = ReadbackComposer.Compose($"{Finnair}, {atc}", Finnair, "Rovaniemi Tower")!;

        Assert.Equal("Finnair-five-three-four.", readback.Transmit);
        Assert.Equal("Finnair five three four.", readback.Spoken);
        Assert.Equal(ReadbackKind.Acknowledge, readback.Kind);
    }

    [Theory]
    // An instruction in the same message: the whole read-back is as before.
    // Changed by commit BM (2026-12-19): a separate "Expect ..." sentence with no time or
    // limit is not read back beside a clearance.
    [InlineData("Descend FL100. Expect the ILS approach runway 03.", "Descend FL100, Finnair-five-three-four.")]
    [InlineData("Hold at LAKUT. Expect further clearance at 25.", "Hold at LAKUT. Expect further clearance at 25, Finnair-five-three-four.")]
    [InlineData("Climb FL100, expect higher in 5 minutes.", "Climb FL100, expect higher in 5 minutes, Finnair-five-three-four.")]
    [InlineData("Hold short of runway 34, expect departure in 2 minutes.", "Hold short of runway 34, expect departure in 2 minutes, Finnair-five-three-four.")]
    public void ExpectInsideAClearance_IsReadBackWithIt_AsBefore(string atc, string transmit)
    {
        var readback = ReadbackComposer.Compose($"{Finnair}, {atc}", Finnair, null)!;

        Assert.Equal(transmit, readback.Transmit);
        Assert.Equal(ReadbackKind.Readback, readback.Kind);
    }

    [Fact]
    public void ExpectOnly_WithAnAtisQuestion_AnswersTheQuestionOnly()
    {
        var readback = ReadbackComposer.Compose(
            $"{Finnair}, Expect the ILS approach runway 03. Have you got information Kilo?", Finnair, null, ourAtisLetter: "K")!;

        Assert.Equal("Information Kilo, Finnair-five-three-four.", readback.Transmit);
    }

    [Fact]
    public void ExpectOnly_WithoutACallsign_IsRoger()
        => Assert.Equal("Roger.", ReadbackComposer.Compose("Expect the ILS approach runway 03.", null, null)!.Transmit);

    // ---- 3: the ATIS letter ----

    [Theory]
    [InlineData("Taxi to holding point runway 03 via A, information Kilo.")]
    [InlineData("Information Kilo is current, taxi to holding point runway 03 via A.")]
    [InlineData("Taxi to holding point runway 03 via A with information Kilo.")]
    public void ALetterTheAppDoesNotHold_IsNotReadBack(string atc)
    {
        foreach (var ours in new[] { null, "J" })
        {
            var readback = ReadbackComposer.Compose($"{Finnair}, {atc}", Finnair, null, ourAtisLetter: ours)!;

            Assert.Equal("Taxi to holding point runway 03 via Alpha, Finnair-five-three-four.", readback.Transmit);
            Assert.DoesNotContain("Kilo", readback.Spoken, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("K")]
    [InlineData("Kilo")]
    public void TheLetterTheAppHolds_IsReadBack(string ours)
    {
        var readback = ReadbackComposer.Compose(
            $"{Finnair}, taxi to holding point runway 03 via A, information Kilo.", Finnair, null, ourAtisLetter: ours)!;

        Assert.Equal("Taxi to holding point runway 03 via Alpha, information Kilo, Finnair-five-three-four.", readback.Transmit);
    }

    [Fact]
    public void TheLetterTheAppHolds_IsReadBackWithoutIsCurrent()
    {
        var readback = ReadbackComposer.Compose(
            $"{Finnair}, cleared to Helsinki via the OSMAK1A departure, squawk 4521, information Kilo is current.", Finnair, null, ourAtisLetter: "K")!;

        Assert.EndsWith("squawk 4521, information Kilo, Finnair-five-three-four.", readback.Transmit, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyANewAtisLetter_TheAppDoesNotHold_IsRoger()
    {
        var readback = ReadbackComposer.Compose($"{Finnair}, information Lima is now current.", Finnair, null, ourAtisLetter: "K")!;

        Assert.Equal("Roger, Finnair-five-three-four.", readback.Transmit);
        Assert.Equal(ReadbackKind.Acknowledge, readback.Kind);
    }

    [Theory]
    [InlineData("Startup approved, advise you have information Kilo.", null, "Startup approved, negative, request information Kilo, Finnair-five-three-four.")]
    [InlineData("Startup approved, advise when you have information Kilo.", "K", "Startup approved, information Kilo, Finnair-five-three-four.")]
    public void AdviseYouHaveInformation_IsTheAtisQuestion_NoWordIsLeftBehind(string atc, string? ours, string transmit)
        => Assert.Equal(transmit, ReadbackComposer.Compose($"{Finnair}, {atc}", Finnair, null, ourAtisLetter: ours)!.Transmit);

    [Fact]
    public void TrafficInformation_IsNotAnAtisLetter()
    {
        // "information" followed by a word that is no letter stays as it was.
        var readback = ReadbackComposer.Compose($"{Finnair}, contact Rovaniemi information service on 118.700.", Finnair, null);

        Assert.NotNull(readback);
    }
}
