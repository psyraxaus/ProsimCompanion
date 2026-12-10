namespace ProsimCompanion.Speech.Monitoring;

/// <summary>Takes the captain's answer to a flow advisory (EGLL→EFHK on rc.13, 2026-12-10:
/// nine seconds after "icing conditions" the captain said "No anti-ice." and heard "Repeat
/// please."). Implemented by <see cref="FlowMonitor"/>; the utterance router asks it before
/// anything else looks at a decline.</summary>
public interface IFlowAdvisoryDecline
{
    /// <summary>True when an advisory was spoken inside the answer window: it is now
    /// acknowledged ("Copied.") and stays quiet until its condition has cleared and come back.
    /// False when there is nothing to answer — the words go the ordinary way.</summary>
    bool TryAcknowledge(string heard);

    /// <summary>The advisory a decline would answer right now (spoken inside the answer
    /// window), or null. The router reads it before it takes any words as a decline: only
    /// that advisory's own subject may follow a "no" (2026-12-11).</summary>
    string? PendingAdvisory => null;
}

/// <summary>The words that decline or acknowledge an advisory. Pure.</summary>
public static class AdvisoryDecline
{
    /// <summary>How long after an advisory a decline is its answer.</summary>
    public static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(20);

    /// <summary>The most words a decline may have ("no anti ice today thanks").</summary>
    internal const int MaxWords = 5;

    private static readonly string[] Whole =
    [
        "no", "negative", "not required", "not needed", "disregard", "copied", "noted",
        "no thanks", "no thank you",
    ];

    // Longest first: "not required" before "no".
    private static readonly string[] Leading = ["not required", "not needed", "disregard", "negative", "no"];

    // Words that say nothing ("no anti ice today thanks", "not required for now").
    private static readonly string[] Courtesy = ["thank you", "thanks", "for now", "today", "required", "needed"];

    // "negative on the anti ice": only between the refusal and the subject.
    private static readonly string[] Fillers = ["on the", "for the", "the"];

    /// <summary>True when the (normalized) utterance answers the advisory
    /// <paramref name="advisoryId"/>: one of the whole-utterance words ("negative", "not
    /// required", "copied", "noted", "no thanks"), or a refusal followed by nothing but that
    /// advisory's own subject and courtesy words ("no anti ice", "no anti ice today thanks").
    /// Anything else after the refusal is not an answer — "negative, gear down" and "no, go
    /// around" within the window were taken as one and never ran (found in review,
    /// 2026-12-11; the icing advisory of 2026-12-10 came a minute before minimums).</summary>
    public static bool IsDecline(string normalized, string? advisoryId)
        => Rest(normalized, advisoryId) is not null;

    /// <summary>The words after the leading refusal when the utterance is a decline of the
    /// advisory ("" for a whole-utterance word); null when it is not a decline. The router
    /// runs a non-empty rest through its command matching before it takes the decline.</summary>
    public static string? Rest(string normalized, string? advisoryId)
    {
        ArgumentNullException.ThrowIfNull(normalized);

        var text = normalized.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (Whole.Contains(text, StringComparer.Ordinal))
        {
            return "";
        }

        if (text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > MaxWords
            || Leading.FirstOrDefault(word => text.StartsWith(word + " ", StringComparison.Ordinal)) is not { } refusal)
        {
            return null;
        }

        var rest = text[refusal.Length..].Trim();
        var remaining = rest;
        if (Fillers.FirstOrDefault(f => remaining.StartsWith(f + " ", StringComparison.Ordinal)) is { } filler)
        {
            remaining = remaining[filler.Length..].Trim();
        }

        // Longest phrase first at every step, so "engine anti ice" is not left with "engine".
        var allowed = FlowMonitor.DeclineSubjects(advisoryId).Concat(Courtesy)
            .OrderByDescending(phrase => phrase.Length)
            .ToList();
        while (remaining.Length > 0)
        {
            var phrase = allowed.FirstOrDefault(p =>
                remaining.Equals(p, StringComparison.Ordinal) || remaining.StartsWith(p + " ", StringComparison.Ordinal));
            if (phrase is null)
            {
                return null;
            }

            remaining = remaining[phrase.Length..].Trim();
        }

        return rest;
    }
}
