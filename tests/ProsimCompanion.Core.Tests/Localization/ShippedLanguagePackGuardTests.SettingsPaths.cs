using ProsimCompanion.Web.Layout;
using Xunit;

namespace ProsimCompanion.Core.Tests.Localization;

/// <summary>
/// A text that tells the pilot where a setting is ("Settings → Voice &amp; Crew → Cabin Crew")
/// must name the settings menu as it is. The rc.20 layout moved each page, and 26 texts in each
/// language (and 11 messages in the code) still named a group or a page that was gone - no
/// guard saw it, because the ids and the placeholders were right.
/// </summary>
public sealed partial class ShippedLanguagePackGuardTests
{
    private const string Arrow = " → ";

    /// <summary>The text id of the word "Settings" (the main menu entry): each language starts a path with it.</summary>
    private const string SettingsWordId = "layout.nav.settings";

    /// <summary>Texts that name the settings of another program (Discord: "Server Settings → Integrations").</summary>
    private static readonly HashSet<string> PathsOfAnotherProgram = new(StringComparer.Ordinal) { "notifications.urlHint.discord" };

    [Fact]
    public void EverySettingsPathInAPackText_NamesARealGroupAndPage()
    {
        var problems = new List<string>();
        var paths = 0;
        foreach (var folder in LanguageFolders())
        {
            var pack = LoadFolder(folder);
            var start = pack.Strings[SettingsWordId] + Arrow;
            foreach (var (id, text) in pack.Strings.Where(pair => !PathsOfAnotherProgram.Contains(pair.Key)))
            {
                for (var at = text.IndexOf(start, StringComparison.Ordinal); at >= 0; at = text.IndexOf(start, at + 1, StringComparison.Ordinal))
                {
                    paths++;
                    if (PathProblem(text[(at + start.Length)..], pack.Strings) is { } problem)
                    {
                        problems.Add($"{pack.Code} {id}: {problem} - \"{text[at..]}\"");
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, "Settings paths that the settings menu does not have:\n" + string.Join("\n", problems));
        Assert.True(paths >= 7 * 20, $"Only {paths} settings paths were found: the word or the arrow of the paths changed, so this test checks nothing.");
    }

    /// <summary>The same rule for the English messages that the code builds (status lines, command answers).</summary>
    [Fact]
    public void EverySettingsPathInACodeMessage_NamesARealGroupAndPage()
    {
        var english = English.Strings;
        var start = english[SettingsWordId] + Arrow;
        var problems = new List<string>();
        var paths = 0;
        var source = Path.Combine(RepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                var at = line.IndexOf(start, StringComparison.Ordinal);
                if (at < 0 || line.TrimStart().StartsWith("//", StringComparison.Ordinal) || !line[..at].Contains('"', StringComparison.Ordinal))
                {
                    continue; // a comment, or not inside a text
                }

                paths++;
                if (PathProblem(line[(at + start.Length)..], english) is { } problem)
                {
                    problems.Add($"{Path.GetRelativePath(source, file)}:{number}: {problem} - {line.Trim()}");
                }
            }
        }

        Assert.True(problems.Count == 0, "Settings paths in code messages that the settings menu does not have:\n" + string.Join("\n", problems));
        Assert.True(paths >= 5, $"Only {paths} settings paths were found in the code: this test checks nothing.");
    }

    /// <summary>
    /// <paramref name="rest"/> is the text after "Settings → ". It must start with the name of a
    /// group. When an arrow follows, the next part must be a page of that group (the one-page
    /// group Language Model has a card there), and a part after the page must be a text that
    /// the pack has (a card or a field). Text after the path is free ("… to see the frequency").
    /// </summary>
    private static string? PathProblem(string rest, IReadOnlyDictionary<string, string> strings)
    {
        var group = SettingsNav.Groups
            .Where(g => rest.StartsWith(strings[g.LabelTextId], StringComparison.Ordinal))
            .MaxBy(g => strings[g.LabelTextId].Length);
        if (group is null)
        {
            return "no group of the settings menu has this name";
        }

        rest = rest[strings[group.LabelTextId].Length..];
        if (!rest.StartsWith(Arrow, StringComparison.Ordinal))
        {
            return null; // the group alone
        }

        rest = rest[Arrow.Length..];
        var page = group.Items
            .Select(item => strings[item.LabelTextId])
            .Where(label => rest.StartsWith(label, StringComparison.Ordinal))
            .MaxBy(label => label.Length);
        if (page is null)
        {
            return group.Items.Count == 1 && NamesAText(rest, strings)
                ? null
                : $"the group '{strings[group.LabelTextId]}' has no page with this name";
        }

        rest = rest[page.Length..];
        while (rest.StartsWith(Arrow, StringComparison.Ordinal))
        {
            rest = rest[Arrow.Length..];
            var part = strings.Values
                .Where(value => value.Length >= 2 && rest.TrimStart('"', '\\', '「', '«', '\'').StartsWith(value, StringComparison.Ordinal))
                .MaxBy(value => value.Length);
            if (part is null)
            {
                return $"the part after the page '{page}' is no text of the pack";
            }

            rest = rest[(rest.IndexOf(part, StringComparison.Ordinal) + part.Length)..];
        }

        return null;
    }

    private static bool NamesAText(string rest, IReadOnlyDictionary<string, string> strings)
    {
        // A card of the Language Model page: "Used by: {0}" around the name of the feature.
        var usedBy = strings["languageModel.usedBy"];
        var lead = usedBy[..Math.Max(0, usedBy.IndexOf("{0}", StringComparison.Ordinal))];
        if (lead.Length > 0 && rest.StartsWith(lead, StringComparison.Ordinal))
        {
            rest = rest[lead.Length..];
        }

        return strings.Values.Any(value => value.Length >= 2 && rest.StartsWith(value, StringComparison.Ordinal));
    }
}
