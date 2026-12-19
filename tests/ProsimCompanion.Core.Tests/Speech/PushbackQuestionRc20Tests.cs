using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Gsx;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit CE (rc.20; ESSA Stand 12, 2026-12-18): ATC said "Face North-West", the five drop
/// points of the stand end facing 152°, 220°, 109°, 38° and 109° (no line within 45° of
/// 315°), the FO offered three line names, then asked for "tail left, tail right, or facing
/// which way?", and two answers were not understood and not logged.
/// </summary>
public sealed class PushbackQuestionRc20Tests
{
    private static readonly string[] EssaMenu =
    [
        "Real life pushback procedure", "Drop point K1", "Drop point K2", "Drop point L1", "Drop point L2",
        "Straight pushback (manual stop, max 100 m)", "Straight Pull pushback (manual stop, max 100 m)",
        "QuickEdit Pushback", "QuickEdit Pushback on Map",
    ];

    /// <summary>The options of the flight's <c>pushback-suggestion</c> event.</summary>
    private static readonly PushbackOption[] EssaKnown =
    [
        new("Real life pushback procedure", PushbackOptionKind.Additional, 152.02, "profile"),
        new("Drop point K1", PushbackOptionKind.Additional, 219.51, "profile"),
        new("Drop point K2", PushbackOptionKind.Additional, 109.0, "profile"),
        new("Drop point L1", PushbackOptionKind.Additional, 38.46, "profile"),
        new("Drop point L2", PushbackOptionKind.Additional, 109.0, "profile"),
    ];

    private static readonly PushbackChoice FaceNorthWest = PushbackChoice.Facing(315, "atc", "ATC: \"Push and start approved. Face North-West.\" — facing north-west");

    private readonly FakeArbiter _arbiter = new();
    private readonly GsxOptions _options = new() { VoiceControlEnabled = true };
    private readonly PushbackChoiceStore _store = new(new OfpStore(), new GroundOpsSignals());

    private static IReadOnlyList<PushbackOption> EssaOptions()
        => ProsimCompanion.Gsx.Menu.PushbackDirectionDecider.LiveOptions(EssaMenu, EssaKnown);

    private static IReadOnlyList<QuestionChoice> EssaChoices()
        => [.. EssaOptions().Select(o => new QuestionChoice(o.Label, o.Label, null))];

    // ---- the geometry of the flight ----

    [Fact]
    public void NoLineOfTheStand_EndsFacingNorthWest_AndL1IsTheClosest()
    {
        var options = EssaOptions();

        Assert.Null(PushbackAdvisor.Match(options, FaceNorthWest));
        var closest = PushbackAdvisor.Closest(options, 315);
        Assert.Equal("Drop point L1", closest!.Value.Option.Label);
        Assert.Equal(83.46, closest.Value.OffDeg, 2);
    }

    [Fact]
    public void Closest_WithNoHeadings_IsNull()
        => Assert.Null(PushbackAdvisor.Closest(PushbackAdvisor.Options(null, ["Drop point K1", "Drop point K2"]), 315));

    // ---- the question ----

    [Fact]
    public void ThePrompt_SaysWhyItAsks_AndNamesEveryLine_TheClosestFirst()
        => Assert.Equal(
            "Pushback — no GSX line ends facing north-west. The closest is Drop point L1, facing north-east. "
            + "GSX also offers Real life pushback procedure, or Drop point K1, or Drop point K2, or Drop point L2. Which one?",
            PushbackChoiceStore.Prompt(EssaOptions(), FaceNorthWest));

    [Fact]
    public void ThePrompt_WithNoHeadingsKnown_SaysSo()
        => Assert.Equal(
            "Pushback — I cannot tell which GSX line ends facing north-west. GSX offers Drop point K1, or Drop point K2. Which one?",
            PushbackChoiceStore.Prompt(PushbackAdvisor.Options(null, ["Drop point K1", "Drop point K2"]), FaceNorthWest));

