using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Commands;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The Approach checklist's "Baro Reference" line with the altimeter still on standard (EFRO
/// 2026-12-13: the checklist ran at about 9,700 ft, above the transition level; 06:18:58Z the
/// FO said "Baro reference, standard, set", with "QNH 1020" given by Approach 80 s before).
/// The pure rule, then the real engine and router over the shipped lines.
/// </summary>
public sealed class ChecklistApproachBaroTests : IAsyncDisposable
{
    // ---- the pure rule ----

    [Fact]
    public void OnStandard_WithAKnownQnh_TheLineNamesIt_InTheDigitsOfTheQnhToken()
    {
        Assert.Equal("Baro reference standard. QNH one zero two zero at transition.", ApproachBaroReference.StandardConfirm(1020));
        Assert.Equal("Baro reference standard. QNH niner niner eight at transition.", ApproachBaroReference.StandardConfirm(997.6));
        // The same helper as {qnh}.
        Assert.Contains(SpokenValueFormatting.Altimeter(std: false, hpaMode: true, 1020, 0), ApproachBaroReference.StandardConfirm(1020), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(29.92)]          // not hectopascals
    [InlineData(double.NaN)]
    public void OnStandard_WithoutAUsableQnh_TheLineIsTheShortForm(double? qnh)
        => Assert.Equal("Baro reference standard. QNH at transition.", ApproachBaroReference.StandardConfirm(qnh));

    [Fact]
    public void OnlyTheApproachChecklistsBaroReferenceLine_IsThisRules()
    {
        var baro = new ChecklistItemDefinition { Say = "Baro Reference" };
        Assert.True(ApproachBaroReference.IsApproachLine("Approach", baro));
        Assert.True(ApproachBaroReference.IsApproachLine(" approach ", new ChecklistItemDefinition { Say = "baro reference." }));
        Assert.False(ApproachBaroReference.IsApproachLine("Descent", baro));
        Assert.False(ApproachBaroReference.IsApproachLine("After Takeoff", baro));
        Assert.False(ApproachBaroReference.IsApproachLine(null, baro));
        Assert.False(ApproachBaroReference.IsApproachLine("Approach", new ChecklistItemDefinition { Say = "Minimum" }));
        Assert.True(ApproachBaroReference.IsBaroReferenceLine(baro));
    }

    [Fact]
    public void TheEventField_IsStd_TheHectopascals_OrNothing()
    {
        Assert.Equal("std", ApproachBaroReference.AltimeterField(true, 1013));
        Assert.Equal(1020, ApproachBaroReference.AltimeterField(false, 1020.4));
        Assert.Null(ApproachBaroReference.AltimeterField(null, 1020));
    }

    [Fact]
    public void TheDestinationQnh_IsTheWeatherCardOfTheOfpDestination()
    {
        var weather = new HeroWeatherStore();
        var ofp = new OfpStore();
        var source = new HeroWeatherDestinationQnh(weather, ofp);
        Assert.Null(source.Hpa()); // no plan

        ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "EFRO" });
        Assert.Null(source.Hpa()); // no card yet

        var efro = WeatherCard.Empty(WeatherCardRole.Destination) with
        {
            Icao = "EFRO",
            Status = WxProbeStatus.Found,
            Facts = WeatherCard.Empty(WeatherCardRole.Destination).Facts with { QnhHpa = 1020 },
        };
        weather.Update(s => s with { Second = efro });
        Assert.Equal(1020, source.Hpa());

        // From the descent the destination is the local card.
        weather.Update(s => s with { Local = efro with { Role = WeatherCardRole.Local }, Second = WeatherCard.Empty(WeatherCardRole.Destination) });
        Assert.Equal(1020, source.Hpa());

