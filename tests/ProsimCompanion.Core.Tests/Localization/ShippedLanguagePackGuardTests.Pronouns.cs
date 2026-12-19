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
}