    [Fact]
    public void ThePrompt_WithTheDefaultLines_UsesTailLeftAndTailRight()
    {
        // Stand heading 0: tail left ends facing east (90), tail right west (270). "Facing south" fits neither.
        PushbackOption[] options =
        [
            new(PushbackAdvisor.DefaultLeftLabel, PushbackOptionKind.Left, 90, "geometry"),
            new(PushbackAdvisor.DefaultRightLabel, PushbackOptionKind.Right, 270, "geometry"),
        ];

        Assert.Equal(
            "Pushback — no GSX line ends facing south. The closest is tail left, facing east. GSX also offers tail right. Which one?",
            PushbackChoiceStore.Prompt(options, PushbackChoice.Facing(180, "atc", "test")));
    }

    [Fact]
    public void ThePrompt_WithNoWish_NamesAllFiveLines()
        => Assert.Equal(
            "Pushback — which way? GSX offers Real life pushback procedure, or Drop point K1, or Drop point K2, or Drop point L1, or Drop point L2.",
            PushbackChoiceStore.Prompt(EssaOptions()));

    [Fact]
    public void AWishThatFits_KeepsTheOldPrompt()
        => Assert.Equal(
            PushbackChoiceStore.Prompt(EssaOptions()),
            PushbackChoiceStore.Prompt(EssaOptions(), PushbackChoice.Facing(40, "atc", "test")));

    [Fact]
    public void AskPilot_UsesTheStandingWish()
    {
        _store.Choose(FaceNorthWest);

        _store.AskPilot(EssaOptions());

        Assert.StartsWith("Pushback — no GSX line ends facing north-west.", _store.Snapshot().Question!.Prompt, StringComparison.Ordinal);
    }

    // ---- the say-again ----

    [Fact]
    public void TheSayAgain_NamesTheLinesOfTheQuestion()
    {
        var question = new CaptainsQuestion("pushback", DateTimeOffset.UnixEpoch, "p", null, 1, EssaChoices(), null);

        Assert.Equal(
            "Say again — Real life pushback procedure, Drop point K1, Drop point K2, Drop point L1, or Drop point L2?",
            PushbackQuestionPhrases.UnclearPrompt(question));
    }

    [Fact]
    public void TheSayAgain_WithTheDefaultLines_IsTailLeftOrTailRight()
    {
        QuestionChoice[] choices = [new(PushbackAdvisor.DefaultLeftLabel, "l", null), new(PushbackAdvisor.DefaultRightLabel, "r", null), new("Straight pushback", "s", null)];
        var question = new CaptainsQuestion("pushback", DateTimeOffset.UnixEpoch, "p", null, 1, choices, null);

        Assert.Equal("Say again — tail left, or tail right?", PushbackQuestionPhrases.UnclearPrompt(question));
    }

    // ---- the name of a line is an answer ----

    [Theory]
    [InlineData("drop point kilo one", "Drop point K1")]
    [InlineData("Drop point K1.", "Drop point K1")]
    [InlineData("drop point k 2", "Drop point K2")]
    [InlineData("kilo two", "Drop point K2")]
    [InlineData("Lima one please", "Drop point L1")]
    [InlineData("we'll take drop point lima two", "Drop point L2")]
    [InlineData("L2", "Drop point L2")]
    [InlineData("real life pushback procedure", "Real life pushback procedure")]
    [InlineData("the real life procedure", "Real life pushback procedure")]
    [InlineData("real life", "Real life pushback procedure")]
    public void TheMatcher_FindsTheLine(string heard, string expected)
        => Assert.Equal(expected, PushbackLineMatcher.Match(heard, EssaChoices())?.Label);

    [Theory]
    [InlineData("drop point")]            // four lines have these words
    [InlineData("kilo")]                  // K1 or K2
    [InlineData("drop point mike one")]   // not on the menu
    [InlineData("say that once more")]
    [InlineData("")]
    public void TheMatcher_DoesNotGuess(string heard)
        => Assert.Null(PushbackLineMatcher.Match(heard, EssaChoices()));

    [Fact]
    public void TheGrammar_HasTheLinesAsWrittenAndAsSpoken_AndTheOldPhrases()
    {
        var question = new CaptainsQuestion("pushback", DateTimeOffset.UnixEpoch, "p", null, 1, EssaChoices(), null);

        var grammar = PushbackQuestionPhrases.Grammar(question);

        Assert.Contains("drop point k1", grammar);
        Assert.Contains("drop point kilo one", grammar);
        Assert.Contains("kilo one", grammar);
        Assert.Contains("real life pushback procedure", grammar);
        Assert.Contains("tail left", grammar);
        Assert.Contains("your call", grammar);
    }

