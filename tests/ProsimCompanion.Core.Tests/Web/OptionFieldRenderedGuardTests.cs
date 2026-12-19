using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Localization;
using ProsimCompanion.Core.Tests.Configuration;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The second half of "every option has a web-UI control" (rc.20, CA). The flight of
/// 2026-12-18 found <c>sayIntentions.waitForAtcBeforeSpeaking</c>: the property had its
/// <c>[OptionField]</c> and its texts in seven languages, and no page rendered it —
/// <see cref="OptionFieldCompletenessTests"/> saw a described property and was content.
/// This guard reads the settings pages: every described property of every registered section
/// is named by an <c>&lt;OptionField For /&gt;</c> line (through its draft, or as a list row),
/// is the upper half of a rendered range row, or is in
/// <see cref="OptionFieldAllowList.NotAnOptionFieldLine"/> with a reason. A source scan and not
/// a render, because a page shows one section and one fold at a time.
/// </summary>
public sealed partial class OptionFieldRenderedGuardTests
{
    private static readonly string[] Languages = ["en", "de", "es", "fr", "ja", "ko", "nl"];

    /// <summary>One described property as the walk found it. <paramref name="Chain"/> is the
    /// property path from the section's options class (<c>Humanize.Tempo</c>); a list row's
    /// property has no chain and is matched by its declaring type.</summary>
    private sealed record Described(Type Root, string? Chain, OptionFieldDescription Field, string Path)
    {
        public string Name => Field.Name;

        public string Id => Chain is null ? ItemId(Field.Property) : $"{Root.Name}:{Chain}";
    }

    [Fact]
    public void EveryDescribedProperty_IsRenderedByAPage_OrIsOnTheAllowList()
    {
        var (rendered, unresolved) = RenderedIds();
        Assert.True(unresolved.Count == 0,
            "These <OptionField> lines could not be matched to an option property — the guard cannot see what they render:\n"
            + string.Join('\n', unresolved));

        var described = Walk().ToList();
        var missing = new List<string>();
        var stale = new List<string>();
        foreach (var found in described)
        {
            var isRendered = rendered.Contains(found.Id)
                || (found.Field.Kind == FieldKind.RangeUpper && rendered.Contains(SiblingId(found, found.Field.Spec.RangeStart!)));
            var allowed = OptionFieldAllowList.NotAnOptionFieldLine.ContainsKey(found.Name);
            if (!isRendered && !allowed)
            {
                missing.Add($"{found.Name}  ({found.Path})");
            }
            else if (isRendered && allowed)
            {
                stale.Add(found.Name);
            }
        }

        Assert.True(missing.Count == 0,
            "These options have an [OptionField] but no settings page renders them. Add an <OptionField For /> line to the "
            + "matching page, or name the property in OptionFieldAllowList.NotAnOptionFieldLine with the reason:\n"
            + string.Join('\n', missing.Distinct().OrderBy(n => n, StringComparer.Ordinal)));
        Assert.True(stale.Count == 0,
            "OptionFieldAllowList.NotAnOptionFieldLine names properties that an <OptionField> line renders now — drop them:\n"
            + string.Join('\n', stale.Distinct()));
    }

