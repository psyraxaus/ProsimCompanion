using ProsimCompanion.Speech.Immersion;
using ProsimCompanion.Speech.Questions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The "say you're not sure" line goes on the three prompts that answer from the
/// model's general knowledge, and on none of the grounded ones (lab test 2026-12-05).</summary>
public class FoPromptHedgeTests
{
    private const string Persona = "PERSONA ";

    [Fact]
    public void ChatSystemPrompt_HasTheHedge()
        => AssertHedgeSitsCleanly(FoQuestionCore.ChatSystemPrompt(Persona));

    [Fact]
    public void PlaceSystemPrompt_WithoutSource_HasTheHedge()
        => AssertHedgeSitsCleanly(FoQuestionCore.PlaceSystemPrompt(Persona, hasSource: false));

    [Fact]
    public void PlaceSystemPrompt_WithSource_HasNoHedge()
        => Assert.DoesNotContain(FoQuestionCore.HedgeInstruction.Trim(), FoQuestionCore.PlaceSystemPrompt(Persona, hasSource: true), StringComparison.Ordinal);

    [Fact]
    public void RegionFactSystemPrompt_HasTheHedge()
        => AssertHedgeSitsCleanly(RegionFactCore.SystemPrompt(Persona));

    [Fact]
    public void StrictSystemPrompt_HasNoHedge()
        => Assert.DoesNotContain(FoQuestionCore.HedgeInstruction.Trim(), FoQuestionCore.SystemPrompt(Persona), StringComparison.Ordinal);

    /// <summary>The sourced place answer has the strict rule (live test 2026-12-05: the model
    /// added a name origin, an attribution and rankings to a Wikipedia summary) and says
    /// numbers as words; the answer with no source has neither.</summary>
    [Fact]
    public void PlaceSystemPrompt_WithSource_HasTheStrictSourceRule_WithoutSource_HasNot()
    {
        var sourced = FoQuestionCore.PlaceSystemPrompt(Persona, hasSource: true);

        Assert.Contains(
            "Use ONLY the SOURCE text for facts: every name, number, date and claim you say must be stated in the SOURCE. "
            + "Do not add explanations, comparisons, rankings, name origins or anything about what we can see. "
            + "If it has nothing interesting, say one sentence about the place from the source. "
            + "Say numbers as words. ",
            sourced, StringComparison.Ordinal);
        Assert.DoesNotContain("general knowledge", sourced, StringComparison.Ordinal);
        Assert.DoesNotContain("  ", sourced, StringComparison.Ordinal);

        var unsourced = FoQuestionCore.PlaceSystemPrompt(Persona, hasSource: false);
        Assert.DoesNotContain("SOURCE text", unsourced, StringComparison.Ordinal);
        Assert.DoesNotContain("Say numbers as words", unsourced, StringComparison.Ordinal);
        Assert.DoesNotContain("  ", unsourced, StringComparison.Ordinal);
    }

    /// <summary>The strict path: a runway's side letter is a word ("right"), and the NATO rule
    /// is still there for ATIS letters ("information Bravo").</summary>
    [Fact]
    public void StrictSystemPrompt_SaysRunwayLettersAsWords_AndKeepsTheNatoRule()
    {
        var prompt = FoQuestionCore.SystemPrompt(Persona);

        Assert.Contains("Say runway letters as words: L is 'left', R is 'right', C is 'center'; use the 'say:' form given in the facts. ", prompt, StringComparison.Ordinal);
        Assert.Contains("Spell single letters as NATO words ('information Bravo'). ", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("  ", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void HedgeInstruction_EndsWithFullStopAndSpace()
        => Assert.EndsWith(". ", FoQuestionCore.HedgeInstruction, StringComparison.Ordinal);

    /// <summary>The hedge is there once, the sentence before it ends with ". ", a new sentence
    /// starts right after it, and the insertion left no doubled space anywhere.</summary>
    private static void AssertHedgeSitsCleanly(string prompt)
    {
        var at = prompt.IndexOf(FoQuestionCore.HedgeInstruction, StringComparison.Ordinal);
        Assert.True(at > 0, "the hedge sentence is missing");
        Assert.Equal(at, prompt.LastIndexOf(FoQuestionCore.HedgeInstruction, StringComparison.Ordinal));
        Assert.EndsWith(". ", prompt[..at], StringComparison.Ordinal);

        var after = prompt[(at + FoQuestionCore.HedgeInstruction.Length)..];
        Assert.True(after.Length > 0 && char.IsUpper(after[0]), "no sentence starts right after the hedge");
        Assert.DoesNotContain("  ", prompt, StringComparison.Ordinal);
    }
}
