using System.Collections;
using System.Reflection;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Localization;
using ProsimCompanion.Core.Tests.Configuration;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The fence that replaces "did I remember the control?" (candidate C3, owner rule 2026-08-14):
/// every editable option property on every registered section — nested blocks and list items
/// included — carries an <see cref="OptionFieldAttribute"/>, or is named below with the reason
/// it has no field. Every description must then resolve: its label (and any explicit hint or
/// fold) in the English pack, its choice list in the catalog or the page, its Browse… folder
/// list, and its disabled-when rule against a fresh instance. A new option without a
/// description fails here, not on a pilot's tablet.
/// </summary>
public sealed class OptionFieldCompletenessTests
{
    /// <summary>Properties deliberately without a field — the one allow-list file,
    /// <see cref="OptionFieldAllowList"/> (rc.20, CA).</summary>
    private static IReadOnlyDictionary<string, string> NotOnAPage => OptionFieldAllowList.NotOnAPage;

    private static LanguagePack English { get; } = LanguagePack.Combine(
        "en",
        Directory.EnumerateFiles(Path.Combine(TestLocalizer.ShippedPackRoot(), "en"), "*.json").OrderBy(f => f, StringComparer.Ordinal).Select(f => LanguagePack.Load(f, "en")).ToList(),
        out _);

    /// <summary>One editable property as the walk found it: on a fresh instance chain so the
    /// disabled-when rule can be evaluated.</summary>
    private sealed record Found(PropertyInfo Property, IReadOnlyList<object> OwnerChain)
    {
        public string Name => $"{Property.DeclaringType?.Name}.{Property.Name}";
    }

    [Fact]
    public void EveryEditableOptionProperty_HasADescription_OrIsNamedAsNotOnAPage()
    {
        var missing = new List<string>();
        var described = new HashSet<string>(StringComparer.Ordinal);
        foreach (var found in Walk())
        {
            if (OptionFieldCatalog.Describe(found.Property) is not null)
            {
                described.Add(found.Name);
            }
            else if (!IsExempt(found.Name))
            {
                missing.Add(found.Name);
            }
        }

        var stale = NotOnAPage.Keys
            .Where(entry => !entry.EndsWith(".*", StringComparison.Ordinal) && described.Contains(entry))
            .ToList();

        Assert.True(missing.Count == 0,
            "Every option a page edits is declared once on its property with [OptionField]; these have neither a description nor a reason in NotOnAPage:\n"
            + string.Join('\n', missing.Distinct().OrderBy(n => n, StringComparer.Ordinal)));
        Assert.True(stale.Count == 0, "NotOnAPage names properties that now have a description — drop them:\n" + string.Join('\n', stale));
    }

    [Fact]
    public void EveryDescription_ResolvesItsTexts_InTheEnglishPack()
    {
        var problems = new List<string>();
        foreach (var found in Walk())
        {
            if (OptionFieldCatalog.Describe(found.Property) is not { } description || description.Kind == FieldKind.RangeUpper)
            {
                continue;
            }

            var ids = OptionFieldTexts.Resolve(description, English.Strings.ContainsKey);
            Check(found.Name, "label", ids.Label);
            Check(found.Name, "hint", description.Spec.Hint);
            Check(found.Name, "more", description.Spec.More);
            Check(found.Name, "blank label", description.Spec.BlankLabel);
            Check(found.Name, "empty-list hint", description.Spec.EmptyListHint);
            if (description.Spec.Placeholder is { } literal && English.Strings.ContainsKey(description.TextId + ".placeholder"))
            {
                problems.Add($"{found.Name}: has both a literal placeholder ('{literal}') and a pack text at {description.TextId}.placeholder");
            }
        }

        Assert.True(problems.Count == 0, "Field descriptions and the en pack disagree:\n" + string.Join('\n', problems));

        void Check(string name, string what, string? id)
        {
            if (id is not null && !English.Strings.ContainsKey(id))
            {
                problems.Add($"{name}: {what} text id '{id}' is not in the en pack");
            }
        }
    }

    /// <summary>Owner report 2026-11-16: the LLM API key (and the SayIntentions manual one) were
    /// plain text fields, so a screenshot of the page showed the secret. A text field whose
    /// property is a secret by name must be a password input.</summary>
    [Fact]
    public void EverySecretTextField_IsAPasswordInput()
    {
        string[] secretEndings = ["ApiKey", "Token", "Password"];
        var shown = new List<string>();
        foreach (var found in Walk())
        {
            var spec = found.Property.GetCustomAttribute<OptionFieldAttribute>();
            if (spec is { Kind: FieldKind.Text, Password: false }
                && secretEndings.Any(ending => found.Property.Name.EndsWith(ending, StringComparison.Ordinal)))
            {
                shown.Add(found.Name);
            }
        }

        Assert.True(shown.Count == 0,
            "These secret fields are shown in clear text; add Password = true to their [OptionField]:\n"
            + string.Join('\n', shown.Distinct().OrderBy(n => n, StringComparer.Ordinal)));
    }

