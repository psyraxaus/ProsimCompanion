using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// Which checklist a spoken name means, and what the words around a held checklist mean
/// (EGLL→EFHK on rc.13, 2026-12-10). Three things went wrong on that flight: "Continue
/// checklist." on a held Lineup checklist got "did you mean Landing checklist?", "lineup
/// checklist" then restarted the held checklist from its first line, and after landing "taxi
/// checklist" ran the departure Taxi checklist. Pure.
/// </summary>
public static class ChecklistStartResolver
{
    private const string Taxi = "Taxi";
    private const string TaxiIn = "Taxi In";

    /// <summary>The checklist the (snapped) start phrase names, or null when it is no start
    /// phrase. <paramref name="heard"/> is what the pilot really said, when it differs from the
    /// snapped phrase.</summary>
    public static ChecklistDefinition? Resolve(
        IReadOnlyList<ChecklistDefinition> definitions, string phrase, string? heard, FlightPhase? phase)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(phrase);

        var normalized = CommandMatcher.Normalize(phrase);
        if (normalized.Length == 0)
        {
            return null;
        }

        var match = definitions.FirstOrDefault(definition => UtteranceRouter.StartPhrases(definition)
            .Any(p => CommandMatcher.Normalize(p).Equals(normalized, StringComparison.Ordinal)));
        if (match is null)
        {
            return null;
        }

        var name = PhaseAwareName(match.Checklist, heard is null ? normalized : CommandMatcher.Normalize(heard), phase, out var strict);
        if (name.Equals(match.Checklist, StringComparison.OrdinalIgnoreCase))
        {
            return match;
        }

        var other = definitions.FirstOrDefault(d => d.Checklist.Equals(name, StringComparison.OrdinalIgnoreCase));
        return other ?? (strict ? null : match);
    }

    /// <summary>The name the pilot means in this phase. After landing (rollout, taxi in,
    /// shutdown) "taxi checklist" is the Taxi In checklist. A pilot who said "taxi in" never
    /// means the departure Taxi checklist, whatever the snapper made of it —
    /// <paramref name="strict"/> then says: no Taxi In checklist, no start at all.</summary>
    internal static string PhaseAwareName(string name, string normalizedHeard, FlightPhase? phase, out bool strict)
    {
        strict = false;
        if (!name.Equals(Taxi, StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        if ($" {normalizedHeard} ".Contains(" taxi in ", StringComparison.Ordinal))
        {
            strict = true;
            return TaxiIn;
        }

        return phase is FlightPhase.LandingRollout or FlightPhase.TaxiIn or FlightPhase.Shutdown ? TaxiIn : name;
    }

    /// <summary>True when the words ask to go on with the checklist in any form that names it:
    /// "continue the checklist please", "resume my checklist". With a checklist on hold such
    /// words are the resume word — never a "did you mean … checklist?" about another one.</summary>
    public static bool WantsResume(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);

        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Contains("checklist")
            && (words.Contains("resume") || words.Contains("continue"))
            && !words.Contains("cancel")
            && !words.Contains("restart");
    }

    /// <summary>The most words an answer to a held line may have. The hold exists so that
    /// cockpit talk does not move the checklist; a short "strobe on" is an answer, a sentence
    /// that happens to contain "on" is not.</summary>
    internal const int HeldAnswerMaxWords = 4;

    /// <summary>True when the words are an answer to the line the hold is parked on: one of the
    /// line's accepted phrases, alone or in a short utterance ("on", "strobe on").</summary>
    public static bool IsHeldItemAnswer(ChecklistItemDefinition item, string normalized)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(normalized);

        var text = normalized.Trim();
        if (text.Length == 0 || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > HeldAnswerMaxWords)
        {
            return false;
        }

        return Checklists.ChecklistAnswerPhrases.For(item).Any(phrase =>
        {
            var accepted = CommandMatcher.Normalize(phrase);
            return accepted.Length > 0
                && (text.Equals(accepted, StringComparison.Ordinal)
                    || $" {text} ".Contains($" {accepted} ", StringComparison.Ordinal));
        });
    }
}
