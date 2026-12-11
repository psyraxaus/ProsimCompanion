using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// A held checklist through the real engine and router (EGLL→EFHK on rc.13, 2026-12-10:
/// 00:51:09Z hold at "Strobe"; 00:53:02Z "lineup checklist" → Lineup start AND Lineup
/// cancelled in the same second, the checklist ran again from its first line).
/// </summary>
public sealed class ChecklistHoldResumeTests : IAsyncDisposable
{
    private static readonly List<ChecklistDefinition> Definitions =
    [
        new()
        {
            Checklist = "Lineup",
            Items =
            [
                new() { Behavior = "acknowledge", Say = "Cabin", AcceptedPhrases = ["ready"], ConfirmCallout = "Cabin, ready" },
                new() { Behavior = "acknowledge", Say = "Strobe", AcceptedPhrases = ["on", "set"], ConfirmCallout = "Strobe, on" },
            ],
        },
        new()
        {
            Checklist = "Landing",
            Items = [new() { Behavior = "acknowledge", Say = "Gear", AcceptedPhrases = ["down"], ConfirmCallout = "Gear, down" }],
        },
        new()
        {
            // The shipped After Start line (rc.16: the icing note on the answered line).
            Checklist = "After Start",
            Items =
            [
                new()
                {
                    Behavior = "acknowledge", Say = "Anti Ice", System = "anti-ice",
                    AcceptedPhrases = ["as required", "set", "checked"], ConfirmCallout = "Anti ice, as required",
                },
            ],
        },
    ];

    /// <summary>The flow monitor's side of an answered line - silent unless a test sets it.</summary>
    private sealed class FakeLineCaution : ProsimCompanion.Speech.Monitoring.IChecklistLineCaution
    {
        public string? Caution { get; set; }

        public List<string> Started { get; } = [];

        public string? CautionFor(string? system) => system == "anti-ice" ? Caution : null;

        public void ChecklistStarted(string checklistName) => Started.Add(checklistName);
    }

    private readonly FakeLineCaution _caution = new();

    private readonly FakeRecognitionWindow _window = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly ChecklistService _checklists;
    private readonly UtteranceRouter _router;
    private readonly SpokenChecklistEngine _engine;

    public ChecklistHoldResumeTests()
    {
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var briefing = SpeechTestSupport.BriefingMonitor(new BriefingOptions());
        // Every subscription is a live mock: on a PC whose config folder holds a real "Lineup"
        // checklist the checklist service selects it and its timer reads the verify datarefs.
        var dataRefs = new Mock<IProsimDataRefs> { DefaultValue = DefaultValue.Mock }.Object;
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);

