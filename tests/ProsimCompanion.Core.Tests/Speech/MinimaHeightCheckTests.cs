using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The minima capture checks the value against the runway and logs what it heard (2026-12-10,
/// EFHK ILS 15 on rc.13: chart DA 363 ft, runway elevation 163 ft, the FO captured 263 ft and
/// "minimums" came about 100 ft above the runway; the heard text was in no event).
/// </summary>
public sealed class MinimaHeightCheckTests : IDisposable
{
    private readonly BriefingOptions _options = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly ArrivalMinimaStore _store = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly Mock<IMicOwnership> _mic = new();
    private readonly Queue<string?> _heard = new();
    private readonly List<IReadOnlyList<string>> _grammars = [];

    public MinimaHeightCheckTests()
    {
        _mic.Setup(m => m.Borrow(It.IsAny<string>())).Returns(Mock.Of<IDisposable>());
        _mic.Setup(m => m.ListenAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<string> grammar, TimeSpan _, CancellationToken _) =>
            {
                _grammars.Add(grammar);
                return Task.FromResult(_heard.Count > 0 ? _heard.Dequeue() : null);
            });
    }

    public void Dispose() => _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private MinimaCaptureDialogue Dialogue()
        => new(SpeechTestSupport.BriefingMonitor(_options), _mic.Object, _store, _arbiter, _eventLog,
            NullLogger<MinimaCaptureDialogue>.Instance);

    private void Hear(params string?[] utterances)
    {
        foreach (var utterance in utterances)
        {
            _heard.Enqueue(utterance);
        }
    }

    private string[] Spoken => [.. _arbiter.Requests.Select(r => r.Text)];

    private List<JsonElement> Events(string type)
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload"))
            .ToList();
    }

    // ---- The check (pure) ----

    [Theory]
    [InlineData(ArrivalMinimumKind.DecisionAltitude, 263, 163.0, false, 100.0)]   // EFHK 2026-12-10
    [InlineData(ArrivalMinimumKind.DecisionAltitude, 363, 163.0, true, 200.0)]    // the chart value
    [InlineData(ArrivalMinimumKind.DecisionAltitude, 2163, 163.0, false, 2000.0)]
    [InlineData(ArrivalMinimumKind.DecisionAltitude, 1663, 163.0, true, 1500.0)]
    [InlineData(ArrivalMinimumKind.MinimumDescentAltitude, 300, 163.0, false, 137.0)]
    [InlineData(ArrivalMinimumKind.DecisionAltitude, 100, 163.0, false, -63.0)]   // below the runway
    [InlineData(ArrivalMinimumKind.DecisionAltitude, 263, null, true, null)]      // elevation not known
    [InlineData(ArrivalMinimumKind.DecisionHeight, 200, 163.0, true, null)]
    [InlineData(ArrivalMinimumKind.DecisionHeight, 1000, null, true, null)]
    [InlineData(ArrivalMinimumKind.DecisionHeight, 2000, 163.0, false, null)]
    [InlineData(ArrivalMinimumKind.DecisionHeight, 2000, null, false, null)]      // the DH rule needs no elevation
    public void Check_JudgesTheHeightAboveTheRunway(
        ArrivalMinimumKind kind, double value, double? elevation, bool inRange, double? height)
    {
        var result = MinimaHeightCheck.Check(new ArrivalMinima(kind, value), elevation);

        Assert.Equal(inRange, result.InRange);
        Assert.Equal(height, result.HeightAboveRunwayFt);
    }

    [Fact]
    public void Challenge_NamesTheHeight_WithTheReadBacksDigits()
    {
        var minima = new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 263);

        Assert.Equal(
            "Decision altitude two six three feet — that is one zero zero feet above the runway. Confirm, or say the minimums again.",
            MinimaHeightChallenge.Challenge(minima, MinimaHeightCheck.Check(minima, 163)));
        Assert.StartsWith(
            $"{char.ToUpperInvariant(BriefingComposer.MinimaCallout(minima)[0])}{BriefingComposer.MinimaCallout(minima)[1..]} — ",
            MinimaHeightChallenge.Challenge(minima, MinimaHeightCheck.Check(minima, 163)),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Challenge_BelowTheRunway_AndDecisionHeight()
    {
        var low = new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 100);
        var dh = new ArrivalMinima(ArrivalMinimumKind.DecisionHeight, 2000);

        Assert.Equal(
            "Decision altitude one zero zero feet — that is six three feet below the runway. Confirm, or say the minimums again.",
            MinimaHeightChallenge.Challenge(low, MinimaHeightCheck.Check(low, 163)));
        Assert.Equal(
            "Decision height two zero zero zero feet — that is high for a decision height. Confirm, or say the minimums again.",
            MinimaHeightChallenge.Challenge(dh, MinimaHeightCheck.Check(dh, null)));
    }

    // ---- The dialogue, option on ----

    [Fact]
    public async Task OptionOn_ValueTooLow_IsChallenged_AndConfirmedCapturesWithTheNewHow()
    {
        _options.MinimaHeightCheckEnabled = true;
        Hear("decision altitude two six three", "confirmed");

        var minima = await Dialogue().RunAsync(163, CancellationToken.None);

        Assert.Equal(new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 263), minima);
        Assert.Equal(minima, _store.Current);
        Assert.Equal(
            [
                "Confirm the approach minimums.",
                "Decision altitude two six three feet — that is one zero zero feet above the runway. Confirm, or say the minimums again.",
            ],
            Spoken);

        var captured = Assert.Single(Events("minima.captured"));
        Assert.Equal("confirmed after height check", captured.GetProperty("how").GetString());
        Assert.Equal("decision altitude two six three", captured.GetProperty("heard").GetString());
        Assert.Equal(263, captured.GetProperty("altitudeFt").GetDouble());
        Assert.Equal(163, captured.GetProperty("runwayElevationFt").GetDouble());
    }

    [Fact]
    public async Task OptionOn_SayingTheMinimumsAgain_GetsTheNormalReadBack_AndCapturesTheNewValue()
    {
        _options.MinimaHeightCheckEnabled = true;
        _options.MinimaMaxRetries = 0; // the corrected value must not need a retry
        Hear("decision altitude two six three", "three six three", "confirmed");

        var minima = await Dialogue().RunAsync(163, CancellationToken.None);

        Assert.Equal(new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 363), minima);
        Assert.Equal(
            [
                "Confirm the approach minimums.",
                "Decision altitude two six three feet — that is one zero zero feet above the runway. Confirm, or say the minimums again.",
                "Decision altitude three six three feet, confirm?",
            ],
            Spoken);

        var captured = Assert.Single(Events("minima.captured"));
        Assert.False(captured.TryGetProperty("how", out _)); // nulls are not written
        Assert.Equal("three six three", captured.GetProperty("heard").GetString());

        // The answer to the height question may be "confirmed" or a number.
        Assert.Contains("confirmed", _grammars[1]);
        Assert.Contains("decision altitude", _grammars[1]);
    }

    [Fact]
    public async Task OptionOn_ChallengeUnanswered_ThenConfirmedOnTheRetry_KeepsTheHeightCheckHow()
    {
        _options.MinimaHeightCheckEnabled = true;
        Hear("decision altitude two six three", null, "confirmed");

        var minima = await Dialogue().RunAsync(163, CancellationToken.None);

        Assert.Equal(263, minima?.AltitudeFt);
        Assert.Equal("confirmed after height check", Assert.Single(Events("minima.captured")).GetProperty("how").GetString());
    }

    [Fact]
    public async Task OptionOn_ValueInRange_OrElevationUnknown_IsTheNormalReadBack()
    {
        _options.MinimaHeightCheckEnabled = true;
        Hear("decision altitude three six three", "confirmed");
        await Dialogue().RunAsync(163, CancellationToken.None);
        Assert.Equal(["Confirm the approach minimums.", "Decision altitude three six three feet, confirm?"], Spoken);

        _store.Clear();
        _arbiter.Requests.Clear();
        Hear("decision altitude two six three", "confirmed");
        await Dialogue().RunAsync(null, CancellationToken.None);
        Assert.Equal(["Confirm the approach minimums.", "Decision altitude two six three feet, confirm?"], Spoken);
    }

    // ---- The dialogue, option off: as before ----

    [Fact]
    public async Task OptionOff_ALowValue_IsReadBackAndCaptured_AsBefore()
    {
        Hear("decision altitude two six three", "confirmed");

        var minima = await Dialogue().RunAsync(163, CancellationToken.None);

        Assert.Equal(new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 263), minima);
        Assert.Equal(["Confirm the approach minimums.", "Decision altitude two six three feet, confirm?"], Spoken);
        Assert.False(Assert.Single(Events("minima.captured")).TryGetProperty("how", out _));
    }

    [Fact]
    public async Task OptionOff_NotConfirmed_ThenConfirmedOnTheRetry_AsBefore()
    {
        Hear("decision altitude three two zero", "say again", "confirmed");

        var minima = await Dialogue().RunAsync(CancellationToken.None);

        Assert.Equal(320, minima?.AltitudeFt);
        Assert.Equal(
            [
                "Confirm the approach minimums.",
                "Decision altitude three two zero feet, confirm?",
                "Decision altitude three two zero feet — say confirmed, or say the minimums again.",
            ],
            Spoken);
        Assert.Equal("confirmed on the retry", Assert.Single(Events("minima.captured")).GetProperty("how").GetString());
    }

    [Fact]
    public async Task OptionOff_NothingHeard_EndsNotBriefed_AfterTheRetries()
    {
        var minima = await Dialogue().RunAsync(CancellationToken.None);

        Assert.Null(minima);
        Assert.Null(_store.Current);
        Assert.Equal(_options.MinimaMaxRetries + 1, _grammars.Count);
        Assert.Single(Events("minima.notBriefed"));
    }

    // ---- What was heard is in the log ----

    [Fact]
    public async Task EveryListenTurn_IsLogged_WithWhatItParsedTo()
    {
        Hear("mumble mumble", "decision altitude two six three", "confirmed");

        await Dialogue().RunAsync(CancellationToken.None);

        var heard = Events("minima.heard");
        Assert.Equal(3, heard.Count);
        Assert.Equal("value", heard[0].GetProperty("turn").GetString());
        Assert.Equal("mumble mumble", heard[0].GetProperty("heard").GetString());
        Assert.False(heard[0].TryGetProperty("altitudeFt", out _));
        Assert.Equal("decision altitude two six three", heard[1].GetProperty("heard").GetString());
        Assert.Equal("DecisionAltitude", heard[1].GetProperty("kind").GetString());
        Assert.Equal(263, heard[1].GetProperty("altitudeFt").GetDouble());
        Assert.Equal("confirm", heard[2].GetProperty("turn").GetString());
        Assert.Equal("confirmed", heard[2].GetProperty("heard").GetString());
    }
}
