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
