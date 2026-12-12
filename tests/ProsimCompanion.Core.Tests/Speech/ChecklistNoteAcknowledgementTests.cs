using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// "Noted." and "Okay." after the tech-log note on a checklist line (LGTS 2026-12-12 on rc.16,
/// FIN1898: 23:05:35Z FO "Gear Pins and Covers - note, open tech log item: Hydraulic weep, left
/// main landing gear strut."; 23:05:38Z "Noted." and 23:05:42Z "Okay." were voice.unmatched
/// not-an-answer, "Didn't catch that."; 23:05:49Z "Gear pins and covers, removed" accepted).
/// Through the real engine, router and tech log.
/// </summary>
public sealed class ChecklistNoteAcknowledgementTests : IAsyncDisposable
{
    private static readonly List<ChecklistDefinition> Definitions =
    [
        new()
        {
            Checklist = "Cockpit Preparation",
            Items =
            [
                new() { Behavior = "acknowledge", Say = "Gear Pins and Covers", System = "gear", AcceptedPhrases = ["removed"], ConfirmCallout = "Gear pins and covers, removed" },
                new() { Behavior = "acknowledge", Say = "Fuel Quantity", System = "fuel", AcceptedPhrases = ["checked", "okay"], ConfirmCallout = "Fuel quantity, checked" },
            ],
        },
    ];

    private const string Challenge = "Gear Pins and Covers — note, open tech log item: Hydraulic weep, left main landing gear strut.";

    private readonly string _dir = Directory.CreateTempSubdirectory("pc-note-ack-").FullName;
    private readonly FakeRecognitionWindow _window = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly UnmatchedUtteranceStore _unmatched = new();

    // The note is off by default since 2026-12-12 (owner decision); these tests are about
    // the pilot who turns it on. The two default tests at the end set it back.
    private readonly TechLogOptions _techLogSettings = new() { FlagChecklistItems = true };
    private readonly TechLogService _techLog;
    private readonly ChecklistService _checklists;
    private readonly SpokenChecklistEngine _engine;

    public ChecklistNoteAcknowledgementTests()
    {
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var briefing = SpeechTestSupport.BriefingMonitor(new BriefingOptions());
        var dataRefs = new Mock<IProsimDataRefs> { DefaultValue = DefaultValue.Mock }.Object;
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);
        _techLogSettings.Path = Path.Combine(_dir, "techlog.json");
        var techLogOptions = OptionsSupport.Monitor(_techLogSettings);
        _techLog = new TechLogService(techLogOptions, _eventLog, new FakePhaseSource(), NullLogger<TechLogService>.Instance, new TestTimeProvider());
        _techLog.Start();
        _techLog.RaiseDefect(_techLog.NewDraft("walkaround:hydraulic-weep", "Hydraulic weep, left main landing gear strut", MelCategory.C));