        _checklists = new ChecklistService(
            dataRefs, SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()), NullLogger<ChecklistService>.Instance);
        _router = new UtteranceRouter(
            new UtteranceInterpreter(speech),
            _checklists,
            new FailureMonitor(_arbiter, dataRefs, new FakePhaseSource(), _eventLog, NullLogger<FailureMonitor>.Instance),
            new VoiceFeatureRoster([]),
            _window,
            mic,
            _arbiter,
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new LlmHealthStore(),
            NullLogger<UtteranceRouter>.Instance)
        {
            DefinitionSource = () => Definitions,
        };
        _engine = new SpokenChecklistEngine(
            speech,
            _arbiter,
            _window,
            mic,
            _router,
            _checklists,
            dataRefs,
            new ControlMonitor(dataRefs, NullLogger<ControlMonitor>.Instance),
            new ControlSweepService(dataRefs, NullLogger<ControlSweepService>.Instance),
            new SpeechStatusStore(),
            _eventLog,
            NullLogger<SpokenChecklistEngine>.Instance,
            new MinimaCaptureDialogue(
                briefing, mic, new ArrivalMinimaStore(), _arbiter, _eventLog,
                NullLogger<MinimaCaptureDialogue>.Instance),
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new ProsimCompanion.Speech.Commands.SpokenTokenSource(
                dataRefs, briefing, NullLogger<ProsimCompanion.Speech.Commands.SpokenTokenSource>.Instance),
            lineCaution: _caution);
        _engine.Start();
    }

    public async ValueTask DisposeAsync()
    {
        _engine.Dispose();
        _checklists.Dispose();
        await CloseLog();
    }

    private bool _logClosed;

    private async Task CloseLog()
    {
        if (!_logClosed)
        {
            _logClosed = true;
            await _eventLog.DisposeAsync();
        }
    }

    private IChecklistRoutingHost Host => _engine;

    private string[] Spoken()
    {
        lock (_arbiter.Requests)
        {
            return [.. _arbiter.Requests.Select(r => r.Text)];
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "timed out waiting for " + what);
    }

    /// <summary>Runs Lineup to its "Strobe" line and holds it there.</summary>
    private async Task HoldLineupAtStrobe()
    {
        _window.Hear("lineup checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Cabin", "the Cabin line");
        _window.Hear("ready");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Strobe", "the Strobe line");
        _window.Hear("hold the checklist");
        await WaitUntil(() => Host.HeldItem?.Say == "Strobe", "the hold");
        Assert.Equal("Lineup", Host.ActiveChecklist);
    }

    private async Task<List<(string Phase, string? Name, string? How)>> VoiceEvents()
    {
        await CloseLog();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "checklist.voice")
            .Select(e => e.GetProperty("payload"))
            .Select(p => (
                p.GetProperty("phase").GetString()!,
                p.TryGetProperty("name", out var name) ? name.GetString() : null,
                p.TryGetProperty("how", out var how) ? how.GetString() : null))];
    }

    // EFHK 2026-12-11 (rc.15): After Start "Anti Ice - as required" was accepted in snow with
    // both engine anti-ice switches off.
    [Fact]
    public async Task AntiIce_AnsweredInIcingWithTheSwitchesOff_GetsTheCaution_InPlaceOfTheConfirmCallout()
    {
        _caution.Caution = "Engine anti-ice is off.";

        _window.Hear("after start checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Anti Ice", "the Anti Ice line");
        _window.Hear("as required");
        await WaitUntil(() => Spoken().Contains("After Start checklist complete."), "the end");

        Assert.Contains("Engine anti-ice is off.", Spoken());
        Assert.DoesNotContain("Anti ice, as required", Spoken());
        Assert.Equal(["After Start"], _caution.Started);
    }

    [Fact]
    public async Task AntiIce_WithNothingToSay_KeepsItsConfirmCallout()
    {
        _window.Hear("after start checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Anti Ice", "the Anti Ice line");
        _window.Hear("as required");
        await WaitUntil(() => Spoken().Contains("After Start checklist complete."), "the end");

        Assert.Contains("Anti ice, as required", Spoken());
        Assert.DoesNotContain("Engine anti-ice is off.", Spoken());
    }

    [Fact]
    public async Task HeldLineup_NamedAgain_ResumesAtStrobe_NoCancelNoSecondStart()
    {
        await HoldLineupAtStrobe();

        _window.Hear("lineup checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Strobe", "Strobe again");

        Assert.Contains("Resuming Lineup checklist, Strobe.", Spoken());
        _window.Hear("on");
        await WaitUntil(() => Spoken().Contains("Lineup checklist complete."), "the end");

        var spoken = Spoken();
        Assert.Single(spoken, s => s == "Lineup checklist.");   // the title once: no restart
        Assert.Single(spoken, s => s == "Cabin");                // the first line once
        Assert.DoesNotContain("Lineup checklist cancelled.", spoken);
        Assert.Equal(
            [("start", "Lineup", null), ("hold", "Lineup", null), ("resume", "Lineup", "checklist-name"), ("end", "Lineup", null)],
            await VoiceEvents());
    }

    [Theory]
    [InlineData("Continue checklist.")]
    [InlineData("continue the checklist")]
    [InlineData("resume the checklist")]
    [InlineData("resume checklist")]
    [InlineData("continue")]
    public async Task HeldLineup_EveryResumeForm_GoesOnAtStrobe(string heard)
    {
        await HoldLineupAtStrobe();

        _window.Hear(heard);
        await WaitUntil(() => Host.AwaitingItem?.Say == "Strobe", "Strobe again");

        var spoken = Spoken();
        Assert.Contains("Resuming.", spoken);
        Assert.DoesNotContain(spoken, s => s.Contains("did you mean", StringComparison.Ordinal));
        Assert.Equal(2, spoken.Count(s => s == "Strobe")); // challenged again after the hold
    }

    [Fact]
    public async Task HeldLineup_TheAnswerToStrobe_EndsTheHoldAndAnswersTheLine()
    {
        await HoldLineupAtStrobe();

        _window.Hear("Strobe on.");
        await WaitUntil(() => Spoken().Contains("Lineup checklist complete."), "the end");

        Assert.Contains("Strobe, on", Spoken());
        Assert.Contains(("resume", "Lineup", "line-answer"), await VoiceEvents());
    }

    [Fact]
    public async Task HeldLineup_ReallyReplaced_CancelledIsRecordedAndSpokenBeforeTheNewStart()
    {
        await HoldLineupAtStrobe();

        _window.Hear("landing checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear", "the Landing checklist");

        var spoken = Spoken().ToList();
        Assert.True(
            spoken.IndexOf("Lineup checklist cancelled.") >= 0
            && spoken.IndexOf("Lineup checklist cancelled.") < spoken.IndexOf("Landing checklist."),
            string.Join(" | ", spoken));

        var events = (await VoiceEvents()).Select(e => (e.Phase, e.Name)).ToList();
        Assert.Equal(
            [("start", "Lineup"), ("hold", "Lineup"), ("cancelled", "Lineup"), ("start", "Landing")],
            events.Take(4));
    }
}
