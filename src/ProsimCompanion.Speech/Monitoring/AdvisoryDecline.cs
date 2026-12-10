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

    private static readonly string[] Leading = ["no", "negative", "not required", "not needed", "disregard"];

    /// <summary>True for "no anti ice", "negative", "not required", "disregard", "copied",
    /// "noted" — the whole (normalized) utterance, or a short one that starts with a refusal.</summary>
    public static bool IsDecline(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);

        var text = normalized.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (Whole.Contains(text, StringComparer.Ordinal))
        {
            return true;
        }

        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= MaxWords
            && Leading.Any(word => text.StartsWith(word + " ", StringComparison.Ordinal));
    }
}
