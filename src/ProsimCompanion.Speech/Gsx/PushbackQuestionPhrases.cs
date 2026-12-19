using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Gsx;

/// <summary>
/// The FO's "which way?" question (2026-10-04): when GSX's direction menu is open and the
/// automation has no choice and no confident suggestion (mode auto + ask-when-unsure, or
/// mode ask), the <see cref="PushbackChoiceStore"/> raises a question and the shared dialogue
/// voices it from this table — "Pushback: tail left or tail right?" (with the stand's own
/// labels when the profile names them) — and hands the pilot's answer to the pushback voice
/// feature, which stores it and reads it back. The interpretation adapter here is the
/// pushback's own odd shape: "push back facing north" is a compass wish, not one of GSX's menu
/// lines, so the table settles it itself through <see cref="PushbackDirectionVoiceFeature.Apply"/>.
/// Timeout or two misses hand the menu back to the pilot with a word; the question stays
/// open until the menu closes or the store's TTL withdraws it (C2).
/// <para>rc.20, CE (ESSA 2026-12-18): the FO offered "Real life pushback procedure, Drop
/// point K1, Drop point K2", but only tail left / tail right / a facing were answers, and the
/// "say again" named those. Now the name of an offered line is an answer ("drop point kilo
/// one", "kilo one", "real life"), the "say again" names the same lines as the question, and
/// a text that is no answer goes to the session (<c>outcome: unrecognised</c>).</para>
/// </summary>
public static class PushbackQuestionPhrases
{
    private static readonly IReadOnlyList<string> BaseGrammar =
        [.. PushbackPhraseParser.Phrases, "left", "right", "straight", .. ConfirmVocabulary.SayAgain, "your call", "leave it", "cancel"];

    /// <summary>The table the shared dialogue voices the pushback question from; the feature
    /// applies and reads back the pilot's wish.</summary>
    public static CaptainsQuestionPhrases Create(PushbackDirectionVoiceFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        return new CaptainsQuestionPhrases(
            Topic: PushbackChoiceStore.QuestionDefinition.Topic,
            LogName: "Pushback question",
            MicOwner: "pushbackQuestion",
            EventName: "pushback-question",
            Grammar: Grammar,
            SpokenPrompt: question => question.Prompt,
            Interpret: (heard, question) =>
            {
                var text = CommandMatcher.Normalize(heard);
                if (text.Contains("your call", StringComparison.Ordinal) || text.Contains("leave it", StringComparison.Ordinal) || text == "cancel")
                {
                    return QuestionReply.HandBack;
                }

                var choice = PushbackPhraseParser.Parse(heard)
                    ?? (text == "left" ? PushbackChoice.TailLeft("voice", $"pilot said '{heard}'")
                        : text == "right" ? PushbackChoice.TailRight("voice", $"pilot said '{heard}'")
                        : PushbackLineMatcher.Match(heard, question.Choices) is { } line
                            ? PushbackChoice.NamedSlot(line.Label, "voice", $"pilot said '{heard}'")
                        : null);
                return choice is null ? null : QuestionReply.Settled(() => feature.Apply(choice));
            },
            UnclearPrompt: UnclearPrompt,
            UnansweredPhrase: (_, _) => "Your call — the GSX pushback menu is open.",
            RaisedPayload: question => new { prompt = question.Prompt, options = question.Choices.Select(c => c.Label).ToList() },
            // The feature records its own pushback-choice event on Apply.
            AnsweredPayload: (_, _, _) => null,
            UnansweredPayload: (_, _) => new { outcome = "unanswered" },
            UnrecognisedPayload: (_, heard, listen) => new { outcome = "unrecognised", heard, listen });
    }