    [Fact]
    public void EveryAllowListEntry_NamesADescribedProperty_AndItsPageStillEditsIt()
    {
        var names = Walk().Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var pages = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages");
        var problems = new List<string>();
        foreach (var (name, entry) in OptionFieldAllowList.NotAnOptionFieldLine)
        {
            if (string.IsNullOrWhiteSpace(entry.Reason))
            {
                problems.Add($"{name}: no reason");
            }

            if (!names.Contains(name))
            {
                problems.Add($"{name}: not a described option property (renamed, removed, or its [OptionField] is gone)");
                continue;
            }

            if (entry.Page is null)
            {
                continue;
            }

            var file = Path.Combine(pages, entry.Page);
            var property = name[(name.IndexOf('.', StringComparison.Ordinal) + 1)..];
            if (!File.Exists(file))
            {
                problems.Add($"{name}: page {entry.Page} does not exist");
            }
            else if (!Regex.IsMatch(Markup(File.ReadAllText(file)), @"\." + Regex.Escape(property) + @"\b|\b" + Regex.Escape(property) + @"\b\s*""")
                     && !Regex.IsMatch(Markup(File.ReadAllText(file)), @"@bind-Value=""" + Regex.Escape(property) + @""""))
            {
                problems.Add($"{name}: {entry.Page} no longer names the property in its markup");
            }
        }

        Assert.True(problems.Count == 0, "OptionFieldAllowList.NotAnOptionFieldLine is out of step:\n" + string.Join('\n', problems));
    }

    /// <summary>Every text a described field shows — label, hint, fold, placeholder, tally,
    /// empty-list line, blank choice — exists in all seven shipped packs.</summary>
    [Fact]
    public void EveryDescribedProperty_HasItsTexts_InAllSevenPacks()
    {
        var packs = Languages.ToDictionary(code => code, LoadPack);
        var english = packs["en"];
        var problems = new List<string>();
        foreach (var found in Walk().Where(d => d.Field.Kind != FieldKind.RangeUpper))
        {
            var ids = OptionFieldTexts.Resolve(found.Field, english.Strings.ContainsKey);
            string?[] wanted = [ids.Label, ids.Hint, ids.More, ids.Placeholder, ids.Tally, ids.EmptyListHint, ids.BlankLabel];
            foreach (var id in wanted.Where(id => id is not null))
            {
                foreach (var (code, pack) in packs)
                {
                    if (!pack.Strings.ContainsKey(id!))
                    {
                        problems.Add($"{found.Name}: '{id}' is missing in the {code} pack");
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, "Field texts missing in a language pack:\n" + string.Join('\n', problems.Distinct()));
    }

    // ---- the pages ---------------------------------------------------------------------

    /// <summary>The ids of every property an <c>&lt;OptionField For /&gt;</c> line names, and the
    /// lines that could not be resolved.</summary>
    private static (HashSet<string> Rendered, List<string> Unresolved) RenderedIds()
    {
        var optionTypes = typeof(OptionSectionRegistry).Assembly.GetTypes()
            .Where(t => t.IsClass)
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rendered = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var webRoot = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web");
        foreach (var file in Directory.EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories))
        {
            var separator = Path.DirectorySeparatorChar;
            if (file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) || file.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            var drafts = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (Match match in DraftDeclaration().Matches(text))
            {
                if (optionTypes.TryGetValue(match.Groups[1].Value, out var type))
                {
                    drafts[match.Groups[2].Value] = type;
                }
            }

            foreach (Match tag in OptionFieldTag().Matches(Markup(text)))
            {
                var attributes = tag.Value;
                var bound = ForAttribute().Match(attributes);
                if (!bound.Success)
                {
                    continue; // an example inside a comment: <OptionField Draft For />
                }

                var chain = bound.Groups[2].Value;
                var where = $"{Path.GetFileName(file)}: {Regex.Replace(attributes, @"\s+", " ")}";
                var draft = DraftAttribute().Match(attributes);
                var item = ItemAttribute().Match(attributes);
                if (draft.Success && drafts.TryGetValue(draft.Groups[1].Value, out var root) && Resolve(root, chain) is not null)
                {
                    rendered.Add($"{root.Name}:{chain}");
                }
                else if (item.Success && ItemType(text, item.Groups[1].Value, drafts) is { } itemType && Resolve(itemType, chain) is { } property)
                {
                    rendered.Add(ItemId(property));
                }
                else
                {
                    unresolved.Add(where);
                }
            }
        }

        return (rendered, unresolved);
    }

    /// <summary>The element type of the list a row variable is taken from:
    /// <c>var gate = _sop.Value.ApproachGates[i];</c>.</summary>
    private static Type? ItemType(string text, string variable, Dictionary<string, Type> drafts)
    {
        foreach (Match match in Regex.Matches(text, @"var\s+" + Regex.Escape(variable) + @"\s*=\s*(\w+)\.Value\.([\w\.]+)\["))
        {
            if (drafts.TryGetValue(match.Groups[1].Value, out var root) && Resolve(root, match.Groups[2].Value) is { } list)
            {
                var type = list.PropertyType;
                return type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments()[0] : null;
            }
        }

        return null;
    }

    private static PropertyInfo? Resolve(Type type, string chain)
    {
        PropertyInfo? property = null;
        Type? current = type;
        foreach (var part in chain.Split('.'))
        {
            property = current?.GetProperty(part, BindingFlags.Public | BindingFlags.Instance);
            if (property is null)
            {
                return null;
            }

            current = property.PropertyType;
        }

        return property;
    }

    /// <summary>The page without its <c>@code</c> block and without Razor comments.</summary>
    private static string Markup(string text)
    {
        var code = CodeBlock().Match(text);
        var markup = code.Success ? text[..code.Index] : text;
        return RazorComment().Replace(markup, "");
    }

    private static string ItemId(PropertyInfo property) => $"item:{property.DeclaringType?.Name}.{property.Name}";

    private static string SiblingId(Described found, string sibling)
        => found.Chain is null
            ? $"item:{found.Field.Property.DeclaringType?.Name}.{sibling}"
            : $"{found.Root.Name}:{(found.Chain.Contains('.', StringComparison.Ordinal) ? found.Chain[..(found.Chain.LastIndexOf('.') + 1)] : "")}{sibling}";

    // ---- the options -------------------------------------------------------------------

    /// <summary>Every described property of every registered section. Unlike the completeness
    /// walk, a nested type is NOT reported once: two blocks of one type are two rows on a page
    /// (the two V-speed tolerances), and each must be rendered.</summary>
    private static IEnumerable<Described> Walk()
    {
        foreach (var section in SettingsDefaultsWriterTests.CoreRegistry().Sections)
        {
            foreach (var found in Walk(section.CreateDefaults(), section.OptionsType, "", section.SectionName, inItem: false, depth: 0))
            {
                yield return found;
            }
        }
    }

    private static IEnumerable<Described> Walk(object instance, Type root, string chain, string path, bool inItem, int depth)
    {
        if (depth > 6)
        {
            yield break;
        }

        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var childChain = chain.Length == 0 ? property.Name : $"{chain}.{property.Name}";
            var childPath = $"{path}.{char.ToLowerInvariant(property.Name[0])}{property.Name[1..]}";
            if (OptionFieldCatalog.Describe(property) is { } field)
            {
                yield return new Described(root, inItem ? null : childChain, field, childPath);
                continue;
            }

            var type = property.PropertyType;
            if (type == typeof(string) || type.IsValueType || typeof(IDictionary).IsAssignableFrom(type))
            {
                continue;
            }

            var value = property.GetValue(instance);
            if (value is IEnumerable)
            {
                var itemType = type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments()[0] : null;
                if (itemType is not null && IsOptionObject(itemType) && Activator.CreateInstance(itemType) is { } sample)
                {
                    foreach (var found in Walk(sample, root, "", childPath + "[]", inItem: true, depth + 1))
                    {
                        yield return found;
                    }
                }

                continue;
            }

            if (value is not null && IsOptionObject(value.GetType()))
            {
                foreach (var found in Walk(value, root, childChain, childPath, inItem, depth + 1))
                {
                    yield return found;
                }
            }
        }
    }

    private static bool IsOptionObject(Type type)
        => type.IsClass && type != typeof(string) && type.Namespace?.StartsWith("ProsimCompanion", StringComparison.Ordinal) is true;

    private static LanguagePack LoadPack(string code)
        => LanguagePack.Combine(
            code,
            Directory.EnumerateFiles(Path.Combine(TestLocalizer.ShippedPackRoot(), code), "*.json").OrderBy(f => f, StringComparer.Ordinal).Select(f => LanguagePack.Load(f, code)).ToList(),
            out _);

    private static string RepoRoot()
        => Path.GetFullPath(Path.Combine(TestLocalizer.ShippedPackRoot(), "..", "..", "..", ".."));

    [GeneratedRegex(@"OptionsDraft<(\w+)>\??\s+(\w+)")]
    private static partial Regex DraftDeclaration();

    // Lazy to the first "/>": a For lambda holds "=>", so "[^>]" would stop inside it.
    [GeneratedRegex(@"<OptionField\b.*?/>", RegexOptions.Singleline)]
    private static partial Regex OptionFieldTag();

    [GeneratedRegex(@"\bFor=""(\w+)\s*=>\s*\1\.([\w\.]+)""")]
    private static partial Regex ForAttribute();

    [GeneratedRegex(@"\bDraft=""@?(\w+)""")]
    private static partial Regex DraftAttribute();

    [GeneratedRegex(@"\bItem=""@?(\w+)""")]
    private static partial Regex ItemAttribute();

    [GeneratedRegex(@"^@code\b", RegexOptions.Multiline)]
    private static partial Regex CodeBlock();

    [GeneratedRegex(@"@\*.*?\*@", RegexOptions.Singleline)]
    private static partial Regex RazorComment();
}