        // Another airport's card is not the destination's.
        weather.Update(s => s with { Local = efro with { Icao = "EFHK" } });
        Assert.Null(source.Hpa());
    }

    // ---- the engine and the router ----

    // The two lines as the shipped approach.json and descent.json have them.
    private static readonly List<ChecklistDefinition> Definitions =
    [
        new()
        {
            Checklist = "Approach",
            Items =
            [
                new() { Behavior = "acknowledge", Say = "Baro Reference", AcceptedPhrases = ["set"], ConfirmCallout = "Baro reference, {altimeter}, set" },
                new() { Behavior = "acknowledge", Say = "ECAM Status", AcceptedPhrases = ["checked", "check"], ConfirmCallout = "ECAM status, checked" },
            ],
        },
        new()
        {
            Checklist = "Descent",
            Items =
            [
                new() { Behavior = "acknowledge", Say = "Baro Reference", AcceptedPhrases = ["set"], ConfirmCallout = "Baro reference, {altimeter}, set" },
                new() { Behavior = "acknowledge", Say = "ECAM Status", AcceptedPhrases = ["checked", "check"], ConfirmCallout = "ECAM status, checked" },
            ],
        },
    ];

    private readonly FakeRecognitionWindow _window = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly FakeDataRefs _dataRefs = new();
    private readonly ChecklistService _checklists;
    private readonly SpokenChecklistEngine _engine;
    private double? _destinationQnh = 1020;

    public ChecklistApproachBaroTests()
    {
        Altimeter(std: true, hpa: 1013);
        _dataRefs.Values[ProsimDataRefNames.Efis2BaroMode.Name] = 1; // hPa

        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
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
            eventLog: _eventLog)
        {
            DefinitionSource = () => Definitions,
        };
        var destinationQnh = new Mock<IDestinationQnh>();
        destinationQnh.Setup(q => q.Hpa()).Returns(() => _destinationQnh);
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
            new SpokenTokenSource(_dataRefs, briefing, NullLogger<SpokenTokenSource>.Instance),
            destinationQnh: destinationQnh.Object);
        _engine.Start();
    }

    public async ValueTask DisposeAsync()
    {
        _engine.Dispose();
        _checklists.Dispose();
        await CloseLog();
    }

    [Fact]
    public async Task Approach_OnStandard_WithQnh1020Known_SaysTheQnhAtTransition_AndTheLineCompletes()
    {
        await AnswerBaroReference("approach");

        Assert.Contains("Baro reference standard. QNH one zero two zero at transition.", Spoken());
        Assert.DoesNotContain(Spoken(), s => s.Contains("standard, set", StringComparison.Ordinal)); // the flight's line
        var item = await BaroItemEvent();
        Assert.Equal("Approach", item.GetProperty("name").GetString());
        Assert.Equal("done", item.GetProperty("result").GetString());
        Assert.Equal("std", item.GetProperty("altimeter").GetString());
    }

    [Fact]
    public async Task Approach_OnStandard_WithNoQnhKnown_SaysTheShortForm()
    {
        _destinationQnh = null;

        await AnswerBaroReference("approach");

        Assert.Contains("Baro reference standard. QNH at transition.", Spoken());
        Assert.Equal("std", (await BaroItemEvent()).GetProperty("altimeter").GetString());
    }

    [Fact]
    public async Task Approach_WithQnh1020Set_SaysTheFilesCallout_AsBefore()
    {
        Altimeter(std: false, hpa: 1020);
        var expected = "Baro reference, " + SpokenValueFormatting.Altimeter(std: false, hpaMode: true, 1020, 0) + ", set";
        Assert.Equal("Baro reference, one zero two zero, set", expected);

        await AnswerBaroReference("approach");

        Assert.Contains(expected, Spoken());
        Assert.DoesNotContain(Spoken(), s => s.Contains("at transition", StringComparison.Ordinal));
        Assert.Equal(1020, (await BaroItemEvent()).GetProperty("altimeter").GetInt32());
    }

    [Fact]
    public async Task Descent_OnStandard_IsUnchanged_StandardIsRightThere()
    {
        await AnswerBaroReference("descent");

        Assert.Contains("Baro reference, standard, set", Spoken());
        Assert.DoesNotContain(Spoken(), s => s.Contains("at transition", StringComparison.Ordinal));
        var item = await BaroItemEvent();
        Assert.Equal("Descent", item.GetProperty("name").GetString());
        Assert.Equal("std", item.GetProperty("altimeter").GetString()); // the field is on every Baro Reference line
    }

    [Fact]
    public async Task OtherLines_CarryNoAltimeterField()
    {
        await AnswerBaroReference("approach");
        _window.Hear("checked");
        await WaitUntil(() => Spoken().Contains("Approach checklist complete."), "the end of the checklist");

        await CloseLog();
        var ecam = Items().Single(p => p.GetProperty("item").GetString() == "ECAM Status");
        Assert.False(ecam.TryGetProperty("altimeter", out var altimeter) && altimeter.ValueKind != JsonValueKind.Null);
    }

    private void Altimeter(bool std, double hpa)
    {
        _dataRefs.Values[ProsimDataRefNames.Efis2BaroStdGate.Name] = std;
        _dataRefs.Values[ProsimDataRefNames.Efis2BaroHpa.Name] = hpa;
    }

    private IChecklistRoutingHost Host => _engine;

    private async Task AnswerBaroReference(string checklist)
    {
        _window.Hear(checklist + " checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Baro Reference" && _window.WindowOpen, "the Baro Reference line");
        _window.Hear("set");
        await WaitUntil(() => Host.AwaitingItem?.Say == "ECAM Status", "the next line");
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

    private List<JsonElement> Items()
        => [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "checklist.voice.item")
            .Select(e => e.GetProperty("payload"))];

    private async Task<JsonElement> BaroItemEvent()
    {
        await CloseLog();
        return Items().Single(p => p.GetProperty("item").GetString() == "Baro Reference");
    }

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

        Assert.True(condition(), "timed out waiting for " + what + " - spoken: " + string.Join(" | ", Spoken()));
    }
}
