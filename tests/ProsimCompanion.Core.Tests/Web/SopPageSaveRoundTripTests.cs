using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.DependencyInjection;
using ProsimCompanion.Web.Settings;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The Flight Deck lines through the real save path (rc.20, B4): a draft over the bound
/// <c>sop</c> section, <see cref="SettingsWriter.Save"/> into settings.json, and a new bind of
/// that file with <c>AddOptionSection</c> - the path the page and the next start of the app
/// take. The callout and flow-check lines are plain inputs bound to the draft's object, so
/// nothing but this test says that their edits reach the file and come back.
/// </summary>
public sealed class SopPageSaveRoundTripTests : IDisposable
{
    private readonly string _directory;
    private readonly JsonSettingsFile _file;
    private readonly SettingsWriter _writer;

    public SopPageSaveRoundTripTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _file = new JsonSettingsFile(Path.Combine(_directory, "settings.json"));
        _writer = new SettingsWriter(_file);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>Binds the sop section from the file as the app does.</summary>
    private SopOptions Bind()
    {
        var builder = new ConfigurationBuilder();
        if (File.Exists(_file.Path))
        {
            builder.AddJsonFile(_file.Path, optional: false, reloadOnChange: false);
        }

        var services = new ServiceCollection();
        services.AddOptionSection<SopOptions>(builder.Build());
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<SopOptions>>().Value;
    }

    [Fact]
    public void ACalloutWording_AndAFlowCheckSwitch_AreSaved_AndComeBack()
    {
        var live = Bind();
        Assert.Equal("V one", live.V1.Text);
        Assert.False(live.FlowMonitor.BeaconOffEngineRunning.Enabled);
        var draft = new OptionsDraft<SopOptions>(() => live);
        Assert.False(draft.IsDirty);

        // What the two inputs of the page do: write into the draft's object.
        draft.Value.V1.Text = "vee one";
        draft.Value.FlowMonitor.BeaconOffEngineRunning.Enabled = true;
        draft.Value.FlowMonitor.BeaconOffEngineRunning.Priority = "low";
        draft.Value.HundredKnots.SpeedKt = 80;
        draft.Value.OneThousand.RaFt = 900;
        draft.Value.Weather.IsaDeviation.Enabled = false;

        Assert.True(draft.IsDirty);
        Assert.True(_writer.Save(draft));

        var root = _file.Read();
        Assert.Equal("vee one", (string?)root["sop"]?["v1"]?["text"]);
        Assert.Equal(true, (bool?)root["sop"]?["flowMonitor"]?["beaconOffEngineRunning"]?["enabled"]);

        var back = Bind();
        Assert.Equal("vee one", back.V1.Text);
        Assert.True(back.V1.Enabled);
        Assert.True(back.FlowMonitor.BeaconOffEngineRunning.Enabled);
        Assert.Equal("low", back.FlowMonitor.BeaconOffEngineRunning.Priority);
        Assert.Equal("beacon", back.FlowMonitor.BeaconOffEngineRunning.Text);
        Assert.Equal(80, back.HundredKnots.SpeedKt);
        Assert.Equal(900, back.OneThousand.RaFt);
        Assert.False(back.Weather.IsaDeviation.Enabled);
        // What was not touched keeps its default.
        Assert.Equal("rotate", back.Rotate.Text);
        Assert.True(back.FlowMonitor.GearStillDown.Enabled);
    }

