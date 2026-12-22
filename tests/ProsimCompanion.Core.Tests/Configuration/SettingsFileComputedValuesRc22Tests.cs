using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Configuration;

/// <summary>
/// rc.22, EH: a value that the app computes is not a setting, and the app does not write it to
/// settings.json. Found at the release check of rc.22: the first start wrote
/// <c>steering.effectiveFollowMarginDegrees</c> (a read-only property of SteeringOptions that
/// gives the follow margin inside its range) when it added the new option defaults.
/// <para>
/// How a computed value is found: a public instance property that the program can read, that
/// has no public setter (an <c>init</c> setter counts as a setter), and whose type is one
/// value - a number, a bool, a text, an enum, a time, or the nullable form of one of those.
/// The configuration binder cannot set such a property, so a line for it in the file is never
/// read. A read-only property that holds a list, a dictionary or an object of settings is not
/// in this group: the binder fills it, so it is a setting and is written.
/// </para>
/// </summary>
public sealed class SettingsFileComputedValuesRc22Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"));

    public SettingsFileComputedValuesRc22Tests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void TheFollowMargin_TheCapWorksWith_IsNotWritten_WhenTheDefaultsAreAdded()
    {
        // The file of the release check: version 6 after the migration, the steering section
        // has the mode only.
        var file = new JsonSettingsFile(Path.Combine(_directory, "settings.json"));
        file.Update(root => root["steering"] = new JsonObject { ["msfsNosewheelSteering"] = "removeAbove130" });

        Assert.True(SettingsDefaultsWriter.EnsureDefaults(file, SettingsDefaultsWriterTests.CoreRegistry()));

        var steering = Assert.IsType<JsonObject>(file.Read()["steering"]);
        Assert.Equal("removeAbove130", (string?)steering["msfsNosewheelSteering"]);
        Assert.Equal(0.5, (double?)steering["followMarginDegrees"]);       // the setting is written
        Assert.False(steering.ContainsKey("effectiveFollowMarginDegrees"));
        Assert.DoesNotContain("effective", File.ReadAllText(file.Path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoComputedValue_OfAnySectionTheAppRegisters_IsWritten_WhenTheDefaultsAreAdded()
    {
        var registry = SettingsDefaultsWriterTests.CoreRegistry();
        var file = new JsonSettingsFile(Path.Combine(_directory, "all.json"));
        SettingsDefaultsWriter.EnsureDefaults(file, registry);
        var root = file.Read();

        var written = new List<string>();
        foreach (var section in registry.Sections)
        {
            var node = Assert.IsType<JsonObject>(root[section.SectionName]);
            written.AddRange(ComputedValues(section.OptionsType)
                .Where(property => node.ContainsKey(JsonName(property)))
                .Select(property => $"{section.SectionName}.{JsonName(property)}"));
        }

        Assert.True(written.Count == 0, "Computed values in settings.json (put [JsonIgnore] on them): " + string.Join(", ", written));
        Assert.Contains(registry.Sections, section => section.OptionsType == typeof(SteeringOptions));
    }

    /// <summary>The same for each options class of each ProsimCompanion project, and for each
    /// class of settings that one of them holds (in a property, a list or a dictionary), with
    /// the JSON form of the settings file.</summary>
    [Fact]
    public void NoComputedValue_OfAnyOptionsClass_IsInTheJsonOfTheSettingsFile()
    {
        var types = SettingsTypes();
        Assert.Contains(typeof(SteeringOptions), types);
        Assert.True(types.Count > 30, $"only {types.Count} classes of settings found");

        var written = new List<string>();
        var computed = 0;
        foreach (var type in types)
        {
            var node = JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, SettingsJson.FileOptions) as JsonObject;
            if (node is null)
            {
                continue;
            }

            foreach (var property in ComputedValues(type))
            {
                computed++;
                if (node.ContainsKey(JsonName(property)))
                {
                    written.Add($"{type.Name}.{property.Name}");
                }
            }
        }

        Assert.True(written.Count == 0, "Computed values in the JSON of the settings file (put [JsonIgnore] on them): " + string.Join(", ", written));
        Assert.True(computed > 0, "the test found no computed value at all - its detection is broken");
    }

    [Fact]
    public void TheDetection_TakesAReadOnlyValue_AndNotASetting()
    {
        var names = ComputedValues(typeof(Sample)).Select(property => property.Name).Order().ToArray();
        Assert.Equal(["Computed", "ComputedNullable", "PrivateSetter"], names);
    }

    private sealed class Sample
    {
        public double Setting { get; set; } = 1;
        public string InitOnly { get; init; } = "";
        public double Computed => Setting * 2;                             // found
        public int? ComputedNullable => null;                              // found
        public bool PrivateSetter { get; private set; }                    // found: the binder cannot set it
        public List<string> ListTheBinderFills { get; } = [];              // a setting
        public Dictionary<string, int> MapTheBinderFills { get; } = [];    // a setting
        public Sample? ObjectOfSettings => null;                           // not one value
        public static double Shared => 1;                                  // not an instance property
    }

    private static string JsonName(PropertyInfo property) => JsonNamingPolicy.CamelCase.ConvertName(property.Name);

    /// <summary>The rule of the class summary.</summary>
    private static IEnumerable<PropertyInfo> ComputedValues(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0
                && property.GetMethod is { IsPublic: true }
                && property.SetMethod is not { IsPublic: true }
                && IsOneValue(property.PropertyType));

    private static bool IsOneValue(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
            || type == typeof(TimeSpan) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(TimeOnly) || type == typeof(DateOnly) || type == typeof(Guid);
    }

    /// <summary>Each class with a name that ends in "Options" in each ProsimCompanion assembly
    /// the tests reference, and each class of the app that one of them holds.</summary>
    private static HashSet<Type> SettingsTypes()
    {
        var assemblies = typeof(SettingsFileComputedValuesRc22Tests).Assembly.GetReferencedAssemblies()
            .Where(name => name.Name!.StartsWith("ProsimCompanion.", StringComparison.Ordinal))
            .Select(Assembly.Load)
            .ToList();
        var found = new HashSet<Type>();
        var open = new Queue<Type>(assemblies.SelectMany(LoadableTypes)
            .Where(type => type.Name.EndsWith("Options", StringComparison.Ordinal)));
        while (open.Count > 0)
        {
            var type = open.Dequeue();
            if (!CanBeMade(type) || !found.Add(type))
            {
                continue;
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var held in Held(property.PropertyType))
                {
                    open.Enqueue(held);
                }
            }
        }

        return found;
    }

    /// <summary>The types of an assembly that load here: the ProSim project has types that need
    /// ProSimSDK.dll, which is never in the test folder.</summary>
    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partly)
        {
            return partly.Types.Where(type => type is not null)!;
        }
    }

    private static bool CanBeMade(Type type)
        => type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false }
            && type.Namespace?.StartsWith("ProsimCompanion.", StringComparison.Ordinal) == true
            && type.Namespace.Contains(".Configuration", StringComparison.Ordinal)
            && type.GetConstructor(Type.EmptyTypes) is not null;

    private static IEnumerable<Type> Held(Type type)
    {
        yield return type;
        if (type.IsArray)
        {
            yield return type.GetElementType()!;
        }

        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
        {
            foreach (var argument in type.GetGenericArguments())
            {
                yield return argument;
            }
        }
    }
}
