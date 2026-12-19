using ProsimCompanion.Core.Speech;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit CB (rc.20; flight of 2026-12-18, ESSA): SayIntentions wrote "runway 1-9-left" and
/// the First Officer read back "runway zero one-9-left". A runway written digit by digit with
/// hyphens becomes a designator before the two-digit rule of commit BF reads it.
/// </summary>
public sealed class AtcRunwayHyphenRc20Tests
{
    private const string Testair = "Testair-four-two-one";

    [Theory]
    [InlineData("Taxi to holding point runway 1-9-left via Y", "Taxi to holding point runway 19L via Y")]
    [InlineData("hold short of runway 0-4-right", "hold short of runway 04R")]
    [InlineData("cleared for takeoff runway 2-7", "cleared for takeoff runway 27")]
    [InlineData("runway 19-left, line up and wait", "runway 19L, line up and wait")]
    [InlineData("runway 4-right", "runway 4R")]                          // one digit stays one digit: FAA says it as written
    [InlineData("runway 0-9-centre", "runway 09C")]
    [InlineData("Runway 3-6-C", "Runway 36C")]
    [InlineData("cross-runway 0-4-right", "cross-runway 04R")]
    [InlineData("rwy 2-2-R", "rwy 22R")]
    public void AHyphenatedRunway_BecomesADesignator(string text, string expected)
        => Assert.Equal(expected, SpokenRunway.Normalize(text));

    [Theory]
    [InlineData("Taxi to holding point runway 03 via A")]               // compact forms are not touched
    [InlineData("holding point runway 4R")]
    [InlineData("runway 22L vacated")]
    [InlineData("runway 27, right turn approved")]
    [InlineData("runway 4-0-left")]                                      // 40 is no runway
    [InlineData("runway 0-0")]
    [InlineData("runway 1-9-0")]                                         // three digits: a heading or a mistake, not a runway
    [InlineData("heading 1-9-0")]
    [InlineData("cross-runway one-two, then continue taxi via A1")]      // digit words are said correctly as written
    [InlineData("runway one-niner-left")]
    [InlineData("Push and start approved. Face North-West.")]
    [InlineData("")]
    public void OtherText_IsLeftAsWritten(string text)
        => Assert.Equal(text, SpokenRunway.Normalize(text));

    [Fact]
    public void TheTaxiCorrectionOfTheFlight_IsReadBackWithTheRunwayInTwoDigits()
    {
        // 2026-12-18 23:50:29Z, Arlanda Ground (callsign replaced).
        const string atc = "Testair-four-two-one, X-Ray was a right turn, toward Whiskey — you stayed on Yankee. Okay. "
            + "New instructions: Taxi to holding point runway 1-9-left via Y, PA, X, W, W8";

        var readback = ReadbackComposer.Compose(atc, Testair, "Arlanda Ground");

        Assert.NotNull(readback);
        Assert.Contains("holding point runway 19L via", readback.Transmit, StringComparison.Ordinal);
        Assert.Contains("holding point runway one niner left via", readback.Spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("zero one", readback.Spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("1-9", readback.Spoken, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RadioPhraseology.Icao, "runway zero four right")]
    [InlineData(RadioPhraseology.Uk, "runway zero four right")]
    [InlineData(RadioPhraseology.Faa, "runway zero four right")]         // written with its zero, so FAA says the zero too
    public void EveryStyle_SaysTheNormalisedRunway(RadioPhraseology style, string expected)
    {
        var readback = ReadbackComposer.Compose("Testair-four-two-one, hold short of runway 0-4-right.", Testair, null, style: style);

        Assert.NotNull(readback);
        Assert.Contains(expected, readback.Spoken, StringComparison.Ordinal);
    }

    [Fact]
    public void TheApproachReader_TakesAHyphenatedRunway()
    {
        var cleared = ArrivalApproachParser.Cleared("Testair-four-two-one, cleared ILS approach runway 1-9-left.");

        Assert.NotNull(cleared);
        Assert.Equal("ILS", cleared.Value.Type);
        Assert.Equal("19L", cleared.Value.Runway);
    }
}
