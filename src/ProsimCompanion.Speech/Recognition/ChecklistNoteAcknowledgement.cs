namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// A short acknowledgement of the tech-log note on a checklist line (LGTS 2026-12-12 on rc.16:
/// after "Gear Pins and Covers - note, open tech log item: Hydraulic weep, left main landing
/// gear strut." the captain said "Noted." and then "Okay."; both got "Didn't catch that.").
/// Such a word acknowledges the NOTE: the FO says the line's challenge again ("Gear pins and
/// covers?") and goes on waiting. It never completes the line. Strict allow-list on the whole
/// utterance (the rule of <see cref="Monitoring.AdvisoryDecline"/>), so "okay, removed" or
/// "roger, set" is still an answer for the line to judge. Pure.
/// </summary>
public static class ChecklistNoteAcknowledgement
{
    private static readonly string[] Forms =
    [
        "noted", "okay", "ok", "copy", "copied", "copy that", "roger", "roger that", "understood",
        "okay noted", "ok noted", "noted thanks", "noted thank you", "okay thanks", "ok thanks", "okay thank you",
        "copy thanks", "roger thanks", "understood thanks",
    ];

    /// <summary>True when the whole utterance (in <see cref="CommandMatcher.Normalize"/> form)
    /// is one of the acknowledgement forms.</summary>
    public static bool IsAcknowledgement(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        return Array.IndexOf(Forms, normalized.Trim()) >= 0;
    }
}
