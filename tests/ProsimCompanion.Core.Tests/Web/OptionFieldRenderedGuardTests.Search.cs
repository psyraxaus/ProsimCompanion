using System.Text.RegularExpressions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Web.Components;
using ProsimCompanion.Web.Layout;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The settings search at field level (rc.20, B7): the index sends the pilot to a page for
/// each setting, and the page must have the setting. This part of the guard reads the Razor
/// pages (the same reader as the "is rendered" guard) and holds the two in step.
/// </summary>
public sealed partial class OptionFieldRenderedGuardTests
{
    /// <summary>One place where a page shows a setting: the file, and the names in the
    /// condition of the block around it (empty: the page shows it in every section), and the
    /// title expression of the card (<c>&lt;Section Title="@…"&gt;</c>) that holds it - null when
    /// it is in no card. The manual chapter of all settings reads the card from here.</summary>
    internal sealed record Shown(string File, string[] Sections, string? Card = null);

    [Fact]
    public void EverySettingOfTheSearch_LandsOnThePageThatShowsIt()
    {
        var shown = ShownSettings();
        var strings = LoadPack("en").Strings;
        var problems = new List<string>();
        foreach (var entry in SettingsSearch.Build(strings).Where(e => e.Field is not null))
        {
            if (!shown.TryGetValue(entry.Field!, out var places))
            {
                problems.Add($"{entry.Field}: no page has an <OptionField> or a <SettingAnchor> for it (search sends to {entry.Href})");
                continue;
            }

            var item = entry.Item!;
            var file = item.Component!.Name + ".razor";
            // A page can show one section of another component (Appearance & Units shows the
            // unit cards of AppSettings).
            var inside = EmbeddedSection().Matches(Markup(File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", file))))
                .Select(m => (File: m.Groups[1].Value + ".razor", Section: m.Groups[2].Value))
                .ToList();
            var onPage = places.Any(p =>
                (p.File == file && (p.Sections.Length == 0 || item.Section is null || p.Sections.Any(item.Renders)))
                || inside.Any(e => e.File == p.File && p.Sections.Contains(e.Section)));
            if (!onPage)
            {
                problems.Add($"{entry.Field}: search sends to {entry.Href} ({file}), the pages show it in "
                    + string.Join(", ", places.Select(p => $"{p.File}[{string.Join('|', p.Sections)}]").Distinct()));
            }
        }

        Assert.True(problems.Count == 0,
            "The settings search sends these settings to a page that does not show them. Give the setting a line in "
            + "SettingsSearch.FieldPlaces (or its card a line in BlockSections / BlockComponents):\n"
            + string.Join('\n', problems.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void EverySettingThatAPageShows_IsInTheSearch()
    {
        var indexed = SettingsSearch.Build(LoadPack("en").Strings)
            .Where(e => e.Field is not null).Select(e => e.Field!).ToHashSet(StringComparer.Ordinal);
        var missing = ShownSettings().Keys
            .Where(name => !indexed.Contains(name) && !SettingsSearch.NotASearchHit.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0,
            "A page shows these settings but the settings search has no entry for them (their texts name no card of a "
            + "settings page). Give each a line in SettingsSearch.FieldPlaces:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void EveryPlaceAndAliasOfTheSearch_NamesSomethingThatExists()
    {
        var strings = LoadPack("en").Strings;
        var fields = SettingsSearch.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var name in SettingsSearch.FieldPlaces.Keys.Concat(SettingsSearch.NotASearchHit).Where(n => !fields.Contains(n)))
        {
            problems.Add($"{name}: not a described setting");
        }

        foreach (var (id, names) in SettingsSearch.Aliases)
        {
            var exists = fields.Contains(id)
                || SettingsNav.AllItems.Any(i => i.Href == id)
                || strings.Keys.Any(k => k.StartsWith(id + ".", StringComparison.Ordinal));
            if (!exists)
            {
                problems.Add($"alias {id}: not a setting, not a page address and not a card of the packs");
            }

            if (names.Length == 0 || names.Any(string.IsNullOrWhiteSpace))
            {
                problems.Add($"alias {id}: an empty name");
            }
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    /// <summary>Setting name → where the pages show it (an OptionField line or a SettingAnchor).</summary>
    internal static Dictionary<string, List<Shown>> ShownSettings()
    {
        var optionTypes = typeof(OptionSectionRegistry).Assembly.GetTypes()
            .Where(t => t.IsClass)
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var shown = new Dictionary<string, List<Shown>>(StringComparer.Ordinal);
        var pages = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages");
        foreach (var file in Directory.EnumerateFiles(pages, "*.razor"))
        {
            var text = File.ReadAllText(file);
            var drafts = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (Match match in DraftDeclaration().Matches(text))
            {
                if (optionTypes.TryGetValue(match.Groups[1].Value, out var type))
                {
                    drafts[match.Groups[2].Value] = type;
                }
            }

            var markup = Markup(text);
            var conditions = SectionCondition().Matches(markup);
            var cards = CardOpen().Matches(markup);
            void Add(string name, int index)
            {
                var condition = conditions.LastOrDefault(c => c.Index < index);
                var sections = condition is null ? [] : QuotedName().Matches(condition.Value).Select(m => m.Groups[1].Value).ToArray();
                if (!shown.TryGetValue(name, out var places))
                {
                    shown[name] = places = [];
                }

                // The card: the last <Section> that opens before the field and is not closed before it.
                var card = cards.LastOrDefault(c => c.Index < index);
                var closed = card is null ? -1 : markup.LastIndexOf("</Section>", index, index - card.Index, StringComparison.Ordinal);
                places.Add(new Shown(Path.GetFileName(file), sections, card is not null && closed < 0 ? card.Groups[1].Value : null));
            }

            foreach (Match tag in OptionFieldTag().Matches(markup))
            {
                var bound = ForAttribute().Match(tag.Value);
                if (!bound.Success)
                {
                    continue;
                }

                var chain = bound.Groups[2].Value;
                var draft = DraftAttribute().Match(tag.Value);
                var item = ItemAttribute().Match(tag.Value);
                var property = draft.Success && drafts.TryGetValue(draft.Groups[1].Value, out var root) ? Resolve(root, chain)
                    : item.Success && ItemType(text, item.Groups[1].Value, drafts) is { } itemType ? Resolve(itemType, chain)
                    : null;
                if (property is not null && OptionFieldCatalog.Describe(property) is { } description)
                {
                    Add(description.Name, tag.Index);
                }
            }

            foreach (Match anchor in AnchorTag().Matches(markup))
            {
                Add(anchor.Groups[1].Value, anchor.Index);
            }
        }

        return shown;
    }

    /// <summary>The line that opens a section block of a page: at the start of a line, an
    /// <c>if</c> on Shows("x") or CurrentSection == "x" (also behind <c>else</c>).</summary>
    [GeneratedRegex(@"^@?(?:else\s+)?if\s*\([^\r\n]*(?:Shows\(|CurrentSection\b)[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex SectionCondition();

    [GeneratedRegex(@"""(\w+)""")]
    private static partial Regex QuotedName();

    /// <summary>The start of a card and the rest of its line from the title expression on.</summary>
    [GeneratedRegex(@"<Section\s+Title=""@([^\r\n]*)")]
    private static partial Regex CardOpen();

    [GeneratedRegex(@"<(\w+Settings)\s+Section=""(\w+)""")]
    private static partial Regex EmbeddedSection();

    [GeneratedRegex(@"<SettingAnchor\s+Name=""([\w\.]+)""")]
    private static partial Regex AnchorTag();
}
