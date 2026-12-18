namespace ProsimCompanion.Speech.Recognition;

/// <summary>What <see cref="IdleCourtesyCore"/> made of one idle utterance.</summary>
public enum IdleCourtesyKind
{
    /// <summary>Not for this rule: route it as before.</summary>
    None,

    /// <summary>Courtesy or acknowledgement words right after the First Officer spoke.</summary>
    Courtesy,

    /// <summary>A one-word filler ("hmm") the voice detector was not sure was speech.</summary>
    Filler,
}

/// <summary>
/// The words a captain says back that need no answer (flights of 2026-12-15 and 2026-12-17):
/// "Thank you. Very informative." after a chat answer and "Acknowledged." after an advisory
/// got "Say again?", and a "Hmm." the voice detector gave 0.59 got "Didn't catch that".
/// Pure: the router asks it only for an idle utterance that matched no command, no value
/// parser and no open question, so it can not take a command — and its word list holds no
/// word a command or an answer is made of ("yes", "no", "set", "on", "off", "standby", …).
/// </summary>
public static class IdleCourtesyCore
{
    /// <summary>How long after the First Officer's last words these words are about them.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    /// <summary>Below this peak speech probability a one-word filler is not taken as speech
    /// to the First Officer (clear speech reads 0.99 to 1; the "Hmm." read 0.59).</summary>
    public const double FillerMaxPeakSpeechProb = 0.75;

    /// <summary>The longest courtesy: longer than this is a sentence, not a courtesy.</summary>
    public const int MaxWords = 6;

    private static readonly HashSet<string> CourtesyWords = new(StringComparer.Ordinal)
    {
        "thank", "thanks", "you", "very", "much", "so", "a", "lot", "many", "cheers", "ta",
        "informative", "helpful", "interesting", "useful", "appreciated", "appreciate", "it", "that",
        "good", "great", "nice", "lovely", "excellent", "perfect", "brilliant",
        "acknowledged", "acknowledge", "copied", "copy", "roger", "wilco", "understood", "noted",
        "okay", "ok", "alright", "got", "i", "see", "fair", "enough", "to", "know",
        "for", "the", "answer", "info", "information", "update", "captain", "mate", "indeed",
    };

    // At least one of these: "it that the" alone is not a courtesy.
    private static readonly HashSet<string> Anchors = new(StringComparer.Ordinal)
    {
        "thank", "thanks", "cheers", "ta", "informative", "helpful", "interesting", "useful", "appreciated",
        "appreciate", "acknowledged", "acknowledge", "copied", "copy", "roger", "wilco", "understood", "noted",
        "okay", "ok", "alright", "see", "know", "good", "great", "nice", "lovely", "excellent", "perfect", "brilliant",
    };

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "hmm", "hm", "hmmm", "mm", "mmm", "mhm", "um", "umm", "uh", "uhh", "er", "erm", "ah", "oh", "huh",
    };

    /// <summary>Decides for one idle utterance. <paramref name="normalized"/> is the heard
    /// text in <see cref="CommandMatcher.Normalize"/> form; <paramref name="peakSpeechProb"/>
    /// is null on an engine that does not give it (a filler is then not dropped).</summary>
    public static IdleCourtesyKind Decide(
        string normalized, double? peakSpeechProb, DateTimeOffset nowUtc, DateTimeOffset? lastFoSpokeUtc)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return IdleCourtesyKind.None;
        }

        if (words.Length == 1 && Fillers.Contains(words[0]))
        {
            return peakSpeechProb is { } peak && peak < FillerMaxPeakSpeechProb
                ? IdleCourtesyKind.Filler
                : IdleCourtesyKind.None;
        }

        if (words.Length > MaxWords || !words.All(CourtesyWords.Contains) || !words.Any(Anchors.Contains))
        {
            return IdleCourtesyKind.None;
        }

        return lastFoSpokeUtc is { } last && nowUtc >= last && nowUtc - last <= Window
            ? IdleCourtesyKind.Courtesy
            : IdleCourtesyKind.None;
    }
}