    [Fact]
    public void EveryDescription_NamesKnownChoiceLists_FolderLists_AndResolvableDependencies()
    {
        var problems = new List<string>();
        foreach (var found in Walk())
        {
            if (OptionFieldCatalog.Describe(found.Property) is not { } description)
            {
                continue;
            }

            if (description.Kind == FieldKind.Select && !FieldChoiceCatalog.IsKnown(description.Spec.Choices!))
            {
                problems.Add($"{found.Name}: choice list '{description.Spec.Choices}' is neither in FieldChoiceCatalog nor a known runtime list");
            }

            if (description.Spec.BrowseStartIn is { } folders && !BrowseFolders.IsKnown(folders))
            {
                problems.Add($"{found.Name}: BrowseStartIn '{folders}' is not an ExpectedFolders list");
            }

            if (description.Spec.BrowseStartIn is not null && !FieldValidation.Describe(description.Spec.TextKind).IsPath)
            {
                problems.Add($"{found.Name}: BrowseStartIn on a text kind without a Browse… dialog ({description.Spec.TextKind})");
            }

            try
            {
                _ = FieldDependency.AllHold(description.Dependencies, found.OwnerChain);
            }
            catch (InvalidOperationException ex)
            {
                problems.Add($"{found.Name}: {ex.Message}");
            }
        }

        Assert.True(problems.Count == 0, "Field descriptions name things that do not exist:\n" + string.Join('\n', problems));
    }

    /// <summary>The shipped default of a numeric field lies inside the bounds its input shows
    /// (rc.20, CA: twenty tuning constants got a field with a Min and some a Max). A default
    /// outside them would open the page with a value the browser marks as invalid. The bounds
    /// are input attributes only: no code clamps a stored value on load or on save, and a save
    /// writes only the values the pilot changed (<see cref="OptionsDraft{T}"/>).</summary>
    [Fact]
    public void EveryNumericDefault_LiesInsideItsMinAndMax()
    {
        var problems = new List<string>();
        foreach (var found in Walk())
        {
            if (OptionFieldCatalog.Describe(found.Property) is not { } description
                || description.Kind is not (FieldKind.Number or FieldKind.Range or FieldKind.RangeUpper))
            {
                continue;
            }

            // A RangeUpper carries no bounds of its own: its row uses the lower bound's.
            var spec = description.Kind == FieldKind.RangeUpper
                ? found.Property.DeclaringType!.GetProperty(description.Spec.RangeStart!)!.GetCustomAttribute<OptionFieldAttribute>()!
                : description.Spec;
            var value = Convert.ToDouble(found.Property.GetValue(found.OwnerChain[^1]), System.Globalization.CultureInfo.InvariantCulture);
            if (Bound(spec.Min) is { } min && value < min)
            {
                problems.Add($"{found.Name}: default {value} is below Min {spec.Min}");
            }

            if (Bound(spec.Max) is { } max && value > max)
            {
                problems.Add($"{found.Name}: default {value} is above Max {spec.Max}");
            }
        }

        Assert.True(problems.Count == 0, "Numeric defaults outside their field bounds:\n" + string.Join('\n', problems));

        static double? Bound(string? text)
            => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var bound) ? bound : null;
    }

    private static bool IsExempt(string name)
        => NotOnAPage.ContainsKey(name) || NotOnAPage.ContainsKey(name[..name.IndexOf('.', StringComparison.Ordinal)] + ".*");

    /// <summary>Every editable property of every registered section, with a fresh instance chain.</summary>
    private static IEnumerable<Found> Walk()
    {
        var seenTypes = new HashSet<Type>();
        foreach (var section in SettingsDefaultsWriterTests.CoreRegistry().Sections)
        {
            foreach (var found in Walk(section.CreateDefaults(), [], seenTypes))
            {
                yield return found;
            }
        }
    }

    private static IEnumerable<Found> Walk(object instance, IReadOnlyList<object> owners, HashSet<Type> seenTypes)
    {
        var type = instance.GetType();
        if (!seenTypes.Add(type))
        {
            yield break; // a shared nested type is reported once
        }

        var chain = owners.Append(instance).ToList();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var propertyType = property.PropertyType;
            var simple = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
            if (simple.IsPrimitive || simple.IsEnum || simple == typeof(string) || simple == typeof(decimal))
            {
                if (property.CanWrite && property.SetMethod?.IsPublic == true)
                {
                    yield return new Found(property, chain);
                }

                continue;
            }

            if (typeof(IDictionary).IsAssignableFrom(propertyType))
            {
                continue; // JSON-edited power-user structures
            }

            var value = property.GetValue(instance);
            if (value is IEnumerable items)
            {
                var itemType = propertyType.IsGenericType ? propertyType.GetGenericArguments()[0] : null;
                if (itemType is not null && IsOptionObject(itemType))
                {
                    // A list item is edited on its own: its rule chain starts at the item.
                    var sample = items.Cast<object?>().FirstOrDefault(i => i is not null) ?? Activator.CreateInstance(itemType);
                    if (sample is not null)
                    {
                        foreach (var found in Walk(sample, [], seenTypes))
                        {
                            yield return found;
                        }
                    }
                }

                continue;
            }

            if (value is not null && IsOptionObject(value.GetType()))
            {
                foreach (var found in Walk(value, chain, seenTypes))
                {
                    yield return found;
                }
            }
        }
    }

    private static bool IsOptionObject(Type type)
        => type.IsClass && type != typeof(string) && type.Namespace?.StartsWith("ProsimCompanion", StringComparison.Ordinal) is true;
}
