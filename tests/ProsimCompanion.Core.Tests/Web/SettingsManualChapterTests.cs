using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Localization;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Web.Components;
using ProsimCompanion.Web.Layout;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The manual chapter "Every setting, page by page" (docs/manual/28-settings-by-page.md) is
/// written from the app itself (rc.20, B9): the rail gives the page, the English pack gives the
/// label and the hint, the options class gives the start value. The inventory of rc.20 found
/// 133 settings with no line in the manual; with this chapter each setting has one, and a new
/// setting gets one when this test is run with the switch below.
/// <para>
/// The test fails when the file is not what the app gives. To write the file again:
/// <c>set PROSIMCOMPANION_WRITE_MANUAL=1</c>, run this test, commit the file.
/// </para>
/// </summary>
public sealed partial class SettingsManualChapterTests
{
    private const string WriteSwitch = "PROSIMCOMPANION_WRITE_MANUAL";

    [Fact]
    public void TheChapterEverySettingPageByPage_IsWhatTheAppGives()
    {
        var path = Path.Combine(RepoRoot(), "docs", "manual", "28-settings-by-page.md");
        var expected = Chapter();
        if (Environment.GetEnvironmentVariable(WriteSwitch) == "1")
        {
            File.WriteAllText(path, expected.ReplaceLineEndings("\r\n"), new UTF8Encoding(false));
        }

        Assert.True(File.Exists(path), $"{path} is missing. Set {WriteSwitch}=1 and run this test to write it.");
        var actual = File.ReadAllText(path).ReplaceLineEndings("\n");
        Assert.True(expected == actual,
            "docs/manual/28-settings-by-page.md is not in step with the app (a label, a hint, a start value or the page of a "
            + $"setting changed). Set {WriteSwitch}=1, run this test again and commit the file.");
    }

    private static string Chapter()
    {
        var strings = English().Strings;
        var fields = SettingsSearch.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var order = SettingsSearch.Fields.Select((f, i) => (f.Name, i)).ToDictionary(p => p.Name, p => p.i, StringComparer.Ordinal);
        var entries = SettingsSearch.Build(strings).Where(e => e.Field is not null && e.Item is not null).ToList();
        var shown = OptionFieldRenderedGuardTests.ShownSettings();

        var text = new StringBuilder();
        text.Append("# Every setting, page by page\n\n");
        text.Append("This chapter lists each setting of the settings pages: where it is, its start value and what it does.\n");
        text.Append("Use it to look a setting up. The other chapters tell you which settings to change for a feature.\n\n");
        text.Append("Available from **1.0.0-rc.20**.\n\n");
        text.Append("## How to read it\n\n");
        text.Append("- The headings follow the settings menu: the group, then the page. The address after the page name opens it.\n");
        text.Append("- **Card** is the box on the page that holds the setting. *(top of the page)*: the setting is above the first card.\n");
        text.Append("- **Start value** is the value of a new installation. *on* and *off* are a tick box. *(empty)* is an empty field.\n");
        text.Append("- **Adv.** = *yes*: the setting shows only when **Show advanced settings** (top of the menu) is ticked. Leave these as they are.\n");
        text.Append("- The fastest way to a setting is the search box at the top of the settings menu: type a word of its name.\n");
        text.Append("- Tables with one line for each item (the callouts, the flow checks, the cockpit switches, your screens, the audio mappings) are not in this list. See [chapter 26](26-flight-deck-options.md), [chapter 24](24-cockpit-switches.md), [chapter 14](14-screen-fov.md) and [chapter 9](09-remote-mixer.md).\n\n");

        foreach (var group in SettingsNav.Groups)
        {
            var groupLabel = strings[group.LabelTextId];
            var groupHasRows = false;
            foreach (var item in group.Items)
            {
                var rows = entries
                    .Where(e => e.Item == item)
                    .OrderBy(e => order[e.Field!])
                    .ToList();
                if (rows.Count == 0)
                {
                    continue;
                }

                if (!groupHasRows)
                {
                    text.Append("## ").Append(groupLabel).Append("\n\n");
                    groupHasRows = true;
                }

                text.Append("### ").Append(groupLabel).Append(" → ").Append(strings[item.LabelTextId]).Append("\n\n");
                text.Append("`http://localhost:5320/").Append(item.Href).Append("`\n\n");
                text.Append("| Setting | Card | Start value | Adv. | What it does |\n|---|---|---|---|---|\n");
                foreach (var entry in rows)
                {
                    var field = fields[entry.Field!];
                    var ids = OptionFieldTexts.Resolve(field, strings.ContainsKey);
                    var hint = ids.Hint is not null && strings.TryGetValue(ids.Hint, out var h) ? h : "";
                    var card = CardOf(field, item, shown, strings);
                    Assert.True(card.Length > 0, $"{field.Name} on {item.Href}: the chapter has no card name for it (a new title made in code? add it to CardsMadeInCode).");
                    text.Append("| **").Append(Cell(strings[ids.Label])).Append("** | ")
                        .Append(Cell(card)).Append(" | ")
                        .Append(Cell(StartValue(field))).Append(" | ")
                        .Append(field.Spec.Advanced ? "yes" : "").Append(" | ")
                        .Append(Cell(hint)).Append(" |\n");
                }

                text.Append('\n');
            }
        }

        text.Append("---\n\n**See also:** [Settings reference](04-settings-reference.md) · [Manual contents](README.md)\n");
        return text.ToString();
    }

