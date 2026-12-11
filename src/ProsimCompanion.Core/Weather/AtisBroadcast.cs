using System.Globalization;
using System.Text.RegularExpressions;

namespace ProsimCompanion.Core.Weather;

/// <summary>One ATIS change heard on the frequency.</summary>
/// <param name="Icao">The station the broadcast was taken for.</param>
/// <param name="From">The letter held for that station when the broadcast came; null when none.</param>
/// <param name="To">The new letter ("K").</param>
/// <param name="QnhHpa">The QNH the broadcast gave; null when it gave none.</param>
/// <param name="AtUtc">When the line was seen.</param>
public sealed record AtisBroadcastNote(string Icao, string? From, string To, int? QnhHpa, DateTimeOffset AtUtc);

/// <summary>
/// Reads ATC's "information Kilo is now current. QNH 991." (EFHK 2026-12-11: SayIntentions
/// broadcast Kilo at 02:25:09Z and Lima at 02:55:29Z; the board, the FO and the check-in kept
/// the old letter for four minutes each, until the interval refresh). Pure.
/// </summary>
public static partial class AtisBroadcastParser
{
    [GeneratedRegex(@"\binformation\s+(?<letter>[A-Za-z]+)\s+is\s+(?:now\s+)?current\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NowCurrent();

    [GeneratedRegex(@"\bQNH\s+(?<qnh>\d{3,4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Qnh();

    /// <summary>True when <paramref name="atcText"/> announces a new ATIS letter. The letter
    /// comes back as one capital ("K") from the NATO word or a single letter; the QNH only
    /// when it is a plausible hectopascal value (900 to 1100).</summary>
    public static bool TryParse(string? atcText, out string letter, out int? qnhHpa)
    {
        letter = "";
        qnhHpa = null;
        if (string.IsNullOrWhiteSpace(atcText) || NowCurrent().Match(atcText) is not { Success: true } match)
        {
            return false;
        }

        var word = match.Groups["letter"].Value;
        if (Speech.NatoPhonetics.TryParseWord(word, out var parsed))
        {
            letter = parsed.ToString();
        }
        else if (word.Length == 1 && char.IsAsciiLetter(word[0]))
        {
            letter = word.ToUpperInvariant();
        }
        else
        {
            return false;
        }

        if (Qnh().Match(atcText) is { Success: true } qnh
            && int.TryParse(qnh.Groups["qnh"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value is >= 900 and <= 1100)
        {
            qnhHpa = value;
        }

        return true;
    }
}

/// <summary>
/// The ATIS letters heard on the frequency that the weather cache does not carry yet, one per
/// station. <see cref="CompositeWxProvider"/> lays them over every observation it returns, so
/// the board, the briefings, the FO's answers and the check-in all read the new letter at
/// once. A broadcast letter wins while the cache still carries the letter it replaced (or
/// none); the moment the cache carries anything else — the new letter, or a later one — the
/// cache is the newer source and the note is dropped. Thread-safe.
/// </summary>
public sealed class AtisBroadcastStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AtisBroadcastNote> _notes = new(StringComparer.OrdinalIgnoreCase);
    // Per station: every letter the standing note has replaced — what the cache may still carry.
    private readonly Dictionary<string, HashSet<string>> _replaced = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes a broadcast for <paramref name="icao"/>. Returns the change, or null
    /// when the letter is the one already held (the cache has it, or the same broadcast was
    /// repeated) or the station is unknown.</summary>
    /// <param name="heldLetter">The letter the app shows for the station right now.</param>
    public AtisBroadcastNote? Note(string? icao, string letter, int? qnhHpa, string? heldLetter, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(letter);
        if (string.IsNullOrWhiteSpace(icao) || letter.Length == 0)
        {
            return null;
        }

        var station = icao.Trim().ToUpperInvariant();
        var to = letter.Trim().ToUpperInvariant();
        lock (_gate)
        {
            var held = string.IsNullOrWhiteSpace(heldLetter) ? null : heldLetter.Trim().ToUpperInvariant();
            _notes.TryGetValue(station, out var standing);
            if (string.Equals(standing?.To ?? held, to, StringComparison.Ordinal))
            {
                return null;
            }

            // A second change before the cache caught up with the first: the cache may carry
            // either of the letters replaced so far.
            var replaced = new HashSet<string>(StringComparer.Ordinal);
            if (standing is not null && _replaced.TryGetValue(station, out var earlier))
            {
                replaced.UnionWith(earlier);
                replaced.Add(standing.To);
            }

            if (held is not null)
            {
                replaced.Add(held);
            }

            var note = new AtisBroadcastNote(station, standing?.To ?? held, to, qnhHpa, nowUtc);
            _notes[station] = note;
            _replaced[station] = replaced;
            return note;
        }
    }

    /// <summary>The standing note for a station, or null.</summary>
    public AtisBroadcastNote? For(string? icao)
    {
        if (string.IsNullOrWhiteSpace(icao))
        {
            return null;
        }

        lock (_gate)
        {
            return _notes.TryGetValue(icao.Trim(), out var note) ? note : null;
        }
    }

    /// <summary>Lays the standing note for <paramref name="icao"/> over <paramref name="facts"/>
    /// (whose letter is the cache's): the broadcast's letter, and its QNH when it gave one.
    /// Drops the note when the cache has moved on from the letter the broadcast replaced.</summary>
    public WxFacts Apply(string? icao, WxFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (string.IsNullOrWhiteSpace(icao))
        {
            return facts;
        }

        lock (_gate)
        {
            if (!_notes.TryGetValue(icao.Trim(), out var note))
            {
                return facts;
            }

            var cached = string.IsNullOrWhiteSpace(facts.AtisLetter) ? null : facts.AtisLetter.Trim().ToUpperInvariant();
            if (cached is not null && !(_replaced.TryGetValue(icao.Trim(), out var replaced) && replaced.Contains(cached)))
            {
                _notes.Remove(icao.Trim());
                _replaced.Remove(icao.Trim());
                return facts;
            }

            return facts with { AtisLetter = note.To, QnhHpa = note.QnhHpa ?? facts.QnhHpa };
        }
    }

    /// <summary>Forgets every note (a new flight plan: other stations).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _notes.Clear();
            _replaced.Clear();
        }
    }
}