    /// <summary>The listening grammar of one question: the fixed phrases, and each offered
    /// line as written, as spoken ("drop point kilo one") and by its short name ("kilo one").</summary>
    public static IReadOnlyList<string> Grammar(CaptainsQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        return [.. BaseGrammar.Concat(PushbackLineMatcher.Phrases(question.Choices)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The "say again": the same lines the question named. Before rc.20 it asked for
    /// "tail left, tail right, or facing which way?" also when none of those was on offer.</summary>
    public static string UnclearPrompt(CaptainsQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        var options = PushbackAdvisor.Options(stand: null, [.. question.Choices.Select(c => c.Label)]);
        var names = PushbackChoiceStore.Offered(options).Select(PushbackChoiceStore.SpokenName).ToList();
        return names.Count switch
        {
            0 => "Say again — which line of the GSX menu?",
            1 => $"Say again — {names[0]}, or your call?",
            _ => $"Say again — {string.Join(", ", names.Take(names.Count - 1))}, or {names[^1]}?",
        };
    }
}

/// <summary>
/// Pure: which offered menu line the pilot named (rc.20, CE). A line is named by its full
/// text ("drop point K1", said "drop point kilo one"), or by words that only that line has
/// ("kilo one", "real life"). Words that several lines share ("drop point") name no line —
/// the FO asks again; it does not guess.
/// </summary>
public static class PushbackLineMatcher
{
    private static readonly Dictionary<string, string> Letters = new(StringComparer.Ordinal)
    {
        ["alpha"] = "a", ["alfa"] = "a", ["bravo"] = "b", ["charlie"] = "c", ["delta"] = "d", ["echo"] = "e",
        ["foxtrot"] = "f", ["golf"] = "g", ["hotel"] = "h", ["india"] = "i", ["juliet"] = "j", ["juliett"] = "j",
        ["kilo"] = "k", ["lima"] = "l", ["mike"] = "m", ["november"] = "n", ["oscar"] = "o", ["papa"] = "p",
        ["quebec"] = "q", ["romeo"] = "r", ["sierra"] = "s", ["tango"] = "t", ["uniform"] = "u", ["victor"] = "v",
        ["whiskey"] = "w", ["whisky"] = "w", ["xray"] = "x", ["yankee"] = "y", ["zulu"] = "z",
    };

    private static readonly Dictionary<string, string> Digits = new(StringComparer.Ordinal)
    {
        ["zero"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["tree"] = "3", ["four"] = "4", ["five"] = "5",
        ["fife"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["niner"] = "9",
    };

    private static readonly string[] DigitWords = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];

    /// <summary>Words that carry no line name.</summary>
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "the", "please", "push", "back", "pushback", "to", "use", "take", "we", "will", "go", "for", "lets", "let",
        "it", "is", "number", "option", "line", "via", "and", "with", "do", "a", "s", "ll",
    };

    /// <summary>The text as comparable tokens: lower case, spelling words as letters ("kilo"
    /// → "k"), number words as digits, and letters and digits that stand side by side as one
    /// token ("k 1" → "k1").</summary>
    public static IReadOnlyList<string> Tokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<string>();
        var lastWasShort = false;
        foreach (var raw in CommandMatcher.Normalize(text.Replace("x-ray", "xray", StringComparison.OrdinalIgnoreCase)).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var fromWord = Letters.TryGetValue(raw, out var letter) ? letter : Digits.TryGetValue(raw, out var digit) ? digit : null;
            var word = fromWord ?? raw;
            // A spelled letter, a lone letter or a digit joins ("kilo 1", "k 1"); the words
            // "a" and "i" stay alone ("take a 1" is not "a1").
            var isShort = fromWord is not null || word.All(char.IsDigit) || IsDesignator(word)
                || (word.Length == 1 && word is not ("a" or "i"));
            if (isShort && lastWasShort)
            {
                tokens[^1] += word;
            }
            else
            {
                tokens.Add(word);
            }

            lastWasShort = isShort;
        }

        return tokens;
    }

    /// <summary>"k1", "l2", "a12": a letter or two and digits, as GSX writes a drop point.</summary>
    private static bool IsDesignator(string word)
        => word.Length is >= 2 and <= 5 && char.IsLetter(word[0]) && char.IsDigit(word[^1])
            && word.SkipWhile(char.IsLetter).All(char.IsDigit) && word.TakeWhile(char.IsLetter).Count() <= 2;

    /// <summary>The line the pilot named; null when no line, or more than one, fits.</summary>
    public static QuestionChoice? Match(string heard, IReadOnlyList<QuestionChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(heard);
        ArgumentNullException.ThrowIfNull(choices);
        var said = Tokens(heard);
        if (said.Count == 0 || choices.Count == 0)
        {
            return null;
        }

        var lines = choices.Select(choice => (Choice: choice, Tokens: Tokens(choice.Label))).Where(l => l.Tokens.Count > 0).ToList();

        // 1. The whole line was said. The longest wins ("Straight pull pushback" over "Straight pushback").
        var whole = lines.Where(l => ContainsRun(said, l.Tokens)).OrderByDescending(l => l.Tokens.Count).ToList();
        if (whole.Count == 1 || (whole.Count > 1 && whole[0].Tokens.Count > whole[1].Tokens.Count))
        {
            return whole[0].Choice;
        }

        // 2. Words of one line only.
        var named = said.Where(token => !Filler.Contains(token)).Distinct(StringComparer.Ordinal).ToList();
        if (named.Count == 0)
        {
            return null;
        }

        var fits = lines.Where(l => named.All(token => l.Tokens.Contains(token, StringComparer.Ordinal))).ToList();
        return fits.Count == 1 ? fits[0].Choice : null;
    }

    /// <summary>What the pilot may say for these lines (the listening grammar): each line as
    /// written and as spoken, and the words that only it has.</summary>
    public static IReadOnlyList<string> Phrases(IReadOnlyList<QuestionChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var lines = choices.Select(choice => Tokens(choice.Label)).Where(tokens => tokens.Count > 0).ToList();
        var phrases = new List<string>();
        foreach (var tokens in lines)
        {
            phrases.Add(string.Join(' ', tokens));
            phrases.Add(string.Join(' ', tokens.Select(Spoken)));
            var own = tokens.Where(token => !Filler.Contains(token) && lines.Count(l => l.Contains(token, StringComparer.Ordinal)) == 1).ToList();
            if (own.Count > 0 && own.Count < tokens.Count)
            {
                phrases.Add(string.Join(' ', own));
                phrases.Add(string.Join(' ', own.Select(Spoken)));
            }
        }

        return [.. phrases.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>"k1" → "kilo one"; other words as they are.</summary>
    private static string Spoken(string token)
    {
        if (!IsDesignator(token))
        {
            return token;
        }

        var words = token.Select(c => char.IsDigit(c)
            ? DigitWords[c - '0']
            : Letters.First(pair => pair.Value[0] == c).Key);
        return string.Join(' ', words);
    }

    private static bool ContainsRun(IReadOnlyList<string> text, IReadOnlyList<string> run)
    {
        for (var start = 0; start + run.Count <= text.Count; start++)
        {
            var all = true;
            for (var i = 0; i < run.Count && all; i++)
            {
                all = string.Equals(text[start + i], run[i], StringComparison.Ordinal);
            }

            if (all)
            {
                return true;
            }
        }

        return false;
    }
}
