using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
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
/// A spoken fuel figure at "Fuel Quantity" (LGTS 2026-12-12 on rc.16, Before Start, refuel
/// 9.6 t, FOB 9,600 kg: 01:07:57Z and 01:08:04Z "Nine thousand six hundred kilograms loaded."
/// were voice.unmatched, context "checklist: Fuel Quantity" - the line takes "checked" /
/// "check"). The pure rule, then the real engine and router.
/// </summary>
public sealed class ChecklistFuelFigureTests : IAsyncDisposable
{
    // ---- the pure rule ----

    [Theory]
    [InlineData("Nine thousand six hundred kilograms loaded.", 9600)]   // the flight's sentence
    [InlineData("nine thousand six hundred", 9600)]
    [InlineData("9600 kilos", 9600)]
    [InlineData("9,600 kg", 9600)]
    [InlineData("nine six zero zero", 9600)]
    [InlineData("nine point six tonnes", 9600)]
    [InlineData("nine decimal six tons", 9600)]
    [InlineData("nine point six", 9600)]                                 // no unit, under 100: tonnes
    [InlineData("ten tonnes", 10000)]
    [InlineData("twenty one thousand pounds", 9525.4)]
    public void AFigure_IsReadAsKilograms(string heard, double kg)
    {
        Assert.True(FuelQuantityAnswer.TryParseKg(heard, out var parsed));
        Assert.Equal(kg, parsed, 1);
    }

    [Theory]
    [InlineData("checked")]
    [InlineData("fuel is on board")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("nine thousand six hundred, planned nine thousand four hundred")]   // two figures: no answer
    public void WordsWithoutOneFigure_AreNoFuelFigure(string? heard)
        => Assert.False(FuelQuantityAnswer.TryParseKg(heard, out _));

    [Theory]
    [InlineData("nine thousand six hundred kilograms", 9600, true)]
    [InlineData("nine thousand three hundred kilograms", 9600, true)]    // 300 kg: inside
    [InlineData("nine thousand nine hundred kilograms", 9600, true)]
    [InlineData("nine thousand two hundred kilograms", 9600, false)]     // 400 kg
    [InlineData("ten thousand kilograms", 9600, false)]
    [InlineData("nine point six tonnes", 9640, true)]
    public void TheFigure_AgreesWithin300KgOfTheFuelOnBoard(string heard, double fob, bool agrees)
        => Assert.Equal(agrees, FuelQuantityAnswer.Check(heard, fob)!.Agrees);

    [Fact]
    public void WithoutAFigure_OrWithoutTheFuelOnBoard_ThereIsNoVerdict()
    {
        Assert.Null(FuelQuantityAnswer.Check("checked", 9600));
        Assert.Null(FuelQuantityAnswer.Check("nine thousand six hundred kilograms", null));
        Assert.Null(FuelQuantityAnswer.Check("nine thousand six hundred kilograms", 0));
    }

    [Fact]
    public void OnlyTheFuelQuantityLine_TakesAFigure()
    {
        Assert.True(FuelQuantityAnswer.IsFuelQuantityLine(new ChecklistItemDefinition { Say = "Fuel Quantity" }));
        Assert.True(FuelQuantityAnswer.IsFuelQuantityLine(new ChecklistItemDefinition { Say = "fuel quantity." }));
        Assert.False(FuelQuantityAnswer.IsFuelQuantityLine(new ChecklistItemDefinition { Say = "Fuel Pumps" }));
        Assert.False(FuelQuantityAnswer.IsFuelQuantityLine(new ChecklistItemDefinition { Say = "Takeoff Data" }));
    }

    // ---- the engine and the router ----

    private static readonly List<ChecklistDefinition> Definitions =
    [
        new()
        {
            Checklist = "Before Start",
            Items =
            [
                new() { Behavior = "acknowledge", Say = "Fuel Quantity", System = "fuel", AcceptedPhrases = ["checked", "check"], ConfirmCallout = "Fuel quantity, checked" },
                new() { Behavior = "acknowledge", Say = "Takeoff Data", AcceptedPhrases = ["set"], ConfirmCallout = "Takeoff data, set" },
            ],
        },
    ];

    private readonly FakeRecognitionWindow _window = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly UnmatchedUtteranceStore _unmatched = new();
    private readonly SpeechOptions _speechOptions = new() { ChecklistFuelFigure = true };
    private readonly FakeDataRefs _dataRefs = new();
    private readonly ChecklistService _checklists;
    private readonly SpokenChecklistEngine _engine;

