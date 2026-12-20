using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Flight of 2026-12-19 (rc.20, finding E3): a pilot's own checklist line
/// "Duty Day … STARTED" did not have the word in its accepted phrases. The bare reply
/// "Started." was refused two runs in a row (voice.unmatched, reason not-an-answer) and only
/// "Duty day started" was taken. The words of the response column are an answer.</summary>
public sealed class ChecklistAnswerPhrasesRc21Tests
{
    /// <summary>The line of the flight: the response column says "started", the accepted
    /// phrases do not have the bare word.</summary>
    private static ChecklistItemDefinition DutyDay() => new()
    {
        Say = "Duty Day", ExpectedResponse = "started", AcceptedPhrases = ["duty day started", "in progress"],
    };

    [Theory]
    [InlineData("Started.")]           // voice.unmatched 22:04:37Z and 22:05:30Z
    [InlineData("started")]
    [InlineData("STARTED")]
    [InlineData("It is started.")]     // the word as a whole word, as each accepted phrase
    [InlineData("Duty day started")]   // accepted before
    [InlineData("In progress")]
    [InlineData("checked")]            // the universal answers stay
    public void TheShownResponse_IsAnAnswer(string heard)
        => Assert.True(SpokenChecklistEngine.IsAccepted(DutyDay(), heard));

    [Theory]
    [InlineData("restarted")]          // whole words only
    [InlineData("start")]
    [InlineData("Say that once more")]
    [InlineData("")]
    public void OtherWords_AreNotAnAnswer(string heard)
        => Assert.False(SpokenChecklistEngine.IsAccepted(DutyDay(), heard));

    [Fact]
    public void TheShownResponse_IsAddedOnce_AndTheLineIsNotChanged()
    {
        var item = DutyDay();

        Assert.Equal(["duty day started", "in progress", "started"], ChecklistAnswerPhrases.For(item));
        Assert.Equal(["duty day started", "in progress"], item.AcceptedPhrases);

        // Already among the accepted phrases (the shipped lines: "SET" with "set"): nothing added.
        var shipped = new ChecklistItemDefinition { Say = "Signs", ExpectedResponse = "OFF", AcceptedPhrases = ["off", "set"] };
        Assert.Same(shipped.AcceptedPhrases, ChecklistAnswerPhrases.For(shipped));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("---")]                // nothing to say
    public void ALineThatShowsNoWords_KeepsItsAcceptedPhrases(string? shown)
    {
        var item = new ChecklistItemDefinition { Say = "Parking Brake", ExpectedResponse = shown, AcceptedPhrases = ["set"] };

        Assert.Same(item.AcceptedPhrases, ChecklistAnswerPhrases.For(item));
    }

    /// <summary>There the response column is a pattern (a quantity, a configuration), not words to
    /// say, and the line has its own parser.</summary>
    [Theory]
    [InlineData("number")]
    [InlineData("flapConfig")]
    public void ANumberLine_AndAFlapLine_KeepTheirOwnParsing(string expects)
    {
        var item = new ChecklistItemDefinition
        {
            Say = "Fuel Quantity", ExpectedResponse = "AS SHOWN", AcceptedPhrases = ["balanced"], Expects = expects,
        };

        Assert.Same(item.AcceptedPhrases, ChecklistAnswerPhrases.For(item));
        Assert.False(SpokenChecklistEngine.IsAccepted(item, "as shown"));
    }

    /// <summary>The same words answer a line that the hold is parked on.</summary>
    [Fact]
    public void TheShownResponse_AnswersAHeldLineToo()
    {
        Assert.True(ChecklistStartResolver.IsHeldItemAnswer(DutyDay(), "started"));
        Assert.False(ChecklistStartResolver.IsHeldItemAnswer(DutyDay(), "we have not started the day at all yet"));
    }
}
