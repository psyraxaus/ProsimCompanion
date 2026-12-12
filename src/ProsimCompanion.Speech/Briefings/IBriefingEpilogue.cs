namespace ProsimCompanion.Speech.Briefings;

/// <summary>
/// Fixed sentences a feature adds after a briefing (2026-12-13). They are said last and as
/// written: never given to the language model, never reworded, never number-checked against
/// the briefing's facts. A feature whose option is off returns nothing, and a briefing with
/// no lines is exactly the briefing without this hook.
/// </summary>
public interface IBriefingEpilogue
{
    /// <summary>The lines for this briefing, in order; empty when there is nothing to add.
    /// Must not throw and must not take long: the briefing waits for it.</summary>
    Task<IReadOnlyList<string>> LinesAsync(BriefingFacts facts, CancellationToken cancellationToken = default);
}
