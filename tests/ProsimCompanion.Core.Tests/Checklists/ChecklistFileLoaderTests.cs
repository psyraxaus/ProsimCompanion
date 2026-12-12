using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Checklists;

/// <summary>
/// A checklist file that fails to parse keeps its last good copy (LGTS 2026-12-12 on rc.16:
/// the owner's edit of cockpit-preparation.json failed at the reload of 11:53:02 local, "1
/// file(s) failed to parse", and the Cockpit Preparation checklist was gone from voice).
/// </summary>
public sealed class ChecklistFileLoaderTests : IDisposable
{
    private const string Good = """
        {
          "checklist": "Cockpit Preparation",
          "order": 10,
          "items": [
            { "behavior": "acknowledge", "say": "Gear Pins and Covers", "expectedResponse": "REMOVED", "acceptedPhrases": [ "removed" ] }
          ]
        }
        """;

    private const string Edited = """
        {
          "checklist": "Cockpit Preparation",
          "order": 10,
          "items": [
            { "behavior": "acknowledge", "say": "Gear Pins and Covers", "expectedResponse": "REMOVED", "acceptedPhrases": [ "removed" ] },
            { "behavior": "acknowledge", "say": "Fuel Quantity", "expectedResponse": "CHECKED", "acceptedPhrases": [ "checked" ] }
          ]
        }
        """;

    // The edit as it was saved: a comma is missing between the two items.
    private const string Broken = """
        {
          "checklist": "Cockpit Preparation",
          "items": [
            { "behavior": "acknowledge", "say": "Gear Pins and Covers" }
            { "behavior": "acknowledge", "say": "Fuel Quantity" }
          ]
        }
        """;