        _checklists = new ChecklistService(
            dataRefs, SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()), NullLogger<ChecklistService>.Instance);
        var router = new UtteranceRouter(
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
            NullLogger<UtteranceRouter>.Instance,
            unmatched: new UnmatchedUtteranceTracker(speech, _unmatched, _eventLog, NullLogger<UnmatchedUtteranceTracker>.Instance),
            eventLog: _eventLog)
        {
            DefinitionSource = () => Definitions,
        };
        _engine = new SpokenChecklistEngine(
            speech,
            _arbiter,
            _window,
            mic,
            router,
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
            techLog: _techLog,
            techLogOptions: techLogOptions);
        _engine.Start();
    }

    public async ValueTask DisposeAsync()
    {
        _engine.Dispose();
        _checklists.Dispose();
        _techLog.Dispose();
        await CloseLog();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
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

    private async Task StartAtGearPins()
    {
        _window.Hear("cockpit preparation checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers", "the Gear Pins line");
        Assert.Contains(Challenge, Spoken());
        Assert.True(Host.NoteSpokenOnAwaitingItem);
    }

    // The flight's own sequence: "Noted.", "Okay.", then the answer.
    [Fact]
    public async Task NotedAndOkay_AfterTheNote_GetTheChallengeAgain_AndNeverCompleteTheLine()
    {
        await StartAtGearPins();

        _window.Hear("Noted.");
        await WaitUntil(() => Spoken().Count(s => s == "Gear Pins and Covers") == 1, "the challenge again after Noted");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers" && _window.WindowOpen, "the line waiting again");

        _window.Reject("Okay.");                               // the recogniser's reject path, as for a word outside the grammar
        await WaitUntil(() => Spoken().Count(s => s == "Gear Pins and Covers") == 2, "the challenge again after Okay");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers" && _window.WindowOpen, "the line waiting again");

        Assert.DoesNotContain(Spoken(), s => s.Contains("catch", StringComparison.OrdinalIgnoreCase) || s.Contains("say again", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(_unmatched.Snapshot().Recent);
        Assert.DoesNotContain("Gear pins and covers, removed", Spoken());

        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the next line");
        Assert.Contains("Gear pins and covers, removed", Spoken());

        await CloseLog();
        var events = File.ReadAllLines(_eventLog.Path).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var acks = events.Where(e => e.GetProperty("type").GetString() == "checklist.note-acknowledged").Select(e => e.GetProperty("payload")).ToList();
        Assert.Equal(["Noted.", "Okay."], acks.Select(a => a.GetProperty("heard").GetString()));
        Assert.All(acks, a => Assert.Equal("Gear Pins and Covers", a.GetProperty("item").GetString()));
        // Once per run: the challenge after the acknowledgement has no second note.
        Assert.Equal(1, Spoken().Count(s => s == Challenge));
    }

    [Theory]
    [InlineData("Copy.")]
    [InlineData("Roger.")]
    [InlineData("Understood.")]
    [InlineData("Copy that.")]
    [InlineData("Okay, noted.")]
    [InlineData("Noted, thanks.")]
    public async Task EveryAcknowledgementForm_GetsTheChallengeAgain(string heard)
    {
        await StartAtGearPins();

        _window.Hear(heard);

        await WaitUntil(() => Spoken().Contains("Gear Pins and Covers"), "the challenge again");
        Assert.Equal("Gear Pins and Covers", Host.AwaitingItem?.Say);
    }

    [Fact]
    public async Task OnALineWithoutANote_OkayIsNotAnAcknowledgement()
    {
        await StartAtGearPins();
        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        Assert.False(Host.NoteSpokenOnAwaitingItem);

        _window.Hear("Noted.");                                // no note on this line: the old way

        await WaitUntil(() => _unmatched.Snapshot().Recent.Count == 1, "the unmatched record");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity" && _window.WindowOpen, "the line waiting again");
        Assert.Equal(1, Spoken().Count(s => s == "Fuel Quantity"));   // no challenge again: the miss flow answered
        Assert.DoesNotContain("Fuel quantity, checked", Spoken());
    }

    [Fact]
    public async Task AWordTheLineAccepts_IsItsAnswer_NotAnAcknowledgement()
    {
        // "okay" is an accepted answer of the second line here; with a note on it the answer still wins.
        _techLog.RaiseDefect(new TechLogDefect { Id = "def-fuel", Title = "Fuel quantity indication intermittent", System = "fuel", Status = DefectStatus.Deferred });
        await StartAtGearPins();
        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        Assert.True(Host.NoteSpokenOnAwaitingItem);

        _window.Hear("okay");

        await WaitUntil(() => Spoken().Contains("Fuel quantity, checked"), "the line completed by its own answer");
    }

    [Theory]
    [InlineData("noted", true)]
    [InlineData("okay", true)]
    [InlineData("ok", true)]
    [InlineData("copy", true)]
    [InlineData("roger", true)]
    [InlineData("understood", true)]
    [InlineData("roger that", true)]
    [InlineData("okay removed", false)]                        // an answer for the line to judge
    [InlineData("roger set", false)]
    [InlineData("noted gear down", false)]
    [InlineData("okay skip", false)]
    [InlineData("copy the weather", false)]
    [InlineData("not noted", false)]
    [InlineData("", false)]
    public void TheWholeUtterance_OrNothing(string normalized, bool acknowledgement)
        => Assert.Equal(acknowledgement, ChecklistNoteAcknowledgement.IsAcknowledgement(normalized));

    // ---- No tech-log notes on checklist lines by default (owner decision 2026-12-12, after
    // LGTS-EFHK on rc.16: the hydraulic weep was noted on Gear Pins at each Cockpit
    // Preparation restart, at Before Start, on After Takeoff "Landing Gear" and on Landing
    // "Landing gear, down" - six times, beside the tech-log brief and both briefings) ----

    private static readonly ChecklistItemDefinition LandingGearLine = new()
    {
        Behavior = "verify",
        Say = "Landing Gear",
        System = "gear",
        ConfirmCallout = "Landing gear, down",
    };

    private async Task<List<JsonElement>> ChecklistConsultations()
    {
        await CloseLog();
        return File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "techlog.consulted"
                && e.GetProperty("payload").GetProperty("source").GetString() == "checklist")
            .ToList();
    }

    [Fact]
    public async Task ByDefault_TheChallengeCarriesNoNote()
    {
        Assert.False(new TechLogOptions().FlagChecklistItems);
        _techLogSettings.FlagChecklistItems = new TechLogOptions().FlagChecklistItems;

        _window.Hear("cockpit preparation checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers", "the Gear Pins line");

        Assert.Contains("Gear Pins and Covers", Spoken());
        Assert.DoesNotContain(Spoken(), s => s.Contains("tech log", StringComparison.OrdinalIgnoreCase));
        Assert.False(Host.NoteSpokenOnAwaitingItem);
        Assert.Empty(await ChecklistConsultations());
    }

    [Fact]
    public async Task ByDefault_AReadThroughLineCarriesNoNote()
    {
        _techLogSettings.FlagChecklistItems = new TechLogOptions().FlagChecklistItems;

        Assert.True(await _engine.RunReadThroughAsync(LandingGearLine));

        Assert.Equal(["Landing gear, down"], Spoken());
        Assert.Empty(await ChecklistConsultations());
    }

    [Fact]
    public async Task WithTheOptionOn_AReadThroughLineCarriesTheNote_AsBefore()
    {
        Assert.True(await _engine.RunReadThroughAsync(LandingGearLine));

        Assert.Equal(["Landing gear, down — note, open tech log item: Hydraulic weep, left main landing gear strut."], Spoken());
        Assert.Single(await ChecklistConsultations());
    }
}
