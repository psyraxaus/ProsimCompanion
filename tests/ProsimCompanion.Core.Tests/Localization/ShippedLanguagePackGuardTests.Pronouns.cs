using System.Text.RegularExpressions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Localization;

/// <summary>
/// Owner rule: the First Officer is "the First Officer" or "they" in the texts of the app, never
/// "he". Two "More" texts of the settings pages said "he says" until 1.0.0-rc.20. The English
/// pack talks to the pilot as "you" and has no other person, so the rule here is simple: no text
/// of the English pack has "he", "him", "his" or "himself" as a whole word.
/// </summary>
public sealed partial class ShippedLanguagePackGuardTests
{
    [Fact]
    public void NoEnglishText_SaysHeHimOrHis()
    {
        var word = new Regex(@"\b(he|him|his|himself|he's|he'll|he'd)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var problems = English.Strings
            .Where(pair => word.IsMatch(pair.Value))
            .Select(pair => $"{pair.Key}: \"{pair.Value}\"")
            .ToList();

        Assert.True(problems.Count == 0, "English texts that say 'he', 'him' or 'his' (write 'the First Officer' or 'they'):\n" + string.Join("\n", problems));
        Assert.True(English.Strings.Count > 2000, "The English pack was not read, so this test checks nothing.");
    }

    /// <summary>
    /// rc.21, DN: the same owner rule for the German, French and Dutch packs. These languages
    /// use the same words for a thing ("der Schalter ... er", "le bouton ... il", "de zin ...
    /// hij") and for "to be" ("sein", "zijn"), so the rule of the English pack (no such word
    /// in any text) cannot hold there. The rule here: a sentence that names the First Officer
    /// has none of these words, and the sentence after it does not start with one. A text
    /// where the word stands for a thing is written with the name of the thing, or its id is in
    /// <see cref="PronounIsNotTheFirstOfficer"/> with what the word stands for.
    /// Limit: a text that says "he" for the First Officer and does not name the First Officer
    /// near it is not found.
    /// </summary>
    [Theory]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("nl")]
    public void NoGermanFrenchOrDutchText_SaysHeForTheFirstOfficer(string code)
    {
        var pack = LoadFolder(Path.Combine(PackRoot, code));
        var problems = pack.Strings
            .Where(pair => !PronounIsNotTheFirstOfficer.ContainsKey($"{code}:{pair.Key}"))
            .Select(pair => (pair.Key, Found: FirstOfficerPronoun(code, pair.Value)))
            .Where(found => found.Found is not null)
            .Select(found => $"{code}:{found.Key}: \"{found.Found}\"")
            .ToList();

        Assert.True(problems.Count == 0,
            $"Texts of the '{code}' pack with a word for 'he' / 'him' / 'his' near the First Officer's name (write the name again, or the name of the thing):\n" + string.Join("\n", problems));
        Assert.True(pack.Strings.Count > 2000, $"The '{code}' pack was not read, so this test checks nothing.");
    }

    [Fact]
    public void EachPronounAllowListEntry_NamesATextThatTheGuardWouldFind()
    {
        var packs = new[] { "de", "fr", "nl" }.ToDictionary(code => code, code => LoadFolder(Path.Combine(PackRoot, code)));
        var stale = PronounIsNotTheFirstOfficer.Keys
            .Where(entry =>
            {
                var split = entry.IndexOf(':', StringComparison.Ordinal);
                var (code, id) = (entry[..split], entry[(split + 1)..]);
                return !packs[code].Strings.TryGetValue(id, out var text) || FirstOfficerPronoun(code, text) is null;
            })
            .ToList();

        Assert.True(stale.Count == 0, "Allow-list entries that the guard does not need (remove them):\n" + string.Join("\n", stale));
    }