    /// <summary>
    /// The title of the card that holds the field, read from the Razor page (B11: the first
    /// form of this chapter took the title from the text id of the setting, which gave no
    /// name for 31 settings and the card of another page for a setting that sits outside the
    /// block of its text id).
    /// </summary>
    private static string CardOf(
        OptionFieldDescription field,
        SettingsNavItem item,
        Dictionary<string, List<OptionFieldRenderedGuardTests.Shown>> shown,
        IReadOnlyDictionary<string, string> strings)
    {
        if (!shown.TryGetValue(field.Name, out var places))
        {
            return CardFromTextId(field, strings);
        }

        var file = item.Component!.Name + ".razor";
        var place = places.FirstOrDefault(p => p.File == file && (p.Sections.Length == 0 || item.Section is null || p.Sections.Any(item.Renders)))
            ?? places.FirstOrDefault(p => p.File != file) // a section of another component that the page shows
            ?? places[0];
        if (place.Card is null)
        {
            return "(top of the page)";
        }

        var title = CardTitle().Match(place.Card);
        if (!title.Success)
        {
            // A title that the page makes in code: one card for each row of a list.
            return CardsMadeInCode.TryGetValue(place.File, out var made) ? made : CardFromTextId(field, strings);
        }

        var text = strings[title.Groups["id"].Value];
        var inner = title.Groups["inner"].Success ? strings[title.Groups["inner"].Value] : null;
        // "Used by: {0}" gets its feature; a title with the name of a row ("Remote Mixer Agent — {0}") shows without it.
        return inner is not null
            ? text.Replace("{0}", inner, StringComparison.Ordinal)
            : text.Replace(" — {0}", "", StringComparison.Ordinal).Replace(" - {0}", "", StringComparison.Ordinal).Replace("{0}", "…", StringComparison.Ordinal);
    }

    /// <summary>Pages with one card for each row of a list; the card has the name of the row.</summary>
    private static readonly Dictionary<string, string> CardsMadeInCode = new(StringComparer.Ordinal)
    {
        ["SetupSettings.razor"] = "(one card for each PC, with the name of the PC)",
        ["NotificationSettings.razor"] = "(one card for each target, with the name of the target)",
    };

    // T["id"]  or  T["id", T["inner"]]  or  T["id", something
    [GeneratedRegex("""^T\["(?<id>[\w.]+)"(?:\]|,\s*T\["(?<inner>[\w.]+)"\]\]|,)""")]
    private static partial Regex CardTitle();

    /// <summary>The nearest text id above the field that has a title (for a title made in code).</summary>
    private static string CardFromTextId(OptionFieldDescription field, IReadOnlyDictionary<string, string> strings)
    {
        var id = SettingsSearch.FieldPlaces.TryGetValue(field.Name, out var place) ? place + ".x" : field.TextId;
        for (var end = id.LastIndexOf('.'); end > 0; end = id.LastIndexOf('.', end - 1))
        {
            if (strings.TryGetValue(id[..end] + ".title", out var title) && title.Length > 0)
            {
                // A title with a place for a name ("Remote Mixer Agent — {0}") shows without it.
                return title.Replace(" — {0}", "", StringComparison.Ordinal).Replace("{0}", "…", StringComparison.Ordinal);
            }
        }

        return "";
    }

    private static string StartValue(OptionFieldDescription field)
    {
        if (field.Spec.Password)
        {
            return "(empty)";
        }

        object? owner;
        try
        {
            owner = Activator.CreateInstance(field.Property.DeclaringType!);
        }
        catch (MissingMethodException)
        {
            return "";
        }

        var value = field.Property.GetValue(owner);
        var shown = value switch
        {
            null => "(empty)",
            bool on => on ? "on" : "off",
            string s when s.Length == 0 => "(empty)",
            string s => "`" + s + "`",
            IFormattable number => "`" + number.ToString(null, CultureInfo.InvariantCulture) + "`",
            _ => "`" + value + "`",
        };
        if (field.RangeEndProperty is { } end)
        {
            shown += " to `" + Convert.ToString(end.GetValue(owner), CultureInfo.InvariantCulture) + "`";
        }

        return field.Spec.Suffix is { Length: > 0 } suffix && value is not bool && value is not string ? shown + " " + suffix : shown;
    }

    private static string Cell(string text)
        => text.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal).Trim();

    private static LanguagePack English()
    {
        var folder = Path.Combine(RepoRoot(), "src", "ProsimCompanion.App", "config", "lang", "en");
        var parts = Directory.EnumerateFiles(folder, "*.json").OrderBy(f => f, StringComparer.Ordinal).Select(f => LanguagePack.Load(f, "en")).ToList();
        return LanguagePack.Combine("en", parts, out _);
    }

    private static string RepoRoot()
        => Path.GetFullPath(Path.Combine(TestLocalizer.ShippedPackRoot(), "..", "..", "..", ".."));
}
