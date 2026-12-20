using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Checklists;

/// <summary>
/// The pilot replies a spoken checklist line takes: its accepted phrases, and the response
/// the line itself shows (flight of 2026-12-19: a pilot's own line "Duty Day … STARTED" did
/// not have the word in its accepted phrases, the bare reply "Started." was refused two runs
/// in a row and the checklist was cancelled each time).
/// <para>The rule is the engine's, not the shipped JSON's - a pilot's own checklist files are
/// kept across updates (the reasoning of <see cref="ChecklistValueAnswer"/>). The response
/// column is what the First Officer expects to hear, so the words of that column are an
/// answer. Lines that expect a number or a flap configuration keep their own parsing: there
/// the column is a pattern, not words to say. The verify condition of a line (when it has
/// one) still cross-checks the aircraft.</para>
/// </summary>
public static class ChecklistAnswerPhrases
{
    /// <summary>The accepted phrases of the line, with its response column added when that
    /// column is words to say and is not among them yet. Never null; the line is not changed.</summary>
    public static IReadOnlyList<string> For(ChecklistItemDefinition item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Expects.Equals("number", StringComparison.OrdinalIgnoreCase)
            || item.Expects.Equals("flapConfig", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(item.ExpectedResponse))
        {
            return item.AcceptedPhrases;
        }

        var shown = CommandMatcher.Normalize(item.ExpectedResponse);
        if (shown.Length == 0
            || item.AcceptedPhrases.Any(phrase => CommandMatcher.Normalize(phrase).Equals(shown, StringComparison.Ordinal)))
        {
            return item.AcceptedPhrases;
        }

        return [.. item.AcceptedPhrases, item.ExpectedResponse.Trim()];
    }
}