    [Theory]
    [InlineData("de", "Wie lange der FO wartet, bevor er erneut fragt.", true)]
    [InlineData("de", "Der FO meldet einen Ausfall. Er bewegt nie einen Schalter.", true)]
    [InlineData("de", "Der FO kann seine eigene Stimme nicht hören.", true)]
    [InlineData("de", "Wie lange der FO wartet, bevor der FO erneut fragt.", false)]
    [InlineData("de", "Der FO fragt. Ein Satz wird geprüft, bevor er gesprochen wird.", false)]   // not the next sentence's first word
    [InlineData("de", "Jeder Schritt hat seinen eigenen Schalter.", false)]                      // no First Officer
    [InlineData("fr", "Le copilote écoute dès qu'il attend une réponse.", true)]
    [InlineData("fr", "Le FO annonce une panne. Il ne touche jamais un interrupteur.", true)]
    [InlineData("fr", "Le FO le signale aussi de lui-même.", true)]
    [InlineData("fr", "Le copilote demande s'il faut continuer.", false)]                        // impersonal
    [InlineData("fr", "S'il te plaît et merci sont permis — le FO les ignore.", false)]
    [InlineData("fr", "Le bouton est grisé. Il coupe la cible.", false)]
    [InlineData("nl", "Hoe lang de FO wacht voordat hij opnieuw vraagt.", true)]
    [InlineData("nl", "De FO meldt een storing. Hij beweegt nooit een schakelaar.", true)]
    [InlineData("nl", "De FO kan zijn eigen stem niet horen.", true)]
    [InlineData("nl", "De FO vraagt het eerst. Dat kan nodig zijn.", false)]
    public void TheRuleOfTheGuard(string code, string text, bool found)
        => Assert.Equal(found, FirstOfficerPronoun(code, text) is not null);

    /// <summary>Texts that the rule finds and where the word does not stand for the First
    /// Officer: "pack:id" and what the word stands for.</summary>
    private static readonly Dictionary<string, string> PronounIsNotTheFirstOfficer = new(StringComparer.Ordinal)
    {
    };

    /// <summary>The sentence of the text that breaks the rule, or null.</summary>
    private static string? FirstOfficerPronoun(string code, string text)
    {
        var (name, pronoun, impersonal) = code switch
        {
            "de" => (GermanFirstOfficer(), GermanHe(), (Regex?)null),
            "fr" => (FrenchFirstOfficer(), FrenchHe(), FrenchImpersonal()),
            _ => (DutchFirstOfficer(), DutchHe(), (Regex?)null),
        };

        var sentences = SentenceEnd().Split(text);
        for (var i = 0; i < sentences.Length; i++)
        {
            if (!name.IsMatch(sentences[i]))
            {
                continue;
            }

            var same = impersonal is null ? sentences[i] : impersonal.Replace(sentences[i], " ");
            if (pronoun.IsMatch(same))
            {
                return sentences[i].Trim();
            }

            if (i + 1 < sentences.Length)
            {
                var next = (impersonal is null ? sentences[i + 1] : impersonal.Replace(sentences[i + 1], " ")).TrimStart();
                var first = pronoun.Match(next);
                if (first.Success && first.Index == 0)
                {
                    return sentences[i + 1].Trim();
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"(?<=[.!?:;])\s+")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"\b(FO|First Officer|Erste[rn]? Offizier|Ersten Offiziers|Copilot(en)?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex GermanFirstOfficer();

    [GeneratedRegex(@"\b(er|ihm|ihn|sein|seine|seinen|seinem|seiner|seines)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GermanHe();

    [GeneratedRegex(@"\b(FO|First Officer|OPL|copilote|premier officier)\b", RegexOptions.CultureInvariant)]
    private static partial Regex FrenchFirstOfficer();

    [GeneratedRegex(@"\b(il|lui)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrenchHe();

    // "il" with no person: il y a, il faut, s'il te plaît, quoi qu'il arrive, ce qu'il advient.
    [GeneratedRegex(@"\bil (n'y|y) (a|avait|aura)\b|\bil (ne )?(faut|suffit|s'agit)\b|\bs['’]il (te|vous) pla[iî]t\b|\bqu['’]il (arrive|advient)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrenchImpersonal();

    [GeneratedRegex(@"\b(FO|First Officer|eerste officier|copiloot)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DutchFirstOfficer();

    [GeneratedRegex(@"\b(hij|hem|zijn)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DutchHe();
}
