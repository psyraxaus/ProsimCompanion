using ProsimCompanion.Core.Aircraft.Acars;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Questions;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>rc.22, commit EE: the small findings of the flight of 2026-12-22 that are pure
/// rules - the delay against a flight plan of another date (E9), the place a chat question
/// names (E10), the engine-start calls as replies, and the thanks with a comment.</summary>
public sealed class FlightFindingsEeRc22Tests
{
    // ---- E9: off blocks 05:10:43Z on the 22nd, the flight plan said 05:20Z on the 21st ----

    private static readonly DateTimeOffset PlannedOut = new(2026, 12, 21, 5, 20, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ActualOut = new(2026, 12, 22, 5, 10, 43, TimeSpan.Zero);

    [Fact]
    public void TheDelayOfTheFlight_IsNineMinutesEarly_NotADayLate()
    {
        // Before the fix: 1431 minutes.
        Assert.Equal(-9, MovementMessageComposer.DelayMinutes(PlannedOut, ActualOut));
        Assert.True(MovementMessageComposer.OnTime(MovementMessageComposer.DelayMinutes(PlannedOut, ActualOut), 15));

        var (scheduled, shiftDays) = MovementMessageComposer.OnTheDayOf(PlannedOut, ActualOut);
        Assert.Equal(PlannedOut.AddDays(1), scheduled);
        Assert.Equal(1, shiftDays);
    }

    [Theory]
    [InlineData(0, 22, 22, 0)]          // the same day: as before
    [InlineData(0, -3, -3, 0)]
    [InlineData(0, 11 * 60, 660, 0)]    // 11 h late is a real delay
    [InlineData(0, 12 * 60, 720, 0)]    // the limit itself is still the same day
    [InlineData(1, 25, 25, 1)]          // the plan is of the day before
    [InlineData(-1, 25, 25, -1)]        // the plan is of the day after
    [InlineData(3, -40, -40, 3)]        // a plan of three days before
    [InlineData(0, 12 * 60 + 1, -719, 1)] // beyond the limit: the nearest day
    public void TheScheduleIsTakenOnTheDayOfTheActualTime(int daysApart, int minutes, int expectedDelay, int expectedShift)
    {
        var actual = PlannedOut.AddDays(daysApart).AddMinutes(minutes);

        Assert.Equal(expectedDelay, MovementMessageComposer.DelayMinutes(PlannedOut, actual));
        Assert.Equal(expectedShift, MovementMessageComposer.OnTheDayOf(PlannedOut, actual).ShiftDays);
    }

    // ---- E10: "What can you tell me about Oslo in Norway, please?" was about Norway ----

    private static readonly FoQuestionCore.ChatPlace[] Places =
    [
        new("Oslo", "Oslo", "Norway"),
        new("Lillestrom", "Lillestrom", "Norway"),
        new("Oslofjord", "Oslofjord", null, FoQuestionCore.ChatPlaceKind.Area),
        new("Norway", "Norway", null, FoQuestionCore.ChatPlaceKind.Country),
    ];

    [Theory]
    [InlineData("What can you tell me about Oslo in Norway, please?", "Oslo")]
    [InlineData("Norway - what is Oslo known for?", "Oslo")]
    [InlineData("Is the Oslofjord in Norway deep?", "Oslofjord")]
    [InlineData("Tell me about Oslo and the Oslofjord.", "Oslo")]
    [InlineData("What can you tell me about Norway?", "Norway")]
    [InlineData("What can you tell me about Sweden?", null)]
    public void AQuestionWithMorePlaces_IsAboutTheMostSpecific(string question, string? expected)
    {
        Assert.Equal(expected, FoQuestionCore.NamedChatPlace(question, Places)?.Name);
    }

    [Fact]
    public void ANameInsideALongerName_DoesNotCount_AlsoWhenItIsMoreSpecific()
    {
        // The town "Test" must not take a question about the area "Test Hills".
        FoQuestionCore.ChatPlace[] places =
        [
            new("Test", "Test", "Testland"),
            new("Test Hills", "Test Hills", null, FoQuestionCore.ChatPlaceKind.Area),
            new("Testville", "Testville", "Testland"),
            new("New Testville", "New Testville", "Testland"),
        ];

        Assert.Equal("Test Hills", FoQuestionCore.NamedChatPlace("what are the test hills known for", places)?.Name);
        Assert.Equal("New Testville", FoQuestionCore.NamedChatPlace("any facts about new testville", places)?.Name);
        Assert.Equal("Testville", FoQuestionCore.NamedChatPlace("any facts about testville", places)?.Name);
    }

    // ---- the engine-start calls answer the pilot's start: a reply, not an advisory ----

    [Theory]
    [InlineData("engineStart.starting")]
    [InlineData("engineStart.stabilized")]
    [InlineData("engineStart.avail")]
    public void AnEngineStartCall_IsAReply_ForTheRuleWaitForAtc(string tag)
    {
        // The flight: engineStart.avail was "ownInitiative" and waited 2.7 s for ATC.
        Assert.Equal(SpeechLineKind.Reply, SpeechLineKinds.Of(new SpeechRequest("Engine one stabilized.", Tag: tag)));
    }

    [Fact]
    public void AnAdvisory_IsStillOwnInitiative()
    {
        Assert.Equal(SpeechLineKind.OwnInitiative, SpeechLineKinds.Of(new SpeechRequest("Ten minutes to top of descent.", Tag: "advisory")));
        Assert.Equal(SpeechLineKind.OwnInitiative, SpeechLineKinds.Of(new SpeechRequest("x", Tag: "engine.other")));
    }

    // ---- "Thank you. That is interesting." got "Didn't catch that." ----

    [Theory]
    [InlineData("Thank you. That is interesting.")]
    [InlineData("Thanks, that's interesting.")]
    [InlineData("Thank you, Captain. Good to know.")]
    [InlineData("Thanks very much, very interesting!")]
    [InlineData("Cheers, that helps.")]
    [InlineData("Thank you, I didn't know that.")]
    public void ThanksWithAComment_IsACourtesy(string heard)
    {
        Assert.True(CourtesyWords.IsOnlyCourtesy(CommandMatcher.Normalize(heard)));
    }

    [Theory]
    [InlineData("Thanks, gear down.")]
    [InlineData("Thank you, flaps one.")]
    [InlineData("Thank you. That is interesting, gear down.")]
    [InlineData("Thanks, that is the wrong frequency.")]
    [InlineData("That is interesting.")]            // no thanks: not this rule
    [InlineData("Thank you for flying with us.")]
    [InlineData("Gear down, thanks.")]
    public void ThanksWithAnythingElse_IsNotACourtesy(string heard)
    {
        Assert.False(CourtesyWords.IsOnlyCourtesy(CommandMatcher.Normalize(heard)));
    }

    [Theory]
    [InlineData("thanks gear down", "gear down")]
    [InlineData("thank you very much flaps one", "flaps one")]
    [InlineData("thanks for the briefing any questions", "for the briefing any questions")] // tried after the whole text only
    [InlineData("thank you", null)]
    [InlineData("thank you very much", null)]
    [InlineData("gear down thanks", null)]
    [InlineData("thanksgiving checklist", null)] // whole words only
    public void TheWordsAfterAThanksAtTheStart(string normalized, string? expected)
    {
        Assert.Equal(expected, CourtesyWords.AfterLeadingThanks(normalized));
    }

    [Fact]
    public void TheThanksOfTheFlight_GetsTheReply_WithTheSwitchOn_AndIsSilent_WithItOff()
    {
        var now = new DateTimeOffset(2026, 12, 22, 0, 41, 5, TimeSpan.Zero);
        var foSpoke = now.AddSeconds(-6); // the answer ended 6 s before
        var heard = CommandMatcher.Normalize("Thank you. That is interesting.");

        Assert.Equal(CourtesyDecision.Reply, CourtesyReplyCore.Decide(heard, enabled: true, 0.95, now, foSpoke, sterile: false).Decision);
        Assert.Equal(CourtesyDecision.Absorb, CourtesyReplyCore.Decide(heard, enabled: false, 0.95, now, foSpoke, sterile: false).Decision);
        Assert.Equal(CourtesyDecision.NotCourtesy, CourtesyReplyCore.Decide(
            CommandMatcher.Normalize("Thanks, gear down."), enabled: true, 0.95, now, foSpoke, sterile: false).Decision);
    }
}
