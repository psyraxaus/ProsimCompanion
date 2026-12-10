using ProsimCompanion.Speech.Llm;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The strict check of the short-line styling path (2026-12-10: "ISA minus 13" must
/// not come back as "minus 10" - two digits, which <see cref="NumberVerifier.Check"/> skips).</summary>
public sealed class NumberVerifierCheckEveryTests
{
    private const string Minus13 = "ISA minus 13 today — colder than standard.";

    [Fact]
    public void AChangedTwoDigitNumber_Fails()
    {
        var check = NumberVerifier.CheckEvery("It's ISA minus 10 today, colder than standard.", Minus13);

        Assert.False(check.Ok);
        Assert.Equal(["10", "missing 13"], check.Offending);
    }

    [Fact]
    public void ANumberWrittenAsWords_Fails()
    {
        var check = NumberVerifier.CheckEvery("It's ISA minus thirteen today, colder than standard.", Minus13);

        Assert.False(check.Ok);
        Assert.Equal(["missing 13"], check.Offending);
    }

    [Fact]
    public void EveryNumberKept_Passes()
        => Assert.True(NumberVerifier.CheckEvery(
            "We're 2 tonnes over at 5400 kilos, QNH 1013.5.", "Fuel 5400 kilos, 2 tonnes above plan. QNH 1013.5.").Ok);

    [Fact]
    public void AnExtraNumber_Fails()
    {
        var check = NumberVerifier.CheckEvery("ISA minus 13 today, about 5 degrees colder than yesterday.", Minus13);

        Assert.False(check.Ok);
        Assert.Equal(["5"], check.Offending);
    }

    [Fact]
    public void ADroppedNumber_Fails()
        => Assert.False(NumberVerifier.CheckEvery("It's colder than standard today.", Minus13).Ok);

    [Fact]
    public void AThousandsSeparator_IsOneNumberOnBothSides()
    {
        Assert.True(NumberVerifier.CheckEvery("Passing 10000 feet.", "Passing 10,000 feet.").Ok);
        Assert.True(NumberVerifier.CheckEvery("Passing 10,000 feet.", "Passing 10000 feet.").Ok);
    }

    [Fact]
    public void ATextWithNoNumbers_PassesWhenTheStyledLineHasNone()
    {
        Assert.True(NumberVerifier.CheckEvery("Icing about. Think about engine anti-ice.", "Icing conditions. Consider engine anti-ice.").Ok);
        Assert.False(NumberVerifier.CheckEvery("Icing about, minus 2 outside.", "Icing conditions. Consider engine anti-ice.").Ok);
    }

    [Fact]
    public void TheBriefingGuard_StillSkipsSmallNumbers()
        // Check and its callers are unchanged: runway numbers and flap settings pass there.
        => Assert.True(NumberVerifier.Check("Runway 15, flaps 2.", []).Ok);
}
