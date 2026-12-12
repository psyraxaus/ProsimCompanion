using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ProsimCompanion.Speech.Llm;

/// <summary>
/// Turns numbers a model wrote as WORDS back into digits, so <see cref="NumberVerifier"/> can
/// see them (issue #147). The briefing prompt tells the model to spell many numbers for the
/// synthesizer — "heading one six three", "one one eight decimal one zero" — and the verifier
/// only reads digit tokens, so without this pass a spelled number was never checked at all.
/// <para>
/// Two forms are read: digit-by-digit runs ("one six three" → 163, "zero nine zero" → 090,
/// "one one eight decimal one zero" → 118.10) and magnitudes ("five thousand" → 5000,
/// "one hundred and fifty two" → 152, "fifteen hundred" → 1500, "three point five" → 3.5).
/// The vocabulary is strict on purpose: this reads prose, not speech recognition, so the
/// homophones the ASR parser tolerates ("to", "for", "oh") are ordinary words here.
/// A lone "one" … "nine" stays a word unless <c>includeSingles</c> is set — "one of the"
/// is not a number, and the verifier ignores one- and two-digit values anyway.
/// </para>
/// Only the text handed to the verifier is rewritten; what is spoken is the model's own text.
/// </summary>
public static partial class SpokenNumberText
{
    private static readonly Dictionary<string, int> Digits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
        ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["niner"] = 9,
    };

    private static readonly Dictionary<string, int> TensTeens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19,
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50,
        ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
    };

    [GeneratedRegex(@"[A-Za-z]+|[^A-Za-z]+")]
    private static partial Regex TokenPattern();

    // "V one one four four" — the V-speed's own digit followed by its figure (issue #177,
    // 2026-10-10: the departure briefing's "V one one four four … V two one five four" came
    // out as 1144 / 2154, failed verification and handed the briefing to the template). The
    // designator is joined to the V only when a figure follows it, so "V one, rotate, V two"
    // stays exactly as written.
    [GeneratedRegex(
        @"\b[Vv](?:ee)?[\s-]+(?<designator>one|two|1|2)(?=[\s-]+(?:zero|one|two|three|four|five|six|seven|eight|nine|niner|\d))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VSpeedDesignatorPattern();

    /// <summary>"V one one four four" → "V1 one four four", "vee two one five four" → "V2 one
    /// five four"; anything else untouched. Applied before the number run is read.</summary>
    public static string SplitVSpeedDesignators(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return VSpeedDesignatorPattern().Replace(text, m => m.Groups["designator"].Value.ToLowerInvariant() switch
        {
            "one" or "1" => "V1",
            _ => "V2",
        });
    }

    /// <summary>Rewrites every spelled number in <paramref name="text"/> as digits.</summary>
    /// <param name="includeSingles">Also rewrite a lone digit word ("one defect" → "1 defect").
    /// For matching what was said, never for verification.</param>
    public static string ToDigits(string text, bool includeSingles = false)
        => ToDigits(text, includeSingles, splitThousandAndHundreds: false);

    /// <summary>
    /// The second reading of "thousand and five hundred" (EFHK 2026-12-12, the debrief: "stable
    /// at both the thousand and five hundred foot gates" was read as 1500, failed the number
    /// check and the template took over). <see cref="ToDigits(string, bool)"/> bridges the
    /// "and" into one number; here an "and" after "thousand" that is followed by hundreds ends
    /// the number, so the sentence reads "1000 and 500". Null when the text has no such place
    /// - then there is no second reading. "One hundred and fifty" (150) and "two thousand and
    /// five" (2005) read the same in both. For a caller that tries this reading only after the
    /// first one failed verification, and accepts it only when every number in it verifies.
    /// </summary>
    public static string? ToDigitsSplit(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bridged = ToDigits(text, includeSingles: false, splitThousandAndHundreds: false);
        var split = ToDigits(text, includeSingles: false, splitThousandAndHundreds: true);
        return string.Equals(bridged, split, StringComparison.Ordinal) ? null : split;
    }

    private static string ToDigits(string text, bool includeSingles, bool splitThousandAndHundreds)
    {
        ArgumentNullException.ThrowIfNull(text);

        text = SplitVSpeedDesignators(text);
        var tokens = TokenPattern().Matches(text).Select(m => m.Value).ToList();
        var output = new StringBuilder(text.Length);
        var i = 0;
        while (i < tokens.Count)
        {
            if (!IsNumberWord(tokens[i]))
            {
                output.Append(tokens[i]);
                i++;
                continue;
            }

            var run = ReadRun(tokens, i, splitThousandAndHundreds);
            var digits = Render(run.Whole, run.Fraction, includeSingles);
            if (digits is null)
            {
                output.Append(tokens[i]);
                i++;
                continue;
            }

            output.Append(digits);
            i = run.NextToken;
        }

        return output.ToString();
    }

    private sealed record Run(List<string> Whole, List<string> Fraction, int NextToken);

    /// <summary>Collects the number words from <paramref name="start"/>: joined by spaces or
    /// hyphens only, "and" bridging inside a magnitude, one "decimal"/"point" before digits.</summary>
    private static Run ReadRun(List<string> tokens, int start, bool splitThousandAndHundreds = false)
    {
        var whole = new List<string> { tokens[start] };
        var fraction = new List<string>();
        var inFraction = false;
        var last = start;
        var i = start + 1;

        while (i + 1 < tokens.Count && IsJoiner(tokens[i]))
        {
            var word = tokens[i + 1];
            if (inFraction)
            {
                if (!Digits.ContainsKey(word))
                {
                    break;
                }

                fraction.Add(word);
            }
            else if (IsNumberWord(word))
            {
                whole.Add(word);
            }
            else if (IsDecimalWord(word) && NextWord(tokens, i + 1) is { } after && Digits.ContainsKey(after))
            {
                inFraction = true;
            }
            else if (word.Equals("and", StringComparison.OrdinalIgnoreCase)
                && IsScale(whole[^1])
                && NextWord(tokens, i + 1) is { } following && IsNumberWord(following))
            {
                if (splitThousandAndHundreds
                    && whole[^1].Equals("thousand", StringComparison.OrdinalIgnoreCase)
                    && HundredsFollow(tokens, i + 1))
                {
                    break; // "the thousand and five hundred foot gates": two numbers
                }

                // "one hundred and fifty": the bridge is dropped, the run goes on.
            }
            else
            {
                break;
            }

            last = i + 1;
            i += 2;
        }

        return new Run(whole, fraction, last + 1);
    }

    private static string? Render(List<string> whole, List<string> fraction, bool includeSingles)
    {
        string integer;
        if (whole.Any(w => TensTeens.ContainsKey(w) || IsScale(w)))
        {
            if (Magnitude(whole) is not { } value)
            {
                return null;
            }

            integer = value.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            if (whole.Count == 1 && fraction.Count == 0 && !includeSingles)
            {
                return null;
            }

            // Digit by digit: leading zeros are part of what was said ("zero nine zero").
            integer = string.Concat(whole.Select(w => Digits[w].ToString(CultureInfo.InvariantCulture)));
        }

        return fraction.Count == 0
            ? integer
            : integer + "." + string.Concat(fraction.Select(w => Digits[w].ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>"two thousand five hundred" → 2500, "fifteen hundred" → 1500, "twenty five"
    /// → 25. Null when the words do not make one number ("hundred hundred").</summary>
    private static long? Magnitude(List<string> words)
    {
        long total = 0;
        long current = 0;
        // A run of single digit words before a scale word is a digit group, not a sum
        // (issue #203, EGLL 2026-11-01: the model's "one six hundred feet" for 1,600 ft was
        // read as 1 + 6 = 7 → 700 and the template took the briefing over): "one six
        // hundred" = 1600, "two niner thousand" = 29000, while "one hundred" stays 100.
        var digitRun = 0;
        long digitGroup = 0;
        foreach (var word in words)
        {
            if (Digits.TryGetValue(word, out var digit))
            {
                current += digit;
                digitRun++;
                digitGroup = digitGroup * 10 + digit;
            }
            else if (TensTeens.TryGetValue(word, out var tens))
            {
                current += tens;
                digitRun = 0;
                digitGroup = 0;
            }
            else if (word.Equals("hundred", StringComparison.OrdinalIgnoreCase))
            {
                if (digitRun >= 2)
                {
                    current = digitGroup;
                }

                if (current >= 100)
                {
                    return null;
                }

                current = (current == 0 ? 1 : current) * 100;
                digitRun = 0;
                digitGroup = 0;
            }
            else
            {
                // thousand
                if (digitRun >= 2)
                {
                    current = digitGroup;
                }

                total += (current == 0 ? 1 : current) * 1000;
                current = 0;
                digitRun = 0;
                digitGroup = 0;
            }
        }

        return total + current;
    }

    private static bool IsNumberWord(string token)
        => Digits.ContainsKey(token) || TensTeens.ContainsKey(token) || IsScale(token);

    private static bool IsScale(string token)
        => token.Equals("hundred", StringComparison.OrdinalIgnoreCase)
            || token.Equals("thousand", StringComparison.OrdinalIgnoreCase);

    private static bool IsDecimalWord(string token)
        => token.Equals("decimal", StringComparison.OrdinalIgnoreCase)
            || token.Equals("point", StringComparison.OrdinalIgnoreCase);

    /// <summary>Spaces and hyphens join number words; any other punctuation ends the number.</summary>
    private static bool IsJoiner(string token)
        => token.Length > 0 && token.All(c => c is ' ' or '-' or ' ');

    /// <summary>True when the number words after the "and" at <paramref name="andIndex"/>
    /// hold a "hundred" ("and five hundred", "and fifteen hundred") - not "and five".</summary>
    private static bool HundredsFollow(List<string> tokens, int andIndex)
    {
        for (var i = andIndex; NextWord(tokens, i) is { } word && IsNumberWord(word); i += 2)
        {
            if (word.Equals("hundred", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NextWord(List<string> tokens, int wordIndex)
        => wordIndex + 2 < tokens.Count && IsJoiner(tokens[wordIndex + 1]) ? tokens[wordIndex + 2] : null;
}