    public ChecklistFuelFigureTests()
    {
        _dataRefs.Values[ProsimDataRefNames.FuelTotal.Name] = 9600.0;
        var speech = SpeechTestSupport.SpeechMonitor(_speechOptions);
        var briefing = SpeechTestSupport.BriefingMonitor(new BriefingOptions());
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);
        _checklists = new ChecklistService(
            _dataRefs, SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()), NullLogger<ChecklistService>.Instance);
        var router = new UtteranceRouter(
            new UtteranceInterpreter(speech),
            _checklists,
            new FailureMonitor(_arbiter, _dataRefs, new FakePhaseSource(), _eventLog, NullLogger<FailureMonitor>.Instance),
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
            _dataRefs,
            new ControlMonitor(_dataRefs, NullLogger<ControlMonitor>.Instance),
            new ControlSweepService(_dataRefs, NullLogger<ControlSweepService>.Instance),
            new SpeechStatusStore(),
            _eventLog,
            NullLogger<SpokenChecklistEngine>.Instance,
            new MinimaCaptureDialogue(
                briefing, mic, new ArrivalMinimaStore(), _arbiter, _eventLog,
                NullLogger<MinimaCaptureDialogue>.Instance),
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new ProsimCompanion.Speech.Commands.SpokenTokenSource(
                _dataRefs, briefing, NullLogger<ProsimCompanion.Speech.Commands.SpokenTokenSource>.Instance));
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

    private async Task WaitUntil(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "timed out waiting for " + what + " - spoken: " + string.Join(" | ", Spoken()) + " - unmatched: " + _unmatched.Snapshot().Recent.Count);
    }

    private async Task StartAtFuelQuantity()
    {
        _window.Hear("before start checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity" && _window.WindowOpen, "the Fuel Quantity line");
    }

    private async Task<List<JsonElement>> FuelFigureEvents()
    {
        await CloseLog();
        return File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "checklist.fuel-figure")
            .Select(e => e.GetProperty("payload"))
            .ToList();
    }

    [Fact]
    public async Task TheFlightsSentence_WithTheOptionOn_ChecksTheLine()
    {
        await StartAtFuelQuantity();

        _window.Hear("Nine thousand six hundred kilograms loaded.");

        await WaitUntil(() => Host.AwaitingItem?.Say == "Takeoff Data", "the next line");
        Assert.Contains("Fuel quantity, checked", Spoken());
        Assert.Empty(_unmatched.Snapshot().Recent);
        Assert.DoesNotContain(Spoken(), s => s.Contains("catch", StringComparison.OrdinalIgnoreCase) || s.Contains("I see", StringComparison.Ordinal));
        var figure = Assert.Single(await FuelFigureEvents());
        Assert.Equal("accepted", figure.GetProperty("outcome").GetString());
        Assert.Equal(9600, figure.GetProperty("saidKg").GetInt32());
        Assert.Equal(9600, figure.GetProperty("fuelOnBoardKg").GetInt32());
    }

    [Fact]
    public async Task AFigureThatDoesNotAgree_GetsWhatTheFoSees_AndTheLineStaysOpen()
    {
        await StartAtFuelQuantity();

        _window.Hear("Eight thousand kilograms.");

        await WaitUntil(() => Spoken().Contains("I see nine thousand six hundred kilograms on board."), "what the FO sees");
        await WaitUntil(() => Spoken().Count(s => s == "Fuel Quantity") == 2, "the challenge again");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity" && _window.WindowOpen, "the line waiting again");
        Assert.DoesNotContain("Fuel quantity, checked", Spoken());
        Assert.Empty(_unmatched.Snapshot().Recent);

        // The right figure, or the line's own word, then completes it.
        _window.Hear("Nine point six tonnes.");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Takeoff Data", "the next line");
        Assert.Equal(["disagrees", "accepted"], (await FuelFigureEvents()).Select(p => p.GetProperty("outcome").GetString()));
    }

    [Fact]
    public async Task WithTheOptionOff_TheFigureIsNoAnswer_AsBefore()
    {
        Assert.False(new SpeechOptions().ChecklistFuelFigure);
        _speechOptions.ChecklistFuelFigure = false;
        await StartAtFuelQuantity();

        _window.Hear("Nine thousand six hundred kilograms loaded.");

        await WaitUntil(() => _unmatched.Snapshot().Recent.Count == 1, "the unmatched entry");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the line waiting again");
        Assert.DoesNotContain("Fuel quantity, checked", Spoken());
        Assert.Empty(await FuelFigureEvents());
    }

    // Seen while this was built: since issue #205 a bare figure is an answer to a "checked"
    // line and is taken without a look at the aircraft. Unchanged with the option off.
    [Fact]
    public async Task WithTheOptionOff_ABareFigure_IsTakenWithoutALookAtTheAircraft_AsBefore()
    {
        _speechOptions.ChecklistFuelFigure = false;
        await StartAtFuelQuantity();

        _window.Hear("Eight thousand kilograms.");   // 1,600 kg away from the fuel on board

        await WaitUntil(() => Host.AwaitingItem?.Say == "Takeoff Data", "the next line");
        Assert.Contains("Fuel quantity, checked", Spoken());
        Assert.Empty(await FuelFigureEvents());
    }

    [Fact]
    public async Task Checked_StillChecksTheLine_AndAnotherLineTakesNoFigure()
    {
        await StartAtFuelQuantity();
        _window.Hear("checked");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Takeoff Data" && _window.WindowOpen, "the Takeoff Data line");

        // Another line: the fuel rule does not look at it (its own rules decide, as before).
        _window.Hear("Eight thousand kilograms.");

        await WaitUntil(() => Spoken().Contains("Takeoff data, set"), "the line's own rule");
        Assert.DoesNotContain(Spoken(), s => s.StartsWith("I see", StringComparison.Ordinal));
        Assert.Empty(await FuelFigureEvents());
    }

    [Fact]
    public async Task WithNoFuelValueFromTheAircraft_TheFigureIsNoAnswer()
    {
        _dataRefs.Values.Remove(ProsimDataRefNames.FuelTotal.Name);
        await StartAtFuelQuantity();

        _window.Hear("Nine thousand six hundred kilograms loaded.");

        await WaitUntil(() => _unmatched.Snapshot().Recent.Count == 1, "the unmatched entry");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the line waiting again");
        Assert.DoesNotContain(Spoken(), s => s.StartsWith("I see", StringComparison.Ordinal));
    }
}