    [Fact]
    public void ARemovedAltitudeLine_StaysRemoved_AndNoDefaultLineComesBack()
    {
        var live = Bind();
        Assert.Equal([10_000, 18_000], live.AltitudeCallouts.Select(c => c.AtFt));
        var draft = new OptionsDraft<SopOptions>(() => live);

        var transition = draft.Value.AltitudeCallouts.Single(c => c.AtFt == 18_000);
        Assert.True(SopPageRules.RemoveAltitudeCallout(draft.Value, transition));
        Assert.True(_writer.Save(draft));

        var back = Bind();
        var only = Assert.Single(back.AltitudeCallouts);
        Assert.Equal(10_000, only.AtFt);
        Assert.Equal("ten thousand", only.Text);

        // A second save of the bound state changes nothing, and the line is still gone.
        var again = new OptionsDraft<SopOptions>(() => back);
        again.Value.AltitudeCallouts[0].Text = "one zero thousand";
        Assert.True(_writer.Save(again));
        var last = Assert.Single(Bind().AltitudeCallouts);
        Assert.Equal("one zero thousand", last.Text);
    }

    /// <summary>The trap the rule is for: an empty list in settings.json gives the binder no
    /// entry, and the section gets its default lines back. This pins the trap itself, so the
    /// rule is not removed as needless.</summary>
    [Fact]
    public void AnEmptyList_ComesBackAsTheDefaults_SoTheLastLineIsNeverRemoved()
    {
        var live = Bind();
        var draft = new OptionsDraft<SopOptions>(() => live);
        draft.Value.AltitudeCallouts.Clear();   // not possible on the page
        draft.Value.ApproachGates.Clear();
        Assert.True(_writer.Save(draft));

        var back = Bind();
        Assert.Equal(SopOptions.DefaultAltitudeCallouts.Count, back.AltitudeCallouts.Count);
        Assert.Equal(SopOptions.DefaultApproachGates.Count, back.ApproachGates.Count);
    }

    [Fact]
    public void TheLastLine_OfATableThatCanBeEmptied_IsNotRemoved()
    {
        var sop = new SopOptions();

        Assert.True(SopPageRules.RemoveAltitudeCallout(sop, sop.AltitudeCallouts[1]));
        Assert.False(SopPageRules.CanRemove(sop.AltitudeCallouts));
        Assert.False(SopPageRules.RemoveAltitudeCallout(sop, sop.AltitudeCallouts[0]));
        Assert.Single(sop.AltitudeCallouts);

        Assert.True(SopPageRules.RemoveApproachGate(sop, sop.ApproachGates[1]));
        Assert.False(SopPageRules.RemoveApproachGate(sop, sop.ApproachGates[0]));
        Assert.Single(sop.ApproachGates);
    }

    /// <summary>The page against the rule: each Remove button of a Flight Deck table goes
    /// through SopPageRules and is disabled on the last line; the flap placard table has no
    /// Remove and no Add (five fixed lever positions), so it cannot be emptied.</summary>
    [Fact]
    public void ThePage_UsesTheRule_ForEachTableThatCanBeEmptied()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", "SpeechSettings.razor"));

        Assert.Contains("""disabled="@(!SopPageRules.CanRemove(_sop.Value.AltitudeCallouts))" """.TrimEnd(), page, StringComparison.Ordinal);
        Assert.Contains("SopPageRules.RemoveAltitudeCallout(_sop.Value, altitude)", page, StringComparison.Ordinal);
        Assert.Contains("""disabled="@(!SopPageRules.CanRemove(_sop.Value.ApproachGates))" """.TrimEnd(), page, StringComparison.Ordinal);
        Assert.Contains("=> SopPageRules.RemoveApproachGate(_sop.Value, gate);", page, StringComparison.Ordinal);
        // No other way to take a line out of a sop list.
        Assert.DoesNotContain("AltitudeCallouts.Remove", page, StringComparison.Ordinal);
        Assert.DoesNotContain("AltitudeCallouts.Clear", page, StringComparison.Ordinal);
        Assert.DoesNotContain("ApproachGates.Remove", page, StringComparison.Ordinal);
        Assert.DoesNotContain("ApproachGates.Clear", page, StringComparison.Ordinal);
        Assert.DoesNotContain("FlapPlacards.Remove", page, StringComparison.Ordinal);
        Assert.DoesNotContain("FlapPlacards.Add", page, StringComparison.Ordinal);
        Assert.DoesNotContain("FlapPlacards.Clear", page, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
