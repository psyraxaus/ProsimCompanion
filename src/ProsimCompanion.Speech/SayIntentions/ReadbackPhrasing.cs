using System.Globalization;
using System.Text.RegularExpressions;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// A runway ATC wrote digit by digit with hyphens, as a designator (ESSA on rc.19, 2026-12-18:
/// SayIntentions wrote "Taxi to holding point runway 1-9-left" and the FO read back "runway
/// zero one-9-left" — the two-digit rule of commit BF took the "1" alone for the runway).
/// "runway 1-9-left" → "runway 19L", "runway 0-4-right" → "runway 04R", "runway 2-7" →
/// "runway 27", "runway 19-left" → "runway 19L". Only a hyphenated form is rewritten: a
/// designator that is written compact ("runway 4R", "runway 03") stays as written, so the
/// text sent to SayIntentions does not change for the forms that worked. A runway in digit
/// WORDS ("cross-runway one-two") also stays: it is said correctly as written, and the
/// read-back keeps SayIntentions' own words (pinned in FoRadiosComposerTests). Pure.
/// </summary>
public static partial class SpokenRunway
{
    [GeneratedRegex(
        @"\b(?<word>runway|rwy)[\s-]+(?<number>\d{2}|\d(?:-\d)?)(?:-(?<side>left|right|cent(?:er|re)|[LRC]))?\b(?![-\d])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hyphenated();

    /// <summary>The text with every hyphenated runway as "runway &lt;digits&gt;&lt;side letter&gt;";
    /// a number that is no runway (0, above 36) is left as written.</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('-', StringComparison.Ordinal))
        {
            return text;
        }

        return Hyphenated().Replace(text, match =>
        {
            var number = match.Groups["number"].Value;
            var side = match.Groups["side"];
            if (!side.Success && !number.Contains('-', StringComparison.Ordinal))
            {
                return match.Value; // "runway 27", "cross-runway 04": nothing hyphenated in the designator
            }

            var digits = number.Replace("-", "", StringComparison.Ordinal);
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 1 or > 36)
            {
                return match.Value;
            }

            var letter = side.Success ? char.ToUpperInvariant(side.Value[0]).ToString() : "";
            return $"{match.Groups["word"].Value} {digits}{letter}";
        });
    }
}

/// <summary>
/// A flight level ATC wrote in words, as "FL100" (EGLL→EFHK on rc.13, 2026-12-10: SayIntentions
/// wrote "descend Flight-level-1-hundred" and the FO read it back letter for letter — the
/// digit form "Flight-level-140" was the only one known). Pure.
/// </summary>
public static partial class SpokenFlightLevel
{
    private const string Token = @"(?:\d|zero|one|two|three|tree|four|fower|five|fife|six|seven|eight|nine|niner|hundred)";

    [GeneratedRegex(@"\b(?:flight[- ]level|FL)[- ](?<n>" + Token + @"(?:[- ]" + Token + @"){1,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InWords();

    private static readonly Dictionary<string, int> Digits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["tree"] = 3, ["four"] = 4, ["fower"] = 4,
        ["five"] = 5, ["fife"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["niner"] = 9,
    };

    /// <summary>"Flight-level-1-hundred", "flight level one hundred" and "FL one zero zero" →
    /// "FL100"; a level that does not read as two or three digits is left as written.</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return InWords().Replace(text, m => Level(m.Groups["n"].Value) is { } level
            ? "FL" + level.ToString("000", CultureInfo.InvariantCulture)
            : m.Value);
    }

    private static int? Level(string words)
    {
        var tokens = words.Split(['-', ' '], StringSplitOptions.RemoveEmptyEntries);
        var digits = new List<int>();
        var hundreds = false;
        foreach (var token in tokens)
        {
            if (token.Equals("hundred", StringComparison.OrdinalIgnoreCase))
            {
                // "one hundred", "three hundred" — a single digit, then the word, then nothing.
                if (digits.Count != 1 || hundreds)
                {
                    return null;
                }

                hundreds = true;
            }
            else if (hundreds)
            {
                return null; // "one hundred ten" is not how a level is said; leave it alone
            }
            else if (token.Length == 1 && char.IsAsciiDigit(token[0]))
            {
                digits.Add(token[0] - '0');
            }
            else if (Digits.TryGetValue(token, out var digit))
            {
                digits.Add(digit);
            }
            else
            {
                return null;
            }
        }

        if (hundreds)
        {
            return digits[0] == 0 ? null : digits[0] * 100;
        }

        return digits.Count is 2 or 3 ? digits.Aggregate(0, (sum, d) => (sum * 10) + d) : null;
    }
}

