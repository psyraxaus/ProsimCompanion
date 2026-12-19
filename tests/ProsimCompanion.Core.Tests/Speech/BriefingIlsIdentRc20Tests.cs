using ProsimCompanion.Core.Speech;
using ProsimCompanion.Speech.Briefings;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Commit CG (rc.20; ESSA 2026-12-18 23:11:19Z): the departure briefing said "ILS
/// USA on one one one decimal three five" — the ident was read as a word.</summary>
public sealed class BriefingIlsIdentRc20Tests
{
    [Theory]
    [InlineData("USA", "Uniform Sierra Alpha")]
    [InlineData("IMEA", "India Mike Echo Alpha")]
    [InlineData("i-ll", "India Lima Lima")]
    [InlineData("N2", "November two")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void SpellAll_GivesEveryLetterItsWord(string? ident, string expected)
        => Assert.Equal(expected, NatoPhonetics.SpellAll(ident));

    private static BriefingFacts Facts(string ident, bool departure = true)
        => new(
            IsDeparture: departure, Airport: "ESSA", Runway: "19L", Sid: null, Star: null, Approach: null,
            Nav: new NavDataFacts(
                AiracCycle: "2612", TransitionAltitudeFt: 5000, TransitionLevel: null,
                RunwayTrueHeading: 190, RunwayLengthFt: 8202, RunwayElevationFt: null,
                IlsIdent: ident, IlsFrequencyMhz: 111.35, GlideSlopeAngle: 3.0),
            V1: null, Vr: null, V2: null, WindDirDeg: null, WindSpeedKt: null, QnhHpa: null, Minima: null);

    [Fact]
    public void TheArrivalTemplate_SpellsTheIdent()
        => Assert.Contains("ILS Uniform Sierra Alpha, frequency 111.35.", BriefingComposer.Template(Facts("USA", departure: false)), StringComparison.Ordinal);

    [Fact]
    public void TheFactsForTheModel_CarryTheSpelledIdent_NotTheCode()
    {
        var block = BriefingComposer.FactBlock(Facts("USA"));

        Assert.Contains("- ILS identifier (say exactly these words): Uniform Sierra Alpha", block, StringComparison.Ordinal);
        Assert.DoesNotContain("USA", block, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePrompt_SaysTheIdentIsACode()
        => Assert.Contains("The ILS identifier is a code, never a word", BriefingComposer.SystemPrompt(true, "morning"), StringComparison.Ordinal);

    [Theory]
    // The sentence of the flight.
    [InlineData("ILS USA on one one one decimal three five, glideslope three degrees.",
        "ILS Uniform Sierra Alpha on one one one decimal three five, glideslope three degrees.")]
    [InlineData("I L S U S A on one one one decimal three five.", "I L S Uniform Sierra Alpha on one one one decimal three five.")]
    [InlineData("The localizer is U.S.A. on 111.35.", "The localizer is Uniform Sierra Alpha on 111.35.")]
    [InlineData("ILS ident U-S-A.", "ILS ident Uniform Sierra Alpha.")]
    [InlineData("The I L S ident is USA.", "The I L S ident is Uniform Sierra Alpha.")]
    public void TheGuard_SpellsTheIdent_InASentenceAboutTheIls(string sentence, string expected)
        => Assert.Equal(expected, BriefingComposer.SpellIlsIdent(sentence, "USA"));

    [Theory]
    [InlineData("ILS Uniform Sierra Alpha on one one one decimal three five.")]   // already spelled
    [InlineData("We have a USA registered aircraft ahead.")]                      // no ILS in the sentence
    [InlineData("The ILS is usable to minimums.")]                                // lower case inside a word
    [InlineData("ILS frequency one one one decimal three five.")]
    public void TheGuard_LeavesOtherTextAlone(string sentence)
        => Assert.Equal(sentence, BriefingComposer.SpellIlsIdent(sentence, "USA"));

    [Fact]
    public void TheGuard_WithNoIdent_DoesNothing()
    {
        Assert.Equal("ILS USA.", BriefingComposer.SpellIlsIdent("ILS USA.", null));
        Assert.Equal("ILS USA.", BriefingComposer.SpellIlsIdent("ILS USA.", " "));
    }

    [Fact]
    public void AnIdentThatReadsIls_IsLeftToTheFactsAndThePrompt()
        => Assert.Equal(
            "ILS on one zero niner decimal five.",
            BriefingComposer.SpellIlsIdent("ILS on one zero niner decimal five.", "ILS"));
}
