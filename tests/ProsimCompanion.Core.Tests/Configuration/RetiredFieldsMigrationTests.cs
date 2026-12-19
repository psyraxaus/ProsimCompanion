using Microsoft.Extensions.Configuration;
using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Configuration;

/// <summary>
/// Settings version 5 (1.0.0-rc.20): the 18 old fields are gone from the options classes. A
/// settings.json that still has only the old fields must keep working: the migration moves
/// each value to the field that replaced it, and the options that the app binds from the
/// file have it. When the new field has a value, the old one is dropped and a note says so.
/// </summary>
public sealed class RetiredFieldsMigrationTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public RetiredFieldsMigrationTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "settings.json");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AFileWithOnlyTheOldFields_KeepsWorking_TheValuesAreInTheNewFields()
    {
        File.WriteAllText(_path, """
            {
              "configVersion": 4,
              "gsx": { "autoPca": true, "pcaMode": "", "autoGroundEquipment": true },
              "speech": {
                "pttKey": "", "pttJoystickDevice": 2, "pttJoystickButton": 5, "pttJoystickDeviceName": "Test Stick",
                "atcMuteKey": " RightCtrl ", "atcMuteJoystickDevice": null, "atcMuteJoystickButton": null, "atcMuteJoystickDeviceName": "",
                "pttBinding": { "kind": "", "key": "" },
                "volume": 80
              },
              "briefing": {
                "llmEnabled": true,
                "llmWakeOnLan": { "enabled": true, "macAddress": "AA-BB-CC-DD-EE-FF", "broadcastAddress": "192.0.2.255", "port": 7 }
              },
              "mixer": {
                "enabled": true, "host": " 192.0.2.10 ", "port": 5090, "token": "test-secret",
                "panelStrips": [3, 1], "panelBuses": [0],
                "mappings": [ { "channel": "vhf1", "agent": "" } ]
              }
            }
            """);
        var file = new JsonSettingsFile(_path);
        var notes = new List<string>();

        var previous = SettingsMigrator.Migrate(file, notes);

        Assert.Equal(4, previous);
        var gsx = Bind<GsxOptions>(GsxOptions.SectionName);
        Assert.Equal("always", gsx.PcaMode);
        Assert.True(gsx.AutoGroundEquipment);

        var speech = Bind<SpeechOptions>(SpeechOptions.SectionName);
        Assert.Equal("joystickButton", speech.PttBinding.Kind);
        Assert.Equal(2, speech.PttBinding.JoystickDevice);
        Assert.Equal(5, speech.PttBinding.Button);
        Assert.Equal("Test Stick", speech.PttBinding.JoystickDeviceName);
        Assert.Equal("keyboard", speech.AtcMuteBinding.Kind);
        Assert.Equal("RightCtrl", speech.AtcMuteBinding.Key);
        Assert.Equal(80, speech.Volume);

        var target = Assert.Single(Bind<WakeTargetsOptions>(WakeTargetsOptions.SectionName).Targets);
        Assert.Equal("Language-model PC", target.Name);
        Assert.True(target.Enabled);
        Assert.Equal("AA-BB-CC-DD-EE-FF", target.MacAddress);
        Assert.Equal("192.0.2.255", target.BroadcastAddress);
        Assert.Equal(7, target.Port);
        Assert.True(Bind<BriefingOptions>(BriefingOptions.SectionName).LlmEnabled);

        var mixer = Bind<MixerOptions>(MixerOptions.SectionName);
        Assert.True(mixer.Enabled);
        var agent = Assert.Single(mixer.Agents);
        Assert.Equal(MixerAgentOptions.LegacyName, agent.Name);
        Assert.True(agent.Enabled);
        Assert.Equal("192.0.2.10", agent.Host);
        Assert.Equal(5090, agent.Port);
        Assert.True(SecretProtector.TryUnprotect(agent.Token, out var token)); // the file holds it protected
        Assert.Equal("test-secret", token);
        Assert.Equal([3, 1], agent.PanelStrips);
        Assert.Equal([0], agent.PanelBuses);
        Assert.Same(agent, mixer.FindAgent(mixer.Mappings[0].Agent)); // a row with no agent name means the first agent

        // The old names are gone from the file, and each move has one note. No note has the token.
        var text = File.ReadAllText(_path);
        foreach (var old in new[] { "autoPca", "pttKey", "pttJoystick", "atcMuteKey", "atcMuteJoystick", "llmWakeOnLan", "\"host\": \" 192.0", "panelStrips\": [3, 1],\n    \"panelBuses" })
        {
            Assert.DoesNotContain(old, text, StringComparison.Ordinal);
        }

        Assert.Null(file.Read()["mixer"]!["host"]);
        Assert.Null(file.Read()["mixer"]!["token"]);
        Assert.Null(file.Read()["mixer"]!["panelStrips"]);
        Assert.Equal(6, notes.Count); // the backup line, then one for each move
        Assert.Contains("settings.json.v4.bak", notes[0], StringComparison.Ordinal);
        Assert.DoesNotContain(notes, note => note.Contains("test-secret", StringComparison.Ordinal));
        Assert.Contains(notes, note => note.Contains("gsx.pcaMode 'always'", StringComparison.Ordinal));
        Assert.Contains(notes, note => note.Contains("speech.pttBinding", StringComparison.Ordinal));
        Assert.Contains(notes, note => note.Contains("speech.atcMuteBinding", StringComparison.Ordinal));
        Assert.Contains(notes, note => note.Contains("wakeOnLan.targets", StringComparison.Ordinal));
        Assert.Contains(notes, note => note.Contains("mixer.agents", StringComparison.Ordinal));
    }

    [Fact]
    public void WhenTheNewFieldHasAValue_TheOldValueIsDropped_AndANoteSaysSo()
    {
        File.WriteAllText(_path, """
            {
              "configVersion": 4,
              "gsx": { "autoPca": true, "pcaMode": "onlyJetway" },
              "speech": {
                "pttKey": "F12",
                "pttBinding": { "kind": "keyboard", "key": "Space" },
                "atcMuteJoystickDevice": 1, "atcMuteJoystickButton": 4,
                "atcMuteBinding": { "kind": "keyboard", "key": "F11" }
              },
              "briefing": { "llmWakeOnLan": { "enabled": true, "macAddress": "aa:bb:cc:dd:ee:ff" } },
              "wakeOnLan": { "targets": [ { "name": "Model box", "enabled": false, "macAddress": "AA-BB-CC-DD-EE-FF" } ] },
              "mixer": { "host": "old-pc", "token": "old-secret", "agents": [ { "name": "PC1", "host": "pc1", "port": 5088 } ] }
            }
            """);
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        Assert.Equal("onlyJetway", Bind<GsxOptions>(GsxOptions.SectionName).PcaMode);
        var speech = Bind<SpeechOptions>(SpeechOptions.SectionName);
        Assert.Equal("Space", speech.PttBinding.Key);
        Assert.Equal("keyboard", speech.AtcMuteBinding.Kind);
        Assert.Equal("F11", speech.AtcMuteBinding.Key);
        var target = Assert.Single(Bind<WakeTargetsOptions>(WakeTargetsOptions.SectionName).Targets);
        Assert.Equal("Model box", target.Name);
        Assert.False(target.Enabled); // the pilot's own row is not changed
        var agent = Assert.Single(Bind<MixerOptions>(MixerOptions.SectionName).Agents);
        Assert.Equal("PC1", agent.Name);

        Assert.Equal(6, notes.Count);
        Assert.All(notes.Skip(1), note => Assert.Contains("is dropped", note, StringComparison.Ordinal));
        Assert.DoesNotContain(notes, note => note.Contains("old-secret", StringComparison.Ordinal));
        var text = File.ReadAllText(_path);
        Assert.DoesNotContain("autoPca", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pttKey", text, StringComparison.Ordinal);
        Assert.DoesNotContain("llmWakeOnLan", text, StringComparison.Ordinal);
        Assert.DoesNotContain("old-pc", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyAndAJoystickButton_BecomeOneBinding_TheButtonWins_AndTheNoteNamesTheKey()
    {
        File.WriteAllText(_path, """
            { "configVersion": 4, "speech": { "pttKey": "F12", "pttJoystickDevice": 0, "pttJoystickButton": 3,
                                              "atcMuteKey": "F11", "atcMuteJoystickButton": 2 } }
            """);
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        var speech = Bind<SpeechOptions>(SpeechOptions.SectionName);
        Assert.Equal("joystickButton", speech.PttBinding.Kind);
        Assert.Equal(0, speech.PttBinding.JoystickDevice);
        Assert.Equal(3, speech.PttBinding.Button);
        // A button with no device and no device name never matched: the key is the binding.
        Assert.Equal("keyboard", speech.AtcMuteBinding.Kind);
        Assert.Equal("F11", speech.AtcMuteBinding.Key);
        Assert.Contains(notes, note => note.Contains("speech.pttKey is dropped", StringComparison.Ordinal));
    }

    [Fact]
    public void OldFieldsWithNoValue_AreRemoved_WithNoNote_AndNoRowIsMade()
    {
        File.WriteAllText(_path, """
            {
              "configVersion": 4,
              "gsx": { "autoPca": false, "pcaMode": "" },
              "speech": { "pttKey": "", "pttJoystickDevice": null, "pttJoystickButton": null, "pttJoystickDeviceName": "",
                          "atcMuteKey": "", "atcMuteJoystickDevice": null, "atcMuteJoystickButton": null, "atcMuteJoystickDeviceName": "" },
              "briefing": { "llmWakeOnLan": { "enabled": false, "macAddress": "", "broadcastAddress": "255.255.255.255", "port": 9 } },
              "mixer": { "enabled": false, "host": "", "port": 5088, "token": "", "panelStrips": [], "panelBuses": [], "agents": [] }
            }
            """);
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        Assert.Contains("settings.json.v4.bak", Assert.Single(notes), StringComparison.Ordinal); // the backup line only
        Assert.Equal("", Bind<GsxOptions>(GsxOptions.SectionName).PcaMode);
        var speech = Bind<SpeechOptions>(SpeechOptions.SectionName);
        Assert.False(speech.PttBinding.IsSet);
        Assert.False(speech.AtcMuteBinding.IsSet);
        Assert.Empty(Bind<MixerOptions>(MixerOptions.SectionName).Agents);
        var root = new JsonSettingsFile(_path).Read();
        Assert.Null(root["wakeOnLan"]);
        Assert.Null(root["gsx"]!["autoPca"]);
        Assert.Null(root["briefing"]!["llmWakeOnLan"]);
        Assert.Null(root["mixer"]!["port"]);
    }

    [Fact]
    public void AWakeBlockThatWasOff_KeepsItsAddress_AsARowThatIsOff()
    {
        File.WriteAllText(_path, """
            { "configVersion": 4, "briefing": { "llmWakeOnLan": { "enabled": false, "macAddress": "AA:BB:CC:DD:EE:FF" } } }
            """);
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        var target = Assert.Single(Bind<WakeTargetsOptions>(WakeTargetsOptions.SectionName).Targets);
        Assert.False(target.Enabled);
        Assert.Equal("255.255.255.255", target.BroadcastAddress);
        Assert.Equal(9, target.Port);
        Assert.Equal(2, notes.Count);
    }

    [Fact]
    public void ANameInAnotherCase_IsFound_AsTheBinderFoundIt()
    {
        File.WriteAllText(_path, """{ "configVersion": 4, "Gsx": { "AutoPca": true }, "Speech": { "PttKey": "F12" } }""");

        SettingsMigrator.Migrate(new JsonSettingsFile(_path));

        Assert.Equal("always", Bind<GsxOptions>(GsxOptions.SectionName).PcaMode);
        Assert.Equal("F12", Bind<SpeechOptions>(SpeechOptions.SectionName).PttBinding.Key);
        Assert.DoesNotContain("AutoPca", File.ReadAllText(_path), StringComparison.Ordinal);
    }

    [Fact]
    public void ASecondStart_ChangesNothing()
    {
        File.WriteAllText(_path, """{ "configVersion": 4, "mixer": { "host": "old-pc", "port": 5090 } }""");
        var file = new JsonSettingsFile(_path);
        SettingsMigrator.Migrate(file);
        var after = File.ReadAllText(_path);
        var notes = new List<string>();

        var previous = SettingsMigrator.Migrate(file, notes);

        Assert.Equal(SettingsMigrator.CurrentVersion, previous);
        Assert.Empty(notes); // no step, no backup line
        Assert.Equal(after, File.ReadAllText(_path));
        Assert.Single(Bind<MixerOptions>(MixerOptions.SectionName).Agents);
    }

    [Fact]
    public void BeforeTheStep_TheFileIsCopiedOneTime_ToSettingsJsonV4Bak_AndTheFirstNoteNamesIt()
    {
        const string old = """{ "configVersion": 4, "gsx": { "autoPca": true } }""";
        File.WriteAllText(_path, old);
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        var backup = _path + ".v4.bak";
        Assert.Equal(old, File.ReadAllText(backup)); // the file as it was, with the old names
        Assert.Contains("settings.json.v4.bak", notes[0], StringComparison.Ordinal);
        Assert.Contains("gsx.pcaMode", notes[1], StringComparison.Ordinal);
    }

    [Fact]
    public void ABackupThatIsThere_IsNotWrittenAgain()
    {
        File.WriteAllText(_path + ".v4.bak", "the first backup");
        File.WriteAllText(_path, """{ "configVersion": 4, "gsx": { "autoPca": true } }""");
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        Assert.Equal("the first backup", File.ReadAllText(_path + ".v4.bak"));
        Assert.Equal("always", Bind<GsxOptions>(GsxOptions.SectionName).PcaMode); // the step still runs
        Assert.Contains("was there already", notes[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ANewInstallation_WithNoSettingsFile_GetsNoBackup()
    {
        var notes = new List<string>();

        SettingsMigrator.Migrate(new JsonSettingsFile(_path), notes);

        Assert.False(File.Exists(_path + ".v4.bak"));
        Assert.Empty(notes);
    }

    /// <summary>The 18 names: no options class has them, so nothing can read the old value.</summary>
    [Theory]
    [InlineData(typeof(GsxOptions), "AutoPca")]
    [InlineData(typeof(SpeechOptions), "PttKey")]
    [InlineData(typeof(SpeechOptions), "PttJoystickDevice")]
    [InlineData(typeof(SpeechOptions), "PttJoystickButton")]
    [InlineData(typeof(SpeechOptions), "PttJoystickDeviceName")]
    [InlineData(typeof(SpeechOptions), "AtcMuteKey")]
    [InlineData(typeof(SpeechOptions), "AtcMuteJoystickDevice")]
    [InlineData(typeof(SpeechOptions), "AtcMuteJoystickButton")]
    [InlineData(typeof(SpeechOptions), "AtcMuteJoystickDeviceName")]
    [InlineData(typeof(BriefingOptions), "LlmWakeOnLan")] // its four fields: enabled, macAddress, broadcastAddress, port
    [InlineData(typeof(MixerOptions), "Host")]
    [InlineData(typeof(MixerOptions), "Port")]
    [InlineData(typeof(MixerOptions), "Token")]
    [InlineData(typeof(MixerOptions), "PanelStrips")]
    [InlineData(typeof(MixerOptions), "PanelBuses")]
    public void TheOldField_IsGoneFromItsOptionsClass(Type options, string name)
        => Assert.Null(options.GetProperty(name));

    private T Bind<T>(string section)
        where T : new()
        => new ConfigurationBuilder().AddJsonFile(_path, optional: false).Build().GetSection(section).Get<T>() ?? new T();
}