/// <summary>
/// What the FO has read back about the approach in this arrival — the smallest state the
/// check-in needs (EFHK 2026-12-10, 03:25:08Z: cleared for the ILS runway 15 approach at
/// 03:21:38Z, the Tower check-in still said "on Lakut eight Mike, inbound runway 15").
/// Immutable; <see cref="After"/> gives the state after one more ATC line was read back.
/// </summary>
/// <param name="ClearedType">The approach ATC cleared ("ILS", "RNAV", "visual"), or null.</param>
/// <param name="ClearedRunway">Its runway when the clearance named one.</param>
/// <param name="ExpectedType">The approach ATC told us to expect, or null.</param>
/// <param name="ExpectedRunway">Its runway when named.</param>
/// <param name="Vectored">True once a heading was read back.</param>
public sealed record ArrivalApproach(
    string? ClearedType = null,
    string? ClearedRunway = null,
    string? ExpectedType = null,
    string? ExpectedRunway = null,
    bool Vectored = false)
{
    /// <summary>Nothing read back yet: the check-in names the arrival route as before.</summary>
    public static ArrivalApproach None { get; } = new();

    /// <summary>The state after the FO read back <paramref name="atcText"/>.</summary>
    public ArrivalApproach After(string? atcText)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return this;
        }

        var next = this;
        if (ArrivalApproachParser.Cleared(atcText) is { } cleared)
        {
            next = next with { ClearedType = cleared.Type, ClearedRunway = cleared.Runway };
        }
        else if (ArrivalApproachParser.Expected(atcText) is { } expected)
        {
            next = next with { ExpectedType = expected.Type, ExpectedRunway = expected.Runway };
        }

        return ArrivalApproachParser.HasHeading(atcText) ? next with { Vectored = true } : next;
    }

    /// <summary>What follows "on" in the check-in: "the ILS runway 15" once the approach is
    /// cleared; "vectors for the ILS runway 15" (or "vectors for runway 15", or "vectors")
    /// after a heading; null when neither was read back.</summary>
    public string? CheckInPhrase(string? arrivalRunway)
    {
        if (ClearedType is not null)
        {
            return "the " + Name(ClearedType, ClearedRunway ?? Blank(arrivalRunway));
        }

        if (!Vectored)
        {
            return null;
        }

        if (ExpectedType is not null)
        {
            return "vectors for the " + Name(ExpectedType, ExpectedRunway ?? Blank(arrivalRunway));
        }

        return Blank(arrivalRunway) is { } runway ? $"vectors for runway {runway}" : "vectors";
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Name(string type, string? runway)
    {
        if (type.Equals("visual", StringComparison.Ordinal))
        {
            return runway is null ? "visual approach" : $"visual approach runway {runway}";
        }

        return runway is null ? $"{type} approach" : $"{type} runway {runway}";
    }
}

/// <summary>Reads the approach out of an ATC line. Pure.</summary>
public static partial class ArrivalApproachParser
{
    private const string Types = @"(?<type>ILS|RNAV|RNP|GLS|LOC|localizer|localiser|VOR|NDB|visual)";

    // "cleared for the ILS runway 15 approach", "cleared ILS approach runway 22L", "cleared visual approach".
    [GeneratedRegex(@"\bcleared\s+(?:for\s+)?(?:the\s+)?" + Types + @"\b(?<rest>[^,.;]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClearedApproach();

    // "expect the ILS runway 15 approach", "expect vectors for the ILS runway 15", and the
    // form with no "expect" (EHAM 2026-11-01: "Turn left heading 060, vectors for the ILS
    // runway 18R approach").
    [GeneratedRegex(@"\b(?:expect\s+(?:radar\s+)?(?:vectors\s+(?:for|to)\s+)?|vectors\s+(?:for|to)\s+)(?:the\s+|an?\s+)?" + Types + @"\b(?<rest>[^,.;]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExpectedApproach();

    [GeneratedRegex(@"\brunway\s+(?<number>\d{1,2})\s?(?<side>[LRC]\b|left\b|right\b|cent(?:er|re)\b)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Runway();

    [GeneratedRegex(@"\bheading\s+\d{3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    /// <summary>The approach a clearance names. A clearance says "approach" or names the
    /// runway — "cleared ILS" alone is not one.</summary>
    public static (string Type, string? Runway)? Cleared(string atcText) => Read(ClearedApproach().Match(SpokenRunway.Normalize(atcText)), needsApproach: true);

    /// <summary>The approach ATC told us to expect.</summary>
    public static (string Type, string? Runway)? Expected(string atcText) => Read(ExpectedApproach().Match(SpokenRunway.Normalize(atcText)), needsApproach: false);

    /// <summary>True when the line gives a heading to fly.</summary>
    public static bool HasHeading(string atcText) => Heading().IsMatch(atcText);

    private static (string Type, string? Runway)? Read(Match match, bool needsApproach)
    {
        if (!match.Success)
        {
            return null;
        }

        var rest = match.Groups["rest"].Value;
        var runway = Runway().Match(rest);
        if (needsApproach && !runway.Success && !rest.Contains("approach", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var type = match.Groups["type"].Value.ToLowerInvariant() switch
        {
            "visual" => "visual",
            "localizer" or "localiser" => "localizer",
            var other => other.ToUpperInvariant(),
        };
        if (!runway.Success)
        {
            return (type, null);
        }

        var side = runway.Groups["side"].Value.ToLowerInvariant() switch
        {
            "" => "",
            "left" => "L",
            "right" => "R",
            "center" or "centre" => "C",
            var letter => letter.ToUpperInvariant(),
        };
        return (type, runway.Groups["number"].Value + side);
    }
}
