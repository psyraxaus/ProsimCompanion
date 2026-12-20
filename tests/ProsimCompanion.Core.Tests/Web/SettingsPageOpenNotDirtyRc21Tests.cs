using System.Reflection;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Tests.Configuration;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Web.Settings;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>rc.21, DM (rc.20 release check R2, seen with a demo settings file): the Audio
/// Control page showed "unsaved changes" when it was opened, with no edit. Cause: the page
/// tidied the names of the VoiceMeeter mapping dictionary AFTER the draft took its baseline,
/// so a settings file with names in another form ("Captain"), or with a name that is no ACP,
/// was dirty at once. A page that is opened is not dirty.</summary>
public sealed partial class SettingsPageOpenNotDirtyRc21Tests
{
    private static AudioOptions HandEdited() => new()
    {
        VoiceMeeterMappings =
        {
            ["Captain"] = [new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 2, isBus: false)],
            ["FIRSTOFFICER"] = [],
            ["bogus"] = [],
        },
    };

    [Fact]
    public void TheAudioDraft_OfAHandEditedFile_IsNotDirtyOnOpen_AndHasTheTidyNames()
    {
        var live = HandEdited();

        var draft = new OptionsDraft<AudioOptions>(() => live, AudioPageRules.NormalizeVoiceMeeterAcpNames);

        Assert.False(draft.IsDirty);
        Assert.Equal(["captain", "firstOfficer"], draft.Value.VoiceMeeterMappings.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(2, Assert.Single(draft.Value.VoiceMeeterMappings["captain"]).StripIndex);
        Assert.Equal(3, live.VoiceMeeterMappings.Count);   // the live options are not changed
    }

    /// <summary>What the page did before: the same rule after the load is an edit.</summary>
    [Fact]
    public void TheSameRule_AfterTheLoad_IsAnEdit_TheFaultOfRc20()
    {
        var live = HandEdited();
        var draft = new OptionsDraft<AudioOptions>(() => live);

        AudioPageRules.NormalizeVoiceMeeterAcpNames(draft.Value);

        Assert.True(draft.IsDirty);
    }

    [Fact]
    public void AnEdit_IsDirty_AndADiscard_IsNotDirty_WithTheTidyNamesAgain()
    {
        var live = HandEdited();
        var draft = new OptionsDraft<AudioOptions>(() => live, AudioPageRules.NormalizeVoiceMeeterAcpNames);

        draft.Value.VoiceMeeterMappings["captain"][0].StripIndex = 5;
        Assert.True(draft.IsDirty);

        draft.Reload();

        Assert.False(draft.IsDirty);
        Assert.Equal(["captain", "firstOfficer"], draft.Value.VoiceMeeterMappings.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(2, draft.Value.VoiceMeeterMappings["captain"][0].StripIndex);
    }

    [Fact]
    public void ASaveOfAnotherField_DoesNotWriteTheTidyNames_AndASaveOfTheMappingsWritesThem()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pc-opendirty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """{ "audio": { "runIntervalMs": 1000, "voiceMeeterMappings": { "Captain": [], "bogus": [] } } }""");
            var writer = new SettingsWriter(new JsonSettingsFile(path));
            var live = new AudioOptions { VoiceMeeterMappings = { ["Captain"] = [], ["bogus"] = [] } };
            var draft = new OptionsDraft<AudioOptions>(() => live, AudioPageRules.NormalizeVoiceMeeterAcpNames);

            Assert.False(writer.Save(draft));                       // nothing to save on open

            draft.Value.RunIntervalMs = 2000;
            Assert.True(writer.Save(draft));
            var text = File.ReadAllText(path);
            Assert.Contains("2000", text, StringComparison.Ordinal);
            Assert.Contains("\"Captain\"", text, StringComparison.Ordinal);   // the file's own names stay
            Assert.Contains("\"bogus\"", text, StringComparison.Ordinal);

            draft.Value.VoiceMeeterMappings["captain"].Add(new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 1, isBus: false));
            Assert.True(writer.Save(draft));
            text = File.ReadAllText(path);
            Assert.Contains("\"captain\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"Captain\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"bogus\"", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Each option section: a draft of its default values is not dirty (the JSON
    /// round trip of the clone gives the same JSON).</summary>
    [Fact]
    public void ADraftOfEachOptionSection_IsNotDirtyOnOpen()
    {
        var probe = typeof(SettingsPageOpenNotDirtyRc21Tests).GetMethod(nameof(DirtyOnOpen), BindingFlags.NonPublic | BindingFlags.Static)!;
        var checkedSections = 0;
        var dirty = new List<string>();
        foreach (var section in SettingsDefaultsWriterTests.CoreRegistry().Sections)
        {
            var type = section.OptionsType;
            if (!typeof(IOptionSection).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null)
            {
                continue;
            }

            checkedSections++;
            if ((bool)probe.MakeGenericMethod(type).Invoke(null, null)!)
            {
                dirty.Add(type.Name);
            }
        }

        Assert.True(checkedSections >= 20, $"only {checkedSections} option sections were found");
        Assert.True(dirty.Count == 0, "A draft of these sections is dirty when it is opened: " + string.Join(", ", dirty));
    }

    private static bool DirtyOnOpen<TOptions>()
        where TOptions : class, IOptionSection, new()
    {
        var live = new TOptions();
        return new OptionsDraft<TOptions>(() => live).IsDirty;
    }

    /// <summary>No page changes a draft while it opens: that is an edit, and the page opens
    /// with "unsaved changes". A rule that tidies the loaded values goes to
    /// <c>Draft(monitor, afterLoad)</c>. The guard reads the page sources (the pages need the
    /// whole app to render): the bodies of OnInitialized / OnParametersSet, and no method
    /// that these call.</summary>
    [Fact]
    public void NoSettingsPage_ChangesADraft_WhileItOpens()
    {
        var webRoot = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web");
        var found = new List<string>();
        var pages = 0;
        foreach (var file in Directory.EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("Draft(", StringComparison.Ordinal))
            {
                continue;
            }

            pages++;
            foreach (Match method in OpenMethod().Matches(text))
            {
                var body = Body(text, method.Index + method.Length - 1);
                foreach (Match write in DraftWrite().Matches(body))
                {
                    found.Add($"{Path.GetFileName(file)}: {write.Value.Trim()}");
                }
            }
        }

        Assert.True(pages >= 10, $"only {pages} pages with a draft were found");
        Assert.True(found.Count == 0, "These pages change a draft while they open (use Draft(monitor, afterLoad)): " + string.Join("; ", found));
    }

    [Theory]
    [InlineData("_audio.Value.RunIntervalMs = 5;", true)]
    [InlineData("_audio.Value.Names.Add(\"x\");", true)]
    [InlineData("Rules.Normalize(_audio.Value);", true)]
    [InlineData("Rules.Normalize(_audio.Value, _mixer.Value);", true)]
    [InlineData("_audio = Draft(AudioMonitor, Rules.Normalize);", false)]
    [InlineData("var on = _audio.Value.Enabled == true;", false)]
    [InlineData("_text = _audio.Value.Name;", false)]
    public void TheGuardsPattern_FindsAWrite_AndNotARead(string line, bool isWrite)
        => Assert.Equal(isWrite, DraftWrite().IsMatch(line));

    /// <summary>The text of the block that starts with the brace at <paramref name="open"/>.</summary>
    private static string Body(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{')
            {
                depth++;
            }
            else if (text[i] == '}' && --depth == 0)
            {
                return text[open..(i + 1)];
            }
        }

        return text[open..];
    }

    private static string RepoRoot()
        => Path.GetFullPath(Path.Combine(TestLocalizer.ShippedPackRoot(), "..", "..", "..", ".."));

    [GeneratedRegex(@"protected override (?:void|async Task|Task) (?:OnInitialized|OnInitializedAsync|OnParametersSet|OnParametersSetAsync)\(\)\s*\{")]
    private static partial Regex OpenMethod();

    // A value of a draft that is set, a collection of a draft that is changed, or a draft's
    // value handed to a method.
    [GeneratedRegex(@"\b_\w+\.Value\.[\w\.\[\]""]+\s*(?:=(?!=)|\+=|-=)|\b_\w+\.Value\.[\w\.]+\.(?:Add|AddRange|Remove|RemoveAt|RemoveAll|Clear|Insert|Sort)\(|[\(,]\s*_\w+\.Value\s*[,\)]")]
    private static partial Regex DraftWrite();
}