    private const string GoodSet = """
        {
          "Name": "My Airline",
          "Sections": [ { "Title": "PRE START", "Items": [ { "Label": "CHOCKS", "Value": "REMOVED", "DataRef": null } ] } ]
        }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("pc-checklists-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // a watcher of a disposed service may still hold the folder for a moment
        }
    }

    private string File1 => Path.Combine(_folder, "cockpit-preparation.json");

    private string SetFile => Path.Combine(_folder, "sets", "my-airline.json");

    private ChecklistFileLoader Loader() => new(_folder, NullLogger.Instance);

    private static (List<ChecklistDefinition> Loaded, List<ChecklistFileProblem> Problems) Load(ChecklistFileLoader loader)
    {
        var problems = new List<ChecklistFileProblem>();
        return (loader.LoadDefaultSet(problems), problems);
    }

    // ---- The per-phase files ----

    [Fact]
    public void GoodThenBroken_KeepsTheLastGoodDefinition_AndReportsTheProblem()
    {
        var loader = Loader();
        File.WriteAllText(File1, Good);
        var first = Assert.Single(Load(loader).Loaded);

        File.WriteAllText(File1, Broken);
        var (loaded, problems) = Load(loader);

        Assert.Same(first, Assert.Single(loaded));
        var problem = Assert.Single(problems);
        Assert.Equal(File1, problem.File);
        Assert.Equal("Cockpit Preparation", problem.Checklist);
        Assert.True(problem.UsingLastGoodCopy);
        Assert.False(problem.IsSet);
        Assert.EndsWith(" — using the last good copy", problem.BannerMessage, StringComparison.Ordinal);
        Assert.Contains("LineNumber", problem.Message, StringComparison.Ordinal); // the parser's own message is kept
    }

    [Fact]
    public void BrokenAtTheFirstLoad_IsNotLoaded_AndReportsTheProblem()
    {
        File.WriteAllText(File1, Broken);

        var (loaded, problems) = Load(Loader());

        Assert.Empty(loaded);
        var problem = Assert.Single(problems);
        Assert.False(problem.UsingLastGoodCopy);
        Assert.Equal("Cockpit Preparation", problem.Checklist); // from the file name
        Assert.EndsWith(" — not loaded", problem.BannerMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AFixedFile_GivesTheNewDefinition_AndNoProblem()
    {
        var loader = Loader();
        File.WriteAllText(File1, Good);
        Load(loader);
        File.WriteAllText(File1, Broken);
        Load(loader);

        File.WriteAllText(File1, Edited);
        var (loaded, problems) = Load(loader);

        Assert.Empty(problems);
        Assert.Equal(2, Assert.Single(loaded).Items.Count);

        // And the fixed version is now the last good copy.
        File.WriteAllText(File1, Broken);
        Assert.Equal(2, Assert.Single(Load(loader).Loaded).Items.Count);
    }

    [Fact]
    public void ABrokenFile_DoesNotTouchTheOtherFiles()
    {
        var loader = Loader();
        File.WriteAllText(File1, Good);
        File.WriteAllText(Path.Combine(_folder, "before-start.json"), """{ "checklist": "Before Start", "order": 20, "items": [] }""");
        Load(loader);

        File.WriteAllText(File1, Broken);
        var (loaded, problems) = Load(loader);

        Assert.Equal(["Cockpit Preparation", "Before Start"], loaded.Select(d => d.Checklist));
        Assert.Single(problems);
    }

    [Fact]
    public void ADeletedFile_IsForgotten_AndDoesNotComeBackFromMemory()
    {
        var loader = Loader();
        File.WriteAllText(File1, Good);
        Load(loader);
        File.Delete(File1);
        Assert.Empty(Load(loader).Loaded);

        File.WriteAllText(File1, Broken);
        var (loaded, problems) = Load(loader);

        Assert.Empty(loaded);
        Assert.False(Assert.Single(problems).UsingLastGoodCopy);
    }

    [Theory]
    [InlineData(@"C:\x\cockpit-preparation.json", "Cockpit Preparation")]
    [InlineData("after_takeoff.json", "After Takeoff")]
    [InlineData("LANDING.json", "Landing")]
    public void NameFromFile_IsTheFileNameInWords(string file, string expected)
        => Assert.Equal(expected, ChecklistFileLoader.NameFromFile(file));

    // ---- The set files ----

    [Fact]
    public void ASetFile_GoodThenBroken_KeepsTheLastGoodSet_FixedIsNew_BrokenFirstIsNotLoaded()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "sets"));
        var loader = Loader();
        File.WriteAllText(SetFile, GoodSet);
        var problems = new List<ChecklistFileProblem>();
        var first = Assert.Single(loader.LoadSets(problems));
        Assert.Empty(problems);

        File.WriteAllText(SetFile, GoodSet.Replace("\"DataRef\": null }", "\"DataRef\": null", StringComparison.Ordinal));
        Assert.Same(first, Assert.Single(loader.LoadSets(problems)));
        var problem = Assert.Single(problems);
        Assert.True(problem.UsingLastGoodCopy);
        Assert.True(problem.IsSet);
        Assert.Equal("My Airline", problem.Checklist);

        problems.Clear();
        File.WriteAllText(SetFile, GoodSet.Replace("My Airline", "My Airline 2", StringComparison.Ordinal));
        Assert.Equal("My Airline 2", Assert.Single(loader.LoadSets(problems)).Name);
        Assert.Empty(problems);

        var other = Path.Combine(_folder, "sets", "other-set.json");
        File.WriteAllText(other, "{ not json");
        Assert.Single(loader.LoadSets(problems));
        problem = Assert.Single(problems);
        Assert.False(problem.UsingLastGoodCopy);
        Assert.Equal("Other Set", problem.Checklist);
    }

    // ---- The service: the web banner, and a running checklist ----

    private ChecklistService Service(ConfigProblemStore problems)
        => new(
            Mock.Of<IProsimDataRefs>(), SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()),
            NullLogger<ChecklistService>.Instance, problems, _folder);

    [Fact]
    public void Service_BrokenReload_KeepsTheChecklist_ReportsIt_AndAFixClearsIt()
    {
        File.WriteAllText(File1, Good);
        var store = new ConfigProblemStore();
        using var service = Service(store);
        var changed = 0;
        service.Changed += (_, _) => changed++;
        Assert.Empty(service.FileProblems);

        File.WriteAllText(File1, Broken);
        service.Reload();

        Assert.Equal("Cockpit Preparation", Assert.Single(service.Definitions(ChecklistService.DefaultSetName)).Checklist);
        Assert.True(Assert.Single(service.FileProblems).UsingLastGoodCopy);
        var banner = Assert.Single(store.Snapshot());
        Assert.Equal(ConfigAreas.Checklists, banner.Area);
        Assert.Equal(File1, banner.SourceFile);
        Assert.EndsWith(" — using the last good copy", banner.Message, StringComparison.Ordinal);
        Assert.True(changed >= 1);

        File.WriteAllText(File1, Edited);
        service.Reload();

        Assert.Empty(service.FileProblems);
        Assert.Empty(store.Snapshot());
        Assert.Equal(2, Assert.Single(service.Definitions(ChecklistService.DefaultSetName)).Items.Count);
    }

    [Fact]
    public void Service_BrokenAtStartup_IsNotLoaded_AndReported()
    {
        File.WriteAllText(File1, Broken);
        var store = new ConfigProblemStore();
        using var service = Service(store);

        Assert.Empty(service.Definitions(ChecklistService.DefaultSetName));
        Assert.False(Assert.Single(service.FileProblems).UsingLastGoodCopy);
        Assert.EndsWith(" — not loaded", Assert.Single(store.Snapshot()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Service_ARunningChecklist_SurvivesABrokenReloadOfItsOwnFile()
    {
        File.WriteAllText(File1, Good);
        using var service = Service(new ConfigProblemStore());
        service.Select("Cockpit Preparation");
        Assert.NotNull(service.ActiveView());

        File.WriteAllText(File1, Broken);
        service.Reload();

        // Until 2026-12-12 the definition was gone and the run with it.
        Assert.NotNull(service.ActiveView());
    }

    [Fact]
    public void Service_ARunningChecklist_SurvivesAReloadOfAnotherFile_AsBefore()
    {
        File.WriteAllText(File1, Good);
        using var service = Service(new ConfigProblemStore());
        service.Select("Cockpit Preparation");

        File.WriteAllText(Path.Combine(_folder, "before-start.json"), Broken.Replace("Cockpit Preparation", "Before Start", StringComparison.Ordinal));
        service.Reload();

        Assert.NotNull(service.ActiveView());
        Assert.False(Assert.Single(service.FileProblems).UsingLastGoodCopy);
    }
}
