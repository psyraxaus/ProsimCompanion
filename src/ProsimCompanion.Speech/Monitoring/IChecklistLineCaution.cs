namespace ProsimCompanion.Speech.Monitoring;

/// <summary>
/// What the flow monitor knows that a spoken checklist line should not pass over (EFHK
/// 2026-12-11 on rc.15: After Start "Anti Ice - as required" was accepted in snow at -1 C with
/// both engine anti-ice switches off, and nobody said so until 3,070 ft). Implemented by
/// <see cref="FlowMonitor"/>; the checklist engine asks it after an accepted answer. Without
/// an implementation (tests, the monitor absent) every line behaves as before.
/// </summary>
public interface IChecklistLineCaution
{
    /// <summary>The line to say in place of the confirm callout for an answered line of
    /// <paramref name="system"/> (the checklist item's <c>system</c> tag), or null - the
    /// usual case - when there is nothing to say.</summary>
    string? CautionFor(string? system);

    /// <summary>A spoken checklist started. The line-up checklist is one of the two moments
    /// the icing reminder may come (the other is ATC's line-up or takeoff clearance).</summary>
    void ChecklistStarted(string checklistName);
}
