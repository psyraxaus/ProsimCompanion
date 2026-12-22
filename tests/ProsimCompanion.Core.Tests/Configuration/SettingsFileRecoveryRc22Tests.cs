using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Configuration;

/// <summary>
/// rc.22, EF (G1 of the rc.21 release check): a settings file that is not valid JSON does not
/// stop the start. The bad file of the check had a Windows path with one backslash.
/// </summary>
public sealed class SettingsFileRecoveryRc22Tests : IDisposable
{
    // The fault of the check: \U is no JSON escape. Line 3, as a pilot would write it by hand.
    private const string BadPathEscape = "{\n  \"prosim\": {\n    \"sdkDirectory\": \"C:\\Users\\Testair\\ProSim\"\n  }\n}";

    private static readonly DateTime Now = new(2026, 12, 22, 3, 15, 0, DateTimeKind.Utc);

    private readonly string _directory;
    private readonly string _path;

    public SettingsFileRecoveryRc22Tests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void TheBadFileOfTheCheck_StoppedTheFirstReadOfTheStart()
    {
        File.WriteAllText(_path, BadPathEscape);

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => new JsonSettingsFile(_path).Read());
    }

    [Fact]
    public void ABadFile_WithNoLastGoodCopy_IsMovedAside_AndTheAppStartsWithDefaults()
    {
        File.WriteAllText(_path, BadPathEscape);

        var result = SettingsFileRecovery.RecoverIfMalformed(_path, () => Now);

        Assert.NotNull(result);
        Assert.False(result.FromLastGood);
        Assert.Equal("settings.json.corrupt-20261222-031500.bak", result.CorruptCopyName);
        Assert.Equal(BadPathEscape, File.ReadAllText(Path.Combine(_directory, result.CorruptCopyName!)));
        Assert.False(File.Exists(_path));
        Assert.Empty(new JsonSettingsFile(_path).Read());
        Assert.StartsWith("line 3, position ", result.Error, StringComparison.Ordinal);
        Assert.Contains("default settings", result.Describe(), StringComparison.Ordinal);
        Assert.Contains(result.CorruptCopyName!, result.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain('\n', result.Describe());
    }

    [Fact]
    public void ABadFile_WithALastGoodCopy_StartsWithTheSettingsOfTheLastGoodStart()
    {
        File.WriteAllText(_path, """{ "webUi": { "port": 5333 } }""");
        Assert.True(SettingsFileRecovery.KeepLastGood(_path));
        File.WriteAllText(_path, BadPathEscape);

        var result = SettingsFileRecovery.RecoverIfMalformed(_path, () => Now);

        Assert.NotNull(result);
        Assert.True(result.FromLastGood);
        Assert.Equal(5333, (int?)new JsonSettingsFile(_path).Read()["webUi"]?["port"]);
        Assert.Equal(BadPathEscape, File.ReadAllText(Path.Combine(_directory, result.CorruptCopyName!)));
        Assert.Contains("last good start", result.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void ALastGoodCopy_ThatIsBadToo_IsNotUsed()
    {
        File.WriteAllText(_path + SettingsFileRecovery.LastGoodSuffix, "{ not json");
        File.WriteAllText(_path, BadPathEscape);

        var result = SettingsFileRecovery.RecoverIfMalformed(_path, () => Now);

        Assert.NotNull(result);
        Assert.False(result.FromLastGood);
        Assert.False(File.Exists(_path));
    }

    [Theory]
    [InlineData("[1, 2]")]
    [InlineData("\"text\"")]
    public void ATopLevelThatIsNoObject_IsABadFile(string text)
    {
        File.WriteAllText(_path, text);

        var result = SettingsFileRecovery.RecoverIfMalformed(_path, () => Now);

        Assert.NotNull(result);
        Assert.Equal("the top level is not a JSON object", result.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData("""{ "webUi": { "port": 5320 } }""")]
    public void AFileThatIsAbsentEmptyOrValid_IsNotTouched(string? text)
    {
        if (text is not null)
        {
            File.WriteAllText(_path, text);
        }

        Assert.Null(SettingsFileRecovery.RecoverIfMalformed(_path, () => Now));

        Assert.Equal(text is not null, File.Exists(_path));
        Assert.Equal(text is null ? 0 : 1, Directory.GetFiles(_directory).Length);
    }

    [Fact]
    public void KeepLastGood_DoesNotKeepABadOrAnEmptyFile_AndReplacesTheCopyOfBefore()
    {
        Assert.False(SettingsFileRecovery.KeepLastGood(_path)); // absent
        File.WriteAllText(_path, "");
        Assert.False(SettingsFileRecovery.KeepLastGood(_path));
        File.WriteAllText(_path, BadPathEscape);
        Assert.False(SettingsFileRecovery.KeepLastGood(_path));
        Assert.False(File.Exists(_path + SettingsFileRecovery.LastGoodSuffix));

        File.WriteAllText(_path, """{ "a": 1 }""");
        Assert.True(SettingsFileRecovery.KeepLastGood(_path));
        File.WriteAllText(_path, """{ "a": 2 }""");
        Assert.True(SettingsFileRecovery.KeepLastGood(_path));

        Assert.Equal("""{ "a": 2 }""", File.ReadAllText(_path + SettingsFileRecovery.LastGoodSuffix));
        Assert.False(File.Exists(_path + SettingsFileRecovery.LastGoodSuffix + ".tmp"));
    }

    [Fact]
    public void AtMostFiveCopiesOfBadFiles_StayInTheFolder_TheOldestGo()
    {
        for (var day = 1; day <= 7; day++)
        {
            File.WriteAllText(_path, BadPathEscape + new string(' ', day));
            Assert.NotNull(SettingsFileRecovery.RecoverIfMalformed(_path, () => new DateTime(2026, 12, day, 3, 15, 0, DateTimeKind.Utc)));
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json.v4.bak"), "{}");
        File.WriteAllText(_path, BadPathEscape);
        SettingsFileRecovery.RecoverIfMalformed(_path, () => Now);

        var kept = Directory.GetFiles(_directory, "settings.json.corrupt-*.bak").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            [
                "settings.json.corrupt-20261204-031500.bak", "settings.json.corrupt-20261205-031500.bak",
                "settings.json.corrupt-20261206-031500.bak", "settings.json.corrupt-20261207-031500.bak",
                "settings.json.corrupt-20261222-031500.bak",
            ],
            kept);
        Assert.Equal(SettingsFileRecovery.CorruptCopiesKept, kept.Count);
        Assert.True(File.Exists(Path.Combine(_directory, "settings.json.v4.bak")));
    }

    [Fact]
    public void ASaveOfTheRunningApp_RefreshesTheLastGoodCopy()
    {
        var running = new JsonSettingsFile(_path) { KeepLastGoodCopy = true };
        running.Update(root => JsonSettingsFile.GetOrCreateSection(root, "webUi")["port"] = 5333);
        running.Update(root => JsonSettingsFile.GetOrCreateSection(root, "webUi")["port"] = 5444);

        Assert.Equal(File.ReadAllText(_path), File.ReadAllText(_path + SettingsFileRecovery.LastGoodSuffix));

        // The hand edit after the save: the start has the save back.
        File.WriteAllText(_path, BadPathEscape);
        var result = SettingsFileRecovery.RecoverIfMalformed(_path, () => Now);

        Assert.True(result!.FromLastGood);
        Assert.Equal(5444, (int?)new JsonSettingsFile(_path).Read()["webUi"]?["port"]);
    }

    [Fact]
    public void ASettingsFileObject_WritesNoCopy_UnlessItIsTheOneOfTheRunningApp()
    {
        new JsonSettingsFile(_path).Update(root => root["a"] = 1);

        Assert.False(File.Exists(_path + SettingsFileRecovery.LastGoodSuffix));

        var registration = File.ReadAllText(Path.Combine(
            RepoRoot(), "src", "ProsimCompanion.Core", "DependencyInjection", "CoreServiceCollectionExtensions.cs"));
        Assert.Contains("new JsonSettingsFile(settingsFilePath) { KeepLastGoodCopy = true }", registration, StringComparison.Ordinal);
    }

    /// <summary>The start has no test rig (Program.Main): the order is pinned in the source.
    /// The recovery runs before the first reader, and the last good copy is taken after the
    /// secrets are protected and the defaults are written.</summary>
    [Fact]
    public void TheStart_RecoversBeforeItReadsTheFile_AndKeepsTheLastGoodCopyAfterTheProtection()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.App", "Program.cs"));
        var main = source[source.IndexOf("public static int Main", StringComparison.Ordinal)..];

        var recover = main.IndexOf("SettingsFileRecovery.RecoverIfMalformed(settingsPath)", StringComparison.Ordinal);
        var firstRead = main.IndexOf("EnsureAccessToken(settingsFile)", StringComparison.Ordinal);
        var protect = main.IndexOf("SecretProtector.EnsureProtected(settingsFile)", StringComparison.Ordinal);
        var defaults = main.IndexOf("SettingsDefaultsWriter.EnsureDefaults(", StringComparison.Ordinal);
        var keep = main.IndexOf("SettingsFileRecovery.KeepLastGood(settingsPath)", StringComparison.Ordinal);
        var banner = main.IndexOf("ConfigAreas.Settings", StringComparison.Ordinal);

        Assert.True(recover >= 0 && firstRead > recover, "the recovery is not before the first read");
        Assert.True(main.IndexOf("settingsFile.", StringComparison.Ordinal) > recover, "a reader is before the recovery");
        Assert.True(protect > firstRead && defaults > protect && keep > defaults, "the last good copy is not after the protection and the defaults");
        Assert.True(banner > keep, "the banner of the recovery is not reported");
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.sln"))
            && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
