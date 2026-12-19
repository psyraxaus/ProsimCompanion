using System.Text;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>The FO line a pilot utterance repeats.</summary>
/// <param name="Line">The FO's line as it was spoken.</param>
/// <param name="Similarity">0 to 1: how well the utterance fits a part of the line.</param>
/// <param name="Age">How long ago the line finished.</param>
public sealed record PilotEcho(string Line, double Similarity, TimeSpan Age);

/// <summary>
/// The pilot repeats the First Officer's last line (rc.20, CF; ESSA 2026-12-18: the FO said
/// "De-icing complete — packs on, ditching off.", the captain answered "Packs on, ditching
/// off", the recognizer wrote "Paxson Ditchingoff." and the FO said "Didn't catch that.").
/// An utterance that nothing took, and that sounds like a part of a line the FO finished
/// moments ago, is the captain's repeat: it is taken silently. Pure.
/// <para>The compare is on letters only, so "Paxson Ditchingoff" and "packs on, ditching
/// off" (17 and 18 letters, 3 edits apart) agree, and it looks for the utterance INSIDE the
/// line: a repeat of the last half of a line counts. This is not <see cref="SelfEchoGuard"/>:
/// that one drops the FO's own voice heard by the microphone, before routing, by words and
/// timing; this one runs after routing, on text no feature understood.</para>
/// </summary>
public static class PilotEchoRule
{
    /// <summary>How long after the FO's line a repeat is taken.</summary>
    public static TimeSpan Window { get; } = TimeSpan.FromSeconds(15);

    /// <summary>The least similarity (1 − edits ÷ letters of the utterance).</summary>
    public const double MinSimilarity = 0.75;

    /// <summary>Shorter utterances are never a repeat: "yes", "say again", "set it".</summary>
    public const int MinLetters = 10;

    /// <summary>The line of <paramref name="recent"/> that <paramref name="heard"/> repeats;
    /// null when none. Only lines that were played aloud and finished within
    /// <see cref="Window"/> before <paramref name="nowUtc"/> count.</summary>
    public static PilotEcho? Match(string? heard, IEnumerable<UtteranceView> recent, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(recent);
        var said = Letters(heard);
        if (said.Length < MinLetters)
        {
            return null;
        }

        PilotEcho? best = null;
        foreach (var line in recent)
        {
            var age = nowUtc - line.TimestampUtc;
            if (line.Outcome is not ("Spoken" or "Segment") || age < TimeSpan.Zero || age > Window)
            {
                continue;
            }

            var similarity = Similarity(said, Letters(line.Text));
            if (similarity >= MinSimilarity && (best is null || similarity > best.Similarity))
            {
                best = new PilotEcho(line.Text, similarity, age);
            }
        }

        return best;
    }

    /// <summary>How well <paramref name="said"/> fits its best place inside
    /// <paramref name="line"/> (both letters only): 1 − edits ÷ length of what was said.</summary>
    internal static double Similarity(string said, string line)
    {
        if (said.Length == 0 || line.Length == 0)
        {
            return 0;
        }

        // Edit distance of the utterance against every part of the line (Sellers 1980): the
        // first row is all zero, so a match may start anywhere in the line; the least value
        // of the last row is the distance to the best part.
        var previous = new int[line.Length + 1];
        var current = new int[line.Length + 1];
        for (var i = 1; i <= said.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= line.Length; j++)
            {
                var cost = said[i - 1] == line[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return Math.Max(0, 1.0 - ((double)previous.Min() / said.Length));
    }

    private static string Letters(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var letters = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                letters.Append(char.ToLowerInvariant(ch));
            }
        }

        return letters.ToString();
    }
}
