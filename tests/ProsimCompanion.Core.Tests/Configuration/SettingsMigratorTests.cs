using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Configuration;

public sealed class SettingsMigratorTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public SettingsMigratorTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "settings.json");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Migrate_MissingFile_CreatesVersionedFile()
    {
        var file = new JsonSettingsFile(_path);

        var previous = SettingsMigrator.Migrate(file);

        Assert.Equal(0, previous);
        Assert.Equal(SettingsMigrator.CurrentVersion, (int?)file.Read()["configVersion"]);
    }

    [Fact]
    public void Migrate_UnversionedFile_StampsAndPreservesContent()
    {
        File.WriteAllText(_path, """{ "prosim": { "host": "simpc" } }""");
        var file = new JsonSettingsFile(_path);

        var previous = SettingsMigrator.Migrate(file);

        Assert.Equal(0, previous);
        var root = file.Read();
        Assert.Equal(SettingsMigrator.CurrentVersion, (int?)root["configVersion"]);
        Assert.Equal("simpc", (string?)root["prosim"]?["host"]);
    }

    [Fact]
    public void Migrate_CurrentVersion_DoesNotRewriteFile()
    {
        var file = new JsonSettingsFile(_path);
        SettingsMigrator.Migrate(file);
        var firstWrite = File.GetLastWriteTimeUtc(_path);

        var previous = SettingsMigrator.Migrate(file);

        Assert.Equal(SettingsMigrator.CurrentVersion, previous);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(_path));
    }

    [Fact]
    public void MigrateV1_ConcurrentOrder_BecomesAfterCalledSteps_BoardingAfterAll()
    {
        File.WriteAllText(_path, """
            {
              "configVersion": 1,
              "gsx": {
                "departureServiceOrder": ["Refueling", "Catering", "Boarding"],
                "concurrentServices": true,
                "boardingAfter": []
              }
            }
            """);
        var file = new JsonSettingsFile(_path);

        SettingsMigrator.Migrate(file);

        var gsx = file.Read()["gsx"]!;
        var steps = gsx["departureServices"]!.AsArray();
        Assert.Equal(3, steps.Count);
        Assert.Equal("Refueling", (string?)steps[0]!["service"]);
        Assert.Equal("afterCalled", (string?)steps[0]!["activation"]);
        Assert.Equal("afterCalled", (string?)steps[1]!["activation"]);
        Assert.Equal("Boarding", (string?)steps[2]!["service"]);
        Assert.Equal("afterAllCompleted", (string?)steps[2]!["activation"]);
        Assert.Null(gsx["departureServiceOrder"]);
        Assert.Null(gsx["concurrentServices"]);
        Assert.Null(gsx["boardingAfter"]);
    }

    [Fact]
    public void MigrateV1_SequentialOrder_BecomesAfterPrevCompletedSteps()
    {
        File.WriteAllText(_path, """
            {
              "configVersion": 1,
              "gsx": {
                "departureServiceOrder": ["Refueling", "Catering"],
                "concurrentServices": false
              }
            }
            """);
        var file = new JsonSettingsFile(_path);

        SettingsMigrator.Migrate(file);

        var steps = file.Read()["gsx"]!["departureServices"]!.AsArray();
        Assert.Equal("afterPrevCompleted", (string?)steps[0]!["activation"]);
        Assert.Equal("afterPrevCompleted", (string?)steps[1]!["activation"]);
    }

    [Fact]
    public void MigrateV1_NoLegacyKeys_AddsNothing()
    {
        File.WriteAllText(_path, """{ "configVersion": 1, "gsx": { "enabled": true } }""");
        var file = new JsonSettingsFile(_path);

        SettingsMigrator.Migrate(file);

        var gsx = file.Read()["gsx"]!;
        Assert.Null(gsx["departureServices"]); // the defaults writer fills this in afterwards
        Assert.Equal(true, (bool?)gsx["enabled"]);
    }

    /// <summary>v3 → v4 (issue #232): the retired <c>speech.listeningTone</c> leaves the file;
    /// its neighbours stay.</summary>
    [Fact]
    public void MigrateV3_DropsListeningTone_KeepsTheRestOfSpeech()
    {
        File.WriteAllText(_path, """
            {
              "configVersion": 3,
              "speech": { "listeningTone": true, "outputDevice": "Headset", "intercomFilter": false }
            }
            """);
        var file = new JsonSettingsFile(_path);

        var previous = SettingsMigrator.Migrate(file);

        Assert.Equal(3, previous);
        var root = file.Read();
        Assert.Equal(SettingsMigrator.CurrentVersion, (int?)root["configVersion"]);
        var speech = root["speech"]!.AsObject();
        Assert.False(speech.ContainsKey("listeningTone"));
        Assert.Equal("Headset", (string?)speech["outputDevice"]);
        Assert.Equal(false, (bool?)speech["intercomFilter"]);
    }

    [Fact]
    public void MigrateV3_WithoutASpeechSection_OnlyStamps()
    {
        File.WriteAllText(_path, """{ "configVersion": 3, "prosim": { "host": "simpc" } }""");
        var file = new JsonSettingsFile(_path);

        SettingsMigrator.Migrate(file);

        var root = file.Read();
        Assert.Equal(SettingsMigrator.CurrentVersion, (int?)root["configVersion"]);
        Assert.Null(root["speech"]);
        Assert.Equal("simpc", (string?)root["prosim"]?["host"]);
    }
    // ---- v5 -> v6 (rc.22, EC): the steering switch becomes a choice ----

    [Fact]
    public void MigrateV5_TheSteeringSwitchOn_BecomesRemoveAbove130_AndTheFileOfBeforeIsKept()
    {
        File.WriteAllText(_path, """{ "configVersion": 5, "steering": { "removeHighSpeedNosewheelSteering": true }, "web": { "port": 5320 } }""");
        var before = File.ReadAllText(_path);
        var notes = new List<string>();

        var previous = SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        Assert.Equal(5, previous);
        var root = new JsonSettingsFile(_path).Read();
        Assert.Equal(6, (int?)root["configVersion"]);
        Assert.Equal("removeAbove130", (string?)root["steering"]!["msfsNosewheelSteering"]);
        Assert.Null(root["steering"]!["removeHighSpeedNosewheelSteering"]);
        Assert.Equal(5320, (int?)root["web"]!["port"]);
        Assert.Equal(before, File.ReadAllText(_path + SettingsMigrator.Version5BackupSuffix));
        Assert.Contains(notes, note => note.Contains("settings.json.v5.bak", StringComparison.Ordinal));
        Assert.Contains(notes, note => note.Contains("removeAbove130", StringComparison.Ordinal));
    }

    [Fact]
    public void MigrateV5_TheSteeringSwitchOff_IsRemoved_AndTheModeStaysOff()
    {
        File.WriteAllText(_path, """{ "configVersion": 5, "steering": { "removeHighSpeedNosewheelSteering": false } }""");

        SettingsMigrator.Migrate(new JsonSettingsFile(_path));

        var steering = new JsonSettingsFile(_path).Read()["steering"]!.AsObject();
        Assert.False(steering.ContainsKey("removeHighSpeedNosewheelSteering"));
        Assert.False(steering.ContainsKey("msfsNosewheelSteering")); // Off is the default
    }

    [Fact]
    public void MigrateV5_AChoiceThatIsThere_IsKept()
    {
        File.WriteAllText(_path, """{ "configVersion": 5, "steering": { "removeHighSpeedNosewheelSteering": true, "msfsNosewheelSteering": "followProsim" } }""");

        SettingsMigrator.Migrate(new JsonSettingsFile(_path));

        var steering = new JsonSettingsFile(_path).Read()["steering"]!.AsObject();
        Assert.Equal("followProsim", (string?)steering["msfsNosewheelSteering"]);
        Assert.False(steering.ContainsKey("removeHighSpeedNosewheelSteering"));
    }

    [Fact]
    public void MigrateV5_WithNoSteeringSection_OnlyStamps()
    {
        File.WriteAllText(_path, """{ "configVersion": 5, "web": { "port": 5320 } }""");

        SettingsMigrator.Migrate(new JsonSettingsFile(_path));

        var root = new JsonSettingsFile(_path).Read();
        Assert.Equal(6, (int?)root["configVersion"]);
        Assert.Null(root["steering"]);
    }

    [Fact]
    public void MigrateV4_TheSteeringSwitchOn_IsMovedToo_WithTheV4Copy()
    {
        File.WriteAllText(_path, """{ "configVersion": 4, "steering": { "removeHighSpeedNosewheelSteering": true } }""");

        SettingsMigrator.Migrate(new JsonSettingsFile(_path));

        Assert.Equal("removeAbove130", (string?)new JsonSettingsFile(_path).Read()["steering"]!["msfsNosewheelSteering"]);
        Assert.True(File.Exists(_path + SettingsMigrator.Version4BackupSuffix));
        Assert.False(File.Exists(_path + SettingsMigrator.Version5BackupSuffix));
    }

    /// <summary>The moved value binds: the name in the file is the name of the enum.</summary>
    [Theory]
    [InlineData("off", MsfsNosewheelSteeringMode.Off)]
    [InlineData("removeAbove130", MsfsNosewheelSteeringMode.RemoveAbove130)]
    [InlineData("followProsim", MsfsNosewheelSteeringMode.FollowProsim)]
    public void TheModeNameInTheFile_Binds(string name, MsfsNosewheelSteeringMode mode)
    {
        var configuration = Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder(), new Dictionary<string, string?> { ["steering:msfsNosewheelSteering"] = name }).Build();
        var options = new SteeringOptions();
        Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(configuration.GetSection("steering"), options);
        Assert.Equal(mode, options.MsfsNosewheelSteering);
    }
}
