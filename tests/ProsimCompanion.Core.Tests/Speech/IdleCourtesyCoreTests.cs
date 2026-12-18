using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit BL (2026-12-19): courtesy words after the First Officer spoke, and a doubtful
/// one-word filler. 2026-12-17 04:54:04Z "Thank you. Very informative." after a chat answer,
/// 2026-12-15 03:27:52Z "Acknowledged." 7 s after the icing advisory and 02:43:49Z "Hmm."
/// (peakSpeechProb 0.593) were each answered with a did-not-catch line.
/// </summary>
public sealed class IdleCourtesyCoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 4, 54, 4, TimeSpan.Zero);

    private static IdleCourtesyKind Decide(string heard, double? peak = 1.0, double? secondsSinceFo = 7)
        => IdleCourtesyCore.Decide(
            CommandMatcher.Normalize(heard), peak, Now,
            secondsSinceFo is { } s ? Now - TimeSpan.FromSeconds(s) : null);

    [Theory]
    [InlineData("Thank you. Very informative.")]
    [InlineData("Acknowledged.")]
    [InlineData("Okay, thanks.")]
    [InlineData("Roger that.")]
    [InlineData("Copied, thank you.")]
    [InlineData("Good to know.")]
    [InlineData("Understood, Captain.")]
    public void CourtesyWords_AfterTheFoSpoke_AreCourtesy(string heard)
        => Assert.Equal(IdleCourtesyKind.Courtesy, Decide(heard));

    [Theory]
    [InlineData("Thank you, gear up.")]
    [InlineData("Acknowledged, flaps one.")]
    [InlineData("Okay, set heading three two zero.")]
    [InlineData("Roger, start the checklist.")]
    [InlineData("Thanks, standby.")]
    [InlineData("Yes.")]
    [InlineData("No, thank you.")]
    [InlineData("Affirm.")]
    [InlineData("Okay go ahead.")]
    [InlineData("Copy, tune ground.")]
    [InlineData("Thank you, continue.")]
    [InlineData("It that the.")]
    [InlineData("Thank you very much for that very informative answer indeed.")]
    public void AnythingWithACommandOrAnswerWord_OrTooLong_IsNotCourtesy(string heard)
        => Assert.Equal(IdleCourtesyKind.None, Decide(heard));

    [Theory]
    [InlineData(31.0)]
    [InlineData(null)]
    public void CourtesyWords_WithNothingRecent_AreNotForThisRule(double? secondsSinceFo)
        => Assert.Equal(IdleCourtesyKind.None, Decide("Acknowledged.", secondsSinceFo: secondsSinceFo));

    [Fact]
    public void CourtesyWords_AtTheEndOfTheWindow_AreCourtesy()
        => Assert.Equal(IdleCourtesyKind.Courtesy, Decide("Acknowledged.", secondsSinceFo: 30));

    [Theory]
    [InlineData("Hmm.", 0.593, IdleCourtesyKind.Filler)]
    [InlineData("Uh.", 0.4, IdleCourtesyKind.Filler)]
    [InlineData("Hmm.", 0.75, IdleCourtesyKind.None)]   // clear speech: as before
    [InlineData("Hmm.", 1.0, IdleCourtesyKind.None)]
    [InlineData("Hmm.", null, IdleCourtesyKind.None)]   // an engine with no detector: as before
    [InlineData("Hmm, gear up.", 0.5, IdleCourtesyKind.None)]
    [InlineData("Stop.", 0.5, IdleCourtesyKind.None)]   // a doubtful command word is never dropped here
    public void AOneWordFiller_IsDroppedOnlyWhenTheDetectorDoubtedIt(string heard, double? peak, IdleCourtesyKind expected)
        => Assert.Equal(expected, Decide(heard, peak, secondsSinceFo: null));
}