    // ---- the dialogue ----

    private (CaptainsQuestionDialogue Dialogue, JsonlEventLog Log) Dialogue(params string?[] heard)
    {
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(() => _options);
        var feature = new PushbackDirectionVoiceFeature(_store, _arbiter, options.Object, SpeechTestSupport.TempEventLog(), NullLogger<PushbackDirectionVoiceFeature>.Instance);
        var mic = new Mock<IMicOwnership>();
        mic.Setup(m => m.Borrow(It.IsAny<string>())).Returns(Mock.Of<IDisposable>());
        var answers = new Queue<string?>(heard);
        mic.Setup(m => m.ListenAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => answers.Count > 0 ? answers.Dequeue() : null);
        var log = SpeechTestSupport.TempEventLog();
        return (new CaptainsQuestionDialogue([_store], [PushbackQuestionPhrases.Create(feature)], mic.Object, _arbiter, options.Object, log, NullLogger<CaptainsQuestionDialogue>.Instance), log);
    }

    private static async Task<List<JsonElement>> QuestionEvents(JsonlEventLog log)
    {
        await log.DisposeAsync();
        return [.. File.ReadAllLines(log.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "pushback-question")
            .Select(e => e.GetProperty("payload"))];
    }

    [Fact]
    public async Task TheFlight_TheAnswerDropPointKiloOne_IsTaken_AndFitsTheMenu()
    {
        _store.Choose(FaceNorthWest);
        _store.AskPilot(EssaOptions());
        var (dialogue, _) = Dialogue("Drop point kilo one.");

        await dialogue.RunAsync(_store.Snapshot().Question!);

        var choice = _store.Snapshot().Choice!;
        Assert.Equal(PushbackWish.Slot, choice.Wish);
        Assert.Equal("Drop point K1", choice.Label);
        Assert.Null(_store.Snapshot().Question);
        Assert.Equal("Pushback Drop point K1.", _arbiter.Requests[^1].Text);
        var decision = ProsimCompanion.Gsx.Menu.PushbackDirectionDecider.Decide(EssaMenu, "auto", true, _store.Snapshot());
        Assert.Equal(ProsimCompanion.Gsx.Menu.PushbackDecisionKind.Pick, decision.Kind);
        Assert.Equal("Drop point K1", decision.Entry);
    }

    [Fact]
    public async Task TextThatIsNoAnswer_IsLogged_AndTheSayAgainNamesTheLines()
    {
        _store.Choose(FaceNorthWest);
        _store.AskPilot(EssaOptions());
        var (dialogue, log) = Dialogue("the one by the terminal", "that one");

        await dialogue.RunAsync(_store.Snapshot().Question!);

        Assert.NotNull(_store.Snapshot().Question);          // still open (#166)
        Assert.Equal(2, _arbiter.Requests.Count(r => r.Text.StartsWith("Say again — Real life pushback procedure, Drop point K1,", StringComparison.Ordinal)));
        Assert.DoesNotContain(_arbiter.Requests, r => r.Text.Contains("facing which way", StringComparison.Ordinal));
        var events = await QuestionEvents(log);
        var unrecognised = events.Where(e => e.TryGetProperty("outcome", out var o) && o.GetString() == "unrecognised").ToList();
        Assert.Equal(2, unrecognised.Count);
        Assert.Equal("the one by the terminal", unrecognised[0].GetProperty("heard").GetString());
        Assert.Equal(1, unrecognised[0].GetProperty("listen").GetInt32());
        Assert.Equal("that one", unrecognised[1].GetProperty("heard").GetString());
        Assert.Equal(2, unrecognised[1].GetProperty("listen").GetInt32());
        Assert.Equal("unanswered", events[^1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task TailLeft_AndAFacing_AreStillAnswers()
    {
        var (dialogue, _) = Dialogue("facing north east");
        _store.AskPilot(EssaOptions());

        await dialogue.RunAsync(_store.Snapshot().Question!);

        Assert.Equal(PushbackWish.Heading, _store.Snapshot().Choice!.Wish);
        Assert.Equal("Pushback facing north-east — Drop point L1.", _arbiter.Requests[^1].Text);
    }
}
