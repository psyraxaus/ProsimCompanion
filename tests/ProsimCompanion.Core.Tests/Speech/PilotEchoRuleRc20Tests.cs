using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Commit CF (rc.20; ESSA 2026-12-18 23:38:15Z): the FO said "De-icing complete —
/// packs on, ditching off.", the captain repeated the last half 9 s later, the recognizer
/// wrote "Paxson Ditchingoff." and the FO answered "Didn't catch that.".</summary>
public sealed class PilotEchoRuleRc20Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 23, 38, 24, TimeSpan.Zero);

    private static UtteranceView Line(string text, double secondsAgo, string outcome = "Spoken")
        => new(Now.AddSeconds(-secondsAgo), text, "Normal", "test", outcome);

    [Fact]
    public void TheFlight_PaxsonDitchingoff_IsTheRepeatOfTheDeiceLine()
    {
        var echo = PilotEchoRule.Match("Paxson Ditchingoff.", [Line("De-icing complete — packs on, ditching off.", 9)], Now);

        Assert.NotNull(echo);
        Assert.Equal("De-icing complete — packs on, ditching off.", echo!.Line);
        Assert.InRange(echo.Similarity, 0.8, 1.0);
        Assert.Equal(TimeSpan.FromSeconds(9), echo.Age);
    }

    [Theory]
    [InlineData("Packs on, ditching off.")]
    [InlineData("packs on ditching of")]
    [InlineData("De-icing complete, packs on, ditching off")]
    public void ACleanRepeat_Counts(string heard)
        => Assert.NotNull(PilotEchoRule.Match(heard, [Line("De-icing complete — packs on, ditching off.", 5)], Now));

    [Theory]
    [InlineData("Paxson Ditchingoff.", 16, "Spoken")]      // too late
    [InlineData("Paxson Ditchingoff.", 9, "Dropped")]      // the line was never played
    [InlineData("ditching", 3, "Spoken")]                  // too short to judge
    [InlineData("packs off please", 3, "Spoken")]          // other words
    [InlineData("request pushback", 3, "Spoken")]
    public void NotARepeat(string heard, double secondsAgo, string outcome)
        => Assert.Null(PilotEchoRule.Match(heard, [Line("De-icing complete — packs on, ditching off.", secondsAgo, outcome)], Now));

    [Fact]
    public void WithNoLines_OrNoText_IsNull()
    {
        Assert.Null(PilotEchoRule.Match("Paxson Ditchingoff.", [], Now));
        Assert.Null(PilotEchoRule.Match(null, [Line("Flaps one set.", 2)], Now));
    }

    [Fact]
    public void TheBestLineWins()
    {
        var echo = PilotEchoRule.Match(
            "packs on ditching off",
            [Line("Packs on, switching off.", 12), Line("De-icing complete — packs on, ditching off.", 4)],
            Now);

        Assert.Equal("De-icing complete — packs on, ditching off.", echo!.Line);
    }
}
