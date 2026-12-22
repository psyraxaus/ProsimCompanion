using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The 6-level precedence ladder, table-tested through <see cref="IChecklistRoutingHost"/>
/// alone (campaign #82) — previously reaching this logic required an 18-argument checklist
/// engine.
/// </summary>
public sealed class UtteranceRouterTests
{
    private sealed class FakeHost : IChecklistRoutingHost
    {
        public ChecklistItemDefinition? AwaitingItem { get; set; }
        public bool ResponsePending { get; set; }
        public bool IsIdle { get; set; } = true;
        public ChecklistItemDefinition? HeldItem { get; set; }
        public string? ActiveChecklist { get; set; }
        public bool MonitorSkipActive { get; set; }
        public List<(RoutedResponseKind Kind, string Text)> Completed { get; } = [];
        public List<string> Started { get; } = [];
        public int Cancelled { get; private set; }
        public int Restarted { get; private set; }
        public int MonitorSkipsCancelled { get; private set; }
        public Func<string, bool> Accepts { get; set; } = _ => false;

        public bool TryCancelMonitorSkip()
        {
            if (!MonitorSkipActive)
            {
                return false;
            }

            MonitorSkipsCancelled++;
            return true;
        }

        public bool IsAcceptedAnswer(ChecklistItemDefinition item, string text) => Accepts(text);

        public void Complete(RoutedResponseKind kind, string text) => Completed.Add((kind, text));

        public void CancelChecklist() => Cancelled++;

        public void RestartActive() => Restarted++;

        public void StartChecklist(string name) => Started.Add(name);
    }

    private sealed class ScriptedFeature(string phrase, bool enabled = true, bool valueParse = false) : IVoiceFeature
    {
        public List<string> Handled { get; } = [];
        public bool Enabled { get; } = enabled;
        public IEnumerable<string> Phrases => [phrase];
        public bool ValueParse { get; } = valueParse;
        public VoiceFeatureDeclaration Declaration => FakeVoiceFeatureDeclaration.Plain;

        public bool TryHandle(string utterance)
        {
            if (!string.Equals(utterance.Trim(), Phrases.First(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Handled.Add(utterance);
            return true;
        }
    }

    /// <summary>A value parser the way the real ones behave (issue #137): it claims any text
    /// containing its keyword, whether or not it can read a value from it.</summary>
    private sealed class GreedyValueFeature(string keyword) : IVoiceFeature
    {
        public List<string> Handled { get; } = [];
        public bool Enabled => true;
        public IEnumerable<string> Phrases => [$"set {keyword}"];
        public bool ValueParse => true;
        public VoiceFeatureDeclaration Declaration => FakeVoiceFeatureDeclaration.Plain;

        public bool TryHandle(string utterance)
        {
            if (!utterance.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Handled.Add(utterance);
            return true;
        }
    }

    /// <summary>The intent tier's model, scripted (owner request 2026-11-07): heard text → the
    /// phrase it "means", recorded so a test can see whether it was asked at all.</summary>
    private sealed class FakeIntentResolver : ICommandIntentResolver
    {
        public Dictionary<string, string> Picks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Asked { get; } = [];
        public string Tier { get; set; } = "auto";
        public bool Enabled { get; set; } = true;

        public Task<string?> ResolveAsync(string rawUtterance, IReadOnlyList<string> vocabulary, CancellationToken cancellationToken)
        {
            Asked.Add(rawUtterance);
            var picked = Picks.TryGetValue(rawUtterance, out var phrase) && vocabulary.Contains(phrase) ? phrase : null;
            return Task.FromResult(picked);
        }
    }

    private FakeIntentResolver? _intent;

    /// <summary>The flow advisories' answer seam (2026-12-10) — none by default.</summary>
    private ProsimCompanion.Speech.Monitoring.IFlowAdvisoryDecline? _advisories;
    private ProsimCompanion.Speech.Cabin.ICabinLateAnswer? _cabinLate;
    private ProsimCompanion.Speech.Cabin.ISeatbeltAnswer? _seatbelts;

    /// <summary>The router's own event log (the checklist switch question, 2026-12-11); null
    /// in the tests that do not read it.</summary>
    private ProsimCompanion.Core.EventLog.JsonlEventLog? _routerEvents;

    private async Task<List<System.Text.Json.JsonElement>> RouterEvents()
    {
        await _routerEvents!.DisposeAsync();
        return [.. File.ReadAllLines(_routerEvents.Path).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)];
    }

    /// <summary>The checklists the router knows (2026-12-10) — the checklist service reads the
    /// user's config folder, which a test must not depend on.</summary>
    private List<ChecklistDefinition>? _definitions;

    private readonly FakeRecognitionWindow _window = new();
    private readonly MicOwnership _mic;
    private readonly FakeArbiter _arbiter = new();
    private readonly FakeHost _host = new();

    public UtteranceRouterTests()
    {
        _mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);
    }

    private UtteranceRouter CreateRouter(params IVoiceFeature[] features) => CreateRouter(null, features);

    private UtteranceRouter CreateRouter(IFreeFormQuestionHandler? questions, params IVoiceFeature[] features)
        => CreateRouter(questions, null, features);

    /// <summary>The heard-but-not-understood store (issue #112) a router built with
    /// <see cref="CreateRouter(IFreeFormQuestionHandler?, SpeechOptions?, IVoiceFeature[])"/> writes to.</summary>
    private readonly UnmatchedUtteranceStore _unmatched = new();

    /// <summary>The phase source every router built here reads (issue #177: the sterile
    /// clarifier rule) — Unknown and live by default, so the existing cases see no change.</summary>
    private readonly FakePhaseSource _phases = new();

    /// <summary>What the FO is waiting to hear (issue #172) — the router writes it.</summary>
    private readonly ExpectedReplyStore _expectedReplies = new();

    /// <summary>Whether the FO is in the cockpit (issue #196) — present by default.</summary>
    private readonly ProsimCompanion.Core.State.FoAvailabilityStore _foAvailability = new();

    private UtteranceRouter CreateRouter(IFreeFormQuestionHandler? questions, SpeechOptions? speechOptions, params IVoiceFeature[] features)
    {
        var options = SpeechTestSupport.SpeechMonitor(speechOptions ?? new SpeechOptions());
        var dataRefs = Mock.Of<IProsimDataRefs>();
        var eventLog = SpeechTestSupport.TempEventLog();
        var tracker = new UnmatchedUtteranceTracker(
            options, _unmatched, eventLog, NullLogger<UnmatchedUtteranceTracker>.Instance);
        var router = new UtteranceRouter(
            new UtteranceInterpreter(options),
            new ChecklistService(
                dataRefs,
                SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()),
                NullLogger<ChecklistService>.Instance),
            new FailureMonitor(
                _arbiter, dataRefs, _phases, eventLog, NullLogger<FailureMonitor>.Instance),
            new VoiceFeatureRoster(features),
            _window,
            _mic,
            _arbiter,
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new LlmHealthStore(),
            NullLogger<UtteranceRouter>.Instance,
            flightPhase: _phases,
            questions: questions,
            unmatched: tracker,
            options: options,
            expectedReplies: _expectedReplies,
            foAvailability: _foAvailability,
            intent: _intent,
            advisoryDecline: _advisories,
            eventLog: _routerEvents,
            cabinLateAnswer: _cabinLate,
            seatbeltAnswer: _seatbelts,
            speechStatus: _speechStatus);
        if (_definitions is { } definitions)
        {
            router.DefinitionSource = () => definitions;
        }

        router.Attach(_host);
        router.Start();
        return router;
    }

    /// <summary>A words-only feature (the FMA acknowledgements) with one catalogue phrase;
    /// handles the phrase exactly, like <see cref="ScriptedFeature"/>.</summary>
    private sealed class AcknowledgeOnlyFeature(string phrase) : IVoiceFeature
    {
        public List<string> Handled { get; } = [];
        public bool Enabled => true;
        public IEnumerable<string> Phrases => [phrase];
        public bool ValueParse => false;
        public bool AcknowledgeOnly => true;
        public VoiceFeatureDeclaration Declaration => FakeVoiceFeatureDeclaration.Plain;

        public bool TryHandle(string utterance)
        {
            if (!string.Equals(utterance.Trim(), phrase, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Handled.Add(utterance);
            return true;
        }
    }

    private const string FmaPhrase = "man flex srs runway nav blue";

    /// <summary>The 2026-10-11 00:13:37Z transcript: 0.80 against <see cref="FmaPhrase"/>, the gray band.</summary>
    private const string FmaHeard = "antflex srs runway navblue";

    private bool ClarifierAsked => _arbiter.Requests.Any(r => r.Tag == "clarifier");

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    // ---- issue #177: no "did you mean" in sterile moments ----------------------------------

    /// <summary>A feature that declares itself available while the FO is away (the safety
    /// phrases, issue #196).</summary>
    private sealed class AwayProofFeature(string phrase) : IVoiceFeature
    {
        public List<string> Handled { get; } = [];
        public bool Enabled => true;
        public IEnumerable<string> Phrases => [phrase];
        public bool ValueParse => false;
        public VoiceFeatureDeclaration Declaration { get; } = FakeVoiceFeatureDeclaration.At(5, "awayproof") with { AvailableWhileFoAway = true };

        public bool TryHandle(string utterance)
        {
            if (!string.Equals(utterance.Trim(), phrase, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Handled.Add(utterance);
            return true;
        }
    }

    [Fact]
    public void FoAway_AnFoVoicedFeatureIsNotOffered_TheAwayLineAnswers_SafetyPhrasesStillWork()
    {
        var minima = new ScriptedFeature("say minimums");
        var stop = new AwayProofFeature("stop");
        using var router = CreateRouter(minima, stop);
        _foAvailability.SetAway(ProsimCompanion.Core.State.FoAvailabilityStore.WalkaroundReason, DateTimeOffset.UtcNow);

        _window.Hear("say minimums");
        Assert.Empty(minima.Handled);
        Assert.Contains(_arbiter.Requests, r => r.Text == ProsimCompanion.Core.State.FoAvailabilityStore.AwayLine && r.Tag == "walkaround.busy");

        _window.Hear("stop");
        Assert.Equal(["stop"], stop.Handled);
        Assert.Equal(1, _arbiter.Requests.Count(r => r.Tag == "walkaround.busy")); // no second away line

        _foAvailability.Clear();
        _window.Hear("say minimums");
        Assert.Equal(["say minimums"], minima.Handled);
    }

    [Fact]
    public void GrayBandFmaRead_DuringTheTakeoffRoll_FiresWithoutTheClarifier()
    {
        var fma = new AcknowledgeOnlyFeature(FmaPhrase);
        using var router = CreateRouter(fma);
        _phases.SetPhase(FlightPhase.TakeoffRoll);

        _window.Hear(FmaHeard);

        Assert.Equal([FmaPhrase], fma.Handled);
        Assert.False(ClarifierAsked);
    }

    [Fact]
    public void GrayBandMatch_OnAFeatureThatActuates_IsWithheldInASterileMoment_NotAsked()
    {
        // The same words, but the phrase belongs to a feature that moves something: no fire,
        // no question either — "did you mean gear up?" in the initial climb was the signature.
        var lever = new ScriptedFeature(FmaPhrase);
        using var router = CreateRouter(lever);
        _phases.SetPhase(FlightPhase.InitialClimb);

        _window.Hear(FmaHeard);

        Assert.Empty(lever.Handled);
        Assert.False(ClarifierAsked);
        var miss = Assert.Single(_unmatched.Snapshot().Recent);
        Assert.Equal("clarifier-withheld", miss.Reason);
        Assert.True(miss.Suppressed);
    }

    [Fact]
    public void BelowTheClarifierFloor_OnApproach_TheQuestionIsWithheld_AboveItIsAsked()
    {
        var lever = new ScriptedFeature(FmaPhrase);
        using var router = CreateRouter(lever);
        _phases.SetPhase(FlightPhase.Approach);

        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = false, RadioAltitudeFt = 500, AltitudeFt = 1500 };
        _window.Hear(FmaHeard);
        Assert.False(ClarifierAsked);

        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = false, RadioAltitudeFt = 2500, AltitudeFt = 3500 };
        _window.Hear(FmaHeard);
        Assert.True(ClarifierAsked);
    }

    [Fact]
    public void TheFloorIsAnOption_ZeroLeavesOnlyTheThreePhases()
    {
        var lever = new ScriptedFeature(FmaPhrase);
        using var router = CreateRouter(null, new SpeechOptions { ClarifierMinAglFt = 0 }, lever);
        _phases.SetPhase(FlightPhase.Approach);
        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = false, RadioAltitudeFt = 300, AltitudeFt = 1300 };

        _window.Hear(FmaHeard);

        Assert.True(ClarifierAsked);
    }

    // ---- issue #172: the clarifier's candidate is an expected reply, and saying it is a yes ----

    [Fact]
    public async Task WhileTheClarifierListens_TheCandidateIsAnExpectedReply_AndRepeatingItFires()
    {
        var feature = new ScriptedFeature(FmaPhrase);
        using var router = CreateRouter(feature);
        _phases.SetPhase(FlightPhase.Cruise);

        _window.Hear(FmaHeard);
        Assert.True(ClarifierAsked);
        Assert.Contains(FmaPhrase, _expectedReplies.ExpectedReplies);

        // 2026-10-10 23:07:34: the pilot answered with the command itself, not "yes".
        _window.Hear("Man flex SRS runway nav blue.");
        await WaitUntil(() => feature.Handled.Count > 0);

        Assert.Equal([FmaPhrase], feature.Handled);
        Assert.Empty(_expectedReplies.ExpectedReplies);
        Assert.DoesNotContain(_unmatched.Snapshot().Recent, u => u.Reason == "confirm-declined");
    }

    [Fact]
    public void TheOpenChecklistItemsPhrases_AreExpectedReplies()
    {
        using var router = CreateRouter();
        Assert.Empty(_expectedReplies.ExpectedReplies);

        _host.AwaitingItem = new ChecklistItemDefinition { Say = "Chocks", ExpectedResponse = "as required", AcceptedPhrases = ["as required", "set"] };
        Assert.Equal(["as required", "set", "as required"], _expectedReplies.ExpectedReplies);

        _host.AwaitingItem = null;
        Assert.Empty(_expectedReplies.ExpectedReplies);
    }

    // ---- issue #148: "read back …" never becomes a question --------------------------------

    [Fact]
    public void AReadBackPrefixedUtterance_IsNeverOfferedToTheQuestionHandler()
    {
        // 2026-10-10 20:35:47: "Read back Altimeter 1013." → fo.query → "I don't have that."
        var questions = new ScriptedQuestions();
        using var router = CreateRouter(questions);

        _window.Hear("Read back Altimeter 1013.");
        _window.Hear("read back altimeter standard");

        Assert.Empty(questions.Asked);
        Assert.Equal(2, _unmatched.Snapshot().Total);
    }

    [Fact]
    public void AReadBackPrefixedUtterance_GoesToTheValueParsers_OnceMore()
    {
        var questions = new ScriptedQuestions();
        var readbacks = new GreedyValueFeature("altimeter");
        using var router = CreateRouter(questions, readbacks);

        _window.Hear("Read back Altimeter 1013.");

        Assert.Equal(["Read back Altimeter 1013."], readbacks.Handled);
        Assert.Empty(questions.Asked);
    }

    private static ChecklistItemDefinition Item(params string[] accepted)
        => new()
        {
            Say = "Test item",
            AcceptedPhrases = [.. accepted],
        };

    [Fact]
    public void IdleUtterance_ReachesAnEnabledFeature()
    {
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(feature);

        _window.Hear("request refueling");

        Assert.Single(feature.Handled);
    }

    [Theory]
    [InlineData("tune the ils", "tune")]           // McduRadNavTuner vs RadioExecutor
    [InlineData("say v speeds", "speed")]          // commands.json vs FcuExecutor
    [InlineData("altitude star", "altitude")]      // PilotAnnouncement vs FcuExecutor
    [InlineData("one hundred knots", "knots")]     // RoleManager PM call vs FcuExecutor
    public void ExactPhrase_OutranksAGreedyValueParser(string phrase, string keyword)
    {
        // Issue #137: the value parsers used to get the raw text first and swallowed these
        // with "Say again — couldn't read the …" before their owner ever saw them.
        var greedy = new GreedyValueFeature(keyword);
        var owner = new ScriptedFeature(phrase);
        using var router = CreateRouter(greedy, owner);

        _window.Hear(phrase);

        Assert.Single(owner.Handled);
        Assert.Empty(greedy.Handled);
    }

    [Fact]
    public void FreeFormInstruction_StillReachesTheValueParserFirst()
    {
        var greedy = new GreedyValueFeature("speed");
        var owner = new ScriptedFeature("say v speeds");
        using var router = CreateRouter(greedy, owner);

        _window.Hear("set speed two one zero");

        Assert.Single(greedy.Handled);
        Assert.Empty(owner.Handled);
    }

    [Fact]
    public void ExactPhrase_OfADisabledOwner_StillGoesToTheValueParser()
    {
        // A switched-off feature owns nothing — its phrase is free-form text again.
        var greedy = new GreedyValueFeature("speed");
        var owner = new ScriptedFeature("say v speeds", enabled: false);
        using var router = CreateRouter(greedy, owner);

        _window.Hear("say v speeds");

        Assert.Single(greedy.Handled);
        Assert.Empty(owner.Handled);
    }

    [Fact]
    public void DisabledFeature_IsNeverOffered_AndItsPhraseIdleMisses()
    {
        var feature = new ScriptedFeature("request refueling", enabled: false);
        using var router = CreateRouter(feature);

        _window.Hear("request refueling");

        Assert.Empty(feature.Handled);
        // The utterance fell through the whole ladder → the did-not-catch flow spoke.
        Assert.NotEmpty(_arbiter.Requests);
    }

    [Fact]
    public void AcceptedAnswer_OutranksEverything_WhileAnItemIsPending()
    {
        var feature = new ScriptedFeature("checked");
        _host.AwaitingItem = Item("checked");
        _host.ResponsePending = true;
        _host.Accepts = text => text.Contains("checked", StringComparison.OrdinalIgnoreCase);
        using var router = CreateRouter(feature);

        _window.Hear("checked");

        Assert.Empty(feature.Handled);
        Assert.Contains(_host.Completed, c => c.Kind == RoutedResponseKind.Phrase);
    }

    [Fact]
    public void Feature_StaysReachable_WhileAnItemIsPending()
    {
        // Reference semantics: a handover or radio call must not become a failed answer.
        var feature = new ScriptedFeature("my aircraft");
        _host.AwaitingItem = Item("checked");
        _host.ResponsePending = true;
        using var router = CreateRouter(feature);

        _window.Hear("my aircraft");

        Assert.Single(feature.Handled);
        Assert.Empty(_host.Completed);
    }

    [Fact]
    public void Skip_GoesToTheMonitor_WhenOneIsActive_ElseToTheRunLoop()
    {
        _host.AwaitingItem = Item("checked");
        _host.ResponsePending = true;
        _host.MonitorSkipActive = true;
        using (CreateRouter())
        {
            _window.Hear("skip");
        }
        Assert.Equal(1, _host.MonitorSkipsCancelled);
        Assert.Empty(_host.Completed);

        _host.MonitorSkipActive = false;
        using (CreateRouter())
        {
            _window.Hear("skip");
        }
        Assert.Contains(_host.Completed, c => c.Kind == RoutedResponseKind.Skip);
    }

    [Fact]
    public void CancelAndRestart_RouteToTheRunLoop()
    {
        _host.AwaitingItem = Item("checked");
        _host.ResponsePending = true;
        using var router = CreateRouter();

        _window.Hear("cancel checklist");
        _window.Hear("restart checklist");

        Assert.Equal(1, _host.Cancelled);
        Assert.Equal(1, _host.Restarted);
    }

    [Fact]
    public void BorrowedMic_SuppressesRouting()
    {
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(feature);

        using (_mic.Borrow("dialogue"))
        {
            _window.Hear("request refueling");
        }

        Assert.Empty(feature.Handled);
    }

    // ---- free-form questions (issue #149) ------------------------------------------------------

    private sealed class ScriptedQuestions(bool enabled = true, bool take = true) : IFreeFormQuestionHandler
    {
        public List<string> Asked { get; } = [];
        public bool Enabled => enabled;

        public bool TryAsk(string rawUtterance)
        {
            Asked.Add(rawUtterance);
            return take;
        }
    }

    [Fact]
    public void Question_IsOfferedTheRawText_OnlyAfterNothingElseMatched()
    {
        var questions = new ScriptedQuestions();
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(questions, feature);

        _window.Hear("what is our fuel on board right now");

        Assert.Equal("what is our fuel on board right now", Assert.Single(questions.Asked));
        Assert.Empty(feature.Handled);
        Assert.Empty(_arbiter.Requests);                        // the handler took it: no did-not-catch line
    }

    [Fact]
    public void ExactPhrase_BeatsTheQuestionHandler()
    {
        var questions = new ScriptedQuestions();
        var feature = new ScriptedFeature("what is our fuel state");   // a feature that OWNS a question-shaped phrase
        using var router = CreateRouter(questions, feature);

        _window.Hear("what is our fuel state");

        Assert.Single(feature.Handled);
        Assert.Empty(questions.Asked);
    }

    // ---- rc.20, CF: the captain repeats the FO's last line ----

    /// <summary>What the FO said lately, as the arbiter publishes it — empty by default.</summary>
    private readonly SpeechStatusStore _speechStatus = new();

    private void FoSaid(string text, TimeSpan ago, string outcome = "Spoken")
        => _speechStatus.Update(s => s with
        {
            RecentUtterances = [.. s.RecentUtterances, new UtteranceView(DateTimeOffset.UtcNow - ago, text, "Normal", "test", outcome)],
        });

    [Fact]
    public async Task TheCaptainsRepeatOfTheFoLine_IsTakenSilently_AndLogged()
    {
        _routerEvents = SpeechTestSupport.TempEventLog();
        var questions = new ScriptedQuestions(take: false);
        using var router = CreateRouter(questions, new ScriptedFeature("request refueling"));
        FoSaid("De-icing complete — packs on, ditching off.", TimeSpan.FromSeconds(9));

        _window.Hear("Paxson Ditchingoff.");

        Assert.Empty(_arbiter.Requests);          // no "Didn't catch that."
        Assert.Empty(questions.Asked);            // and the language model is not asked
        var echo = Assert.Single((await RouterEvents()).Where(e => e.GetProperty("type").GetString() == "voice.pilot-echo"));
        Assert.Equal("Paxson Ditchingoff.", echo.GetProperty("payload").GetProperty("heard").GetString());
        Assert.Equal("De-icing complete — packs on, ditching off.", echo.GetProperty("payload").GetProperty("line").GetString());
    }

    [Fact]
    public void ARepeatOfAnOldLine_OrOtherWords_StillGetsTheDidNotCatchLine()
    {
        using var router = CreateRouter(new ScriptedFeature("request refueling"));
        FoSaid("De-icing complete — packs on, ditching off.", TimeSpan.FromSeconds(40));
        _window.Hear("Paxson Ditchingoff.");
        Assert.Single(_arbiter.Requests);

        FoSaid("Flaps one set.", TimeSpan.FromSeconds(2));
        _window.Hear("umm what was that noise");
        Assert.Equal(2, _arbiter.Requests.Count);
    }

    [Fact]
    public void Question_NotTaken_FallsThroughToTheDidNotCatchLine()
    {
        var questions = new ScriptedQuestions(take: false);
        using var router = CreateRouter(questions, new ScriptedFeature("request refueling"));

        _window.Hear("umm what was that noise");

        Assert.Single(questions.Asked);
        Assert.Single(_arbiter.Requests);
        Assert.Equal("reject", _arbiter.Requests[0].Tag);
    }

    [Fact]
    public void Question_NotOffered_WhenDisabled_OnTheOfflineEngine_OrWhileADialogueOwnsTheMic()
    {
        var disabled = new ScriptedQuestions(enabled: false);
        using (var router = CreateRouter(disabled, new ScriptedFeature("request refueling")))
        {
            _window.Hear("what is our fuel on board right now");
            Assert.Empty(disabled.Asked);
            Assert.Single(_arbiter.Requests);                   // the ordinary reject
        }

        _arbiter.Requests.Clear();
        var offline = new ScriptedQuestions();
        _window.FreeFormCapable = false;
        using (var router = CreateRouter(offline, new ScriptedFeature("request refueling")))
        {
            _window.Hear("what is our fuel on board right now");
            Assert.Empty(offline.Asked);
        }

        _window.FreeFormCapable = true;
        _arbiter.Requests.Clear();
        var borrowed = new ScriptedQuestions();
        using (var router = CreateRouter(borrowed, new ScriptedFeature("request refueling")))
        using (_mic.Borrow("dialogue"))
        {
            _window.Hear("what is our fuel on board right now");
            Assert.Empty(borrowed.Asked);
            Assert.Empty(_arbiter.Requests);
        }
    }

    [Fact]
    public void Question_NotOffered_WhileAChecklistItemAwaitsItsAnswer()
    {
        var questions = new ScriptedQuestions();
        using var router = CreateRouter(questions, new ScriptedFeature("request refueling"));
        _host.AwaitingItem = Item("checked");
        _host.ResponsePending = true;

        _window.Hear("what is our fuel on board right now");

        Assert.Empty(questions.Asked);                          // the item's own flow answers
    }

    // ---- Heard but not understood (issue #112) ----

    [Fact]
    public void IdleMiss_IsRecordedAsACandidate_WithContextAndReason()
    {
        using var router = CreateRouter(new ScriptedFeature("request refueling"));

        _window.Hear("umm what was that noise");
        _window.Hear("Umm, what was that noise?");

        var snapshot = _unmatched.Snapshot();
        Assert.Equal(2, snapshot.Total);
        var group = Assert.Single(snapshot.Groups());
        Assert.Equal(2, group.Count);                           // normalized: one phrase, two hearings
        Assert.Equal(["idle"], group.Contexts);
        Assert.All(snapshot.Recent, u => Assert.False(u.Suppressed));
        Assert.All(snapshot.Recent, u => Assert.Equal("reject", u.Reason));
    }

    [Fact]
    public void HandledUtterance_AndAnAnsweredQuestion_AreNeverUnmatched()
    {
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(new ScriptedQuestions(), feature);

        _window.Hear("request refueling");                      // a feature took it
        _window.Hear("what is our fuel on board right now");   // the question handler took it

        Assert.Single(feature.Handled);
        Assert.Equal(0, _unmatched.Snapshot().Total);
    }

    [Fact]
    public void DisabledFeaturePhrase_IsUnmatched_WithTheNoHandlerReason()
    {
        using var router = CreateRouter(new ScriptedFeature("request refueling", enabled: false));

        _window.Hear("request refueling");

        var miss = Assert.Single(_unmatched.Snapshot().Recent);
        Assert.Equal("request refueling", miss.Normalized);
        Assert.Contains(miss.Reason, new[] { "reject", "no-handler" }); // outside the grammar, or snapped and unclaimed
    }

    [Fact]
    public void NonAnswer_WhileAnItemIsPending_IsRecordedAgainstThatLine()
    {
        _host.AwaitingItem = Item("set");
        _host.ResponsePending = true;
        using var router = CreateRouter(new ScriptedFeature("request refueling"));

        _window.Hear("umm what was that noise");

        var miss = Assert.Single(_unmatched.Snapshot().Recent);
        Assert.Equal("checklist: Test item", miss.Context);
        Assert.Contains(miss.Reason, new[] { "reject", "not-an-answer" });
        // Either way the item's own flow answers (NotCaught, or a Phrase that fails acceptance).
        Assert.Single(_host.Completed);
    }

    [Fact]
    public void TrackingOff_RecordsNothing_ButTheDidNotCatchLineStillSpeaks()
    {
        using var router = CreateRouter(null, new SpeechOptions { TrackUnmatched = false }, new ScriptedFeature("request refueling"));

        _window.Hear("umm what was that noise");

        Assert.Equal(0, _unmatched.Snapshot().Total);
        Assert.Single(_arbiter.Requests);
    }

    // ---- owner request 2026-10-25: "you're welcome" behind its gate -------------------------

    private bool CourtesyAnswered => _arbiter.Requests.Any(r => r.Tag == "courtesy");

    [Fact]
    public void ThankYou_RightAfterACommand_WithTheSwitchOn_IsAnswered()
    {
        var lever = new ScriptedFeature("gear up");
        using var router = CreateRouter(null, new SpeechOptions { AnswerCourtesies = true }, lever);

        _window.Hear("gear up");
        _window.Hear("Thank you.");

        Assert.Equal(["gear up"], lever.Handled);
        var reply = Assert.Single(_arbiter.Requests, r => r.Tag == "courtesy");
        Assert.Equal("You're welcome, Captain.", reply.Text);
        Assert.Empty(_unmatched.Snapshot().Recent);
    }

    // ---- rc.22, EE: "Thank you. That is interesting." after an answer got "Didn't catch that." ----

    [Fact]
    public void ThanksWithAComment_RightAfterTheFoActed_GetsTheCourtesyReply()
    {
        var lever = new ScriptedFeature("gear up");
        using var router = CreateRouter(null, new SpeechOptions { AnswerCourtesies = true }, lever);

        _window.Hear("gear up");
        _window.Hear("Thank you. That is interesting.");

        Assert.Equal(["gear up"], lever.Handled);
        Assert.Single(_arbiter.Requests, r => r.Tag == "courtesy");
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag is "reject" or "clarifier");
        Assert.Empty(_unmatched.Snapshot().Recent);
    }

    [Fact]
    public void ThanksWithAComment_WithTheSwitchOff_IsTakenSilently()
    {
        var lever = new ScriptedFeature("gear up");
        using var router = CreateRouter(lever);

        _window.Hear("gear up");
        _window.Hear("Thank you. That is interesting.");

        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag is "reject" or "clarifier" or "courtesy");
        Assert.Empty(_unmatched.Snapshot().Recent);
    }

    [Fact]
    public void ThanksAndACommand_StillRoutesTheCommand()
    {
        var gearUp = new ScriptedFeature("gear up");
        var gearDown = new ScriptedFeature("gear down");
        using var router = CreateRouter(null, new SpeechOptions { AnswerCourtesies = true }, gearUp, gearDown);

        _window.Hear("gear up");
        _window.Hear("Thanks, gear down.");

        Assert.Equal(["gear down"], gearDown.Handled);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "courtesy");
    }

    // ---- commit BL, 2026-12-19: courtesy words and a doubtful filler are taken silently ----

    [Theory]
    [InlineData("Thank you. Very informative.")]
    [InlineData("Acknowledged.")]
    public async Task CourtesyWords_RightAfterTheFoActed_AreTakenSilently(string heard)
    {
        var lever = new ScriptedFeature("gear up");
        _routerEvents = SpeechTestSupport.TempEventLog();
        using var router = CreateRouter(lever);

        _window.Hear("gear up");
        _window.Hear(heard);

        Assert.Equal(["gear up"], lever.Handled);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag is "reject" or "advisory" or "clarifier");
        Assert.Empty(_unmatched.Snapshot().Recent);
        var absorbed = Assert.Single(await RouterEvents(), e => e.GetProperty("type").GetString() == "voice.idle-absorbed");
        Assert.Equal("courtesy", absorbed.GetProperty("payload").GetProperty("kind").GetString());
        Assert.Equal(heard, absorbed.GetProperty("payload").GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("Thank you, gear up.")]
    [InlineData("Acknowledged, gear up.")]
    [InlineData("Okay, gear up.")]
    public void CourtesyWordsWithACommand_AreNotSwallowed(string heard)
    {
        var lever = new ScriptedFeature("gear up");
        using var router = CreateRouter(lever);

        _window.Hear("gear up");
        _window.Hear(heard);

        // The command is done, or the First Officer asks: the words are never taken silently.
        Assert.True(
            lever.Handled.Count == 2 || _arbiter.Requests.Any(r => r.Tag is "reject" or "clarifier"),
            "the command inside the courtesy words was swallowed");
    }

    [Fact]
    public void CourtesyWords_WithNothingRecent_GetTheDidNotCatchLine_AsBefore()
    {
        using var router = CreateRouter(new ScriptedFeature("gear up"));

        _window.Hear("Very informative.");

        Assert.Contains(_arbiter.Requests, r => r.Tag == "reject");
    }

    [Fact]
    public void ADoubtfulHmm_IsDropped_AClearOneIsNot()
    {
        using var router = CreateRouter(new ScriptedFeature("gear up"));

        _window.Hear("Hmm.", peakSpeechProb: 0.593);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "reject");
        Assert.Empty(_unmatched.Snapshot().Recent);

        _window.Hear("Hmm.", peakSpeechProb: 1.0);
        Assert.Contains(_arbiter.Requests, r => r.Tag == "reject");
    }

    [Fact]
    public void ThankYou_WithTheSwitchOff_StaysSilent()
    {
        var lever = new ScriptedFeature("gear up");
        using var router = CreateRouter(lever);

        _window.Hear("gear up");
        _window.Hear("Thank you.");

        Assert.False(CourtesyAnswered);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "did-not-catch");
    }

    [Fact]
    public void ThankYou_WithNothingRecent_TheCruiseBreath_StaysSilent()
    {
        using var router = CreateRouter(null, new SpeechOptions { AnswerCourtesies = true }, new ScriptedFeature("gear up"));

        _window.Hear("Thank you.");

        Assert.False(CourtesyAnswered);
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void Cheers_IsNeverASayAgain_EvenSwitchedOff()
    {
        using var router = CreateRouter(new ScriptedFeature("gear up"));

        _window.Hear("Cheers.");

        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void ThankYou_InTheInitialClimb_StaysSilent()
    {
        var lever = new ScriptedFeature("gear up");
        using var router = CreateRouter(null, new SpeechOptions { AnswerCourtesies = true }, lever);
        _phases.SetPhase(FlightPhase.InitialClimb);

        _window.Hear("gear up");
        _window.Hear("Thank you.");

        Assert.False(CourtesyAnswered);
    }

    // ---- EFHK 2026-12-11 (rc.15): the lookout call and the greetings ----

    private string? CrewCallReply => _arbiter.Requests.SingleOrDefault(r => r.Tag == "crew-call")?.Text;

    [Fact]
    public void ClearLeftSide_InTheTaxi_WithTheSwitchOn_IsAnsweredClearRightSide()
    {
        // 02:58:01Z "Clear left side." -> fo.query mode geo, "We're at Helsinki Vantaa, in southern Finland ...".
        var questions = new ScriptedQuestions();
        _phases.SetPhase(FlightPhase.TaxiOut);
        using var router = CreateRouter(questions, new SpeechOptions { AnswerCrewCalls = true }, new ScriptedFeature("gear up"));

        _window.Hear("Clear left side.");

        Assert.Equal("Clear right side.", CrewCallReply);
        Assert.Empty(questions.Asked);
        Assert.Empty(_unmatched.Snapshot().Recent);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "did-not-catch");
    }

    [Fact]
    public void ClearLeftSide_WithTheSwitchOff_IsNeitherAQuestionNorASayAgain()
    {
        var questions = new ScriptedQuestions();
        _phases.SetPhase(FlightPhase.TaxiOut);
        using var router = CreateRouter(questions, new ScriptedFeature("gear up"));

        _window.Hear("Clear left side.");

        Assert.Empty(_arbiter.Requests);
        Assert.Empty(questions.Asked);
    }

    [Fact]
    public void ClearLeftSide_InTheAir_IsAbsorbed_EvenWithTheSwitchOn()
    {
        var questions = new ScriptedQuestions();
        _phases.SetPhase(FlightPhase.Cruise);
        using var router = CreateRouter(questions, new SpeechOptions { AnswerCrewCalls = true }, new ScriptedFeature("gear up"));

        _window.Hear("Clear left side.");

        Assert.Empty(_arbiter.Requests);
        Assert.Empty(questions.Asked);
    }

    // LGTS 2026-12-12 (rc.16) 01:18:32Z, PushbackAndStart: "Are we clear on the right side?"
    // -> fo.query mode flight -> "Not fully clear, Captain - we've got the right navigation
    // light unserviceable, MEL category C ...".
    [Theory]
    [InlineData("Are we clear on the right side?", "Clear right side.")]
    [InlineData("Is the left side clear?", "Clear left side.")]
    public void ALookoutQuestion_OnTheGround_WithTheSwitchOn_IsAnsweredForTheSideAsked_NeverByTheLlm(string heard, string reply)
    {
        _window.FreeFormCapable = true;
        var questions = new ScriptedQuestions();
        var speech = new SpeechOptions { AnswerCrewCalls = true };
        speech.FoQuestions.Enabled = true;
        _phases.SetPhase(FlightPhase.PushbackAndStart);
        using var router = CreateRouter(questions, speech, new ScriptedFeature("gear up"));

        _window.Hear(heard);

        Assert.Equal(reply, CrewCallReply);
        Assert.Empty(questions.Asked);
        Assert.Empty(_unmatched.Snapshot().Recent);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "did-not-catch");
    }

    [Theory]
    [InlineData(FlightPhase.PushbackAndStart, false)] // switch off: absorbed like the statement
    [InlineData(FlightPhase.Cruise, true)]            // airborne: absorbed, switch on or off
    [InlineData(FlightPhase.Cruise, false)]
    public void ALookoutQuestion_OutsideItsGate_IsAbsorbed_AndNeverReachesTheLlm(FlightPhase phase, bool answer)
    {
        _window.FreeFormCapable = true;
        var questions = new ScriptedQuestions();
        var speech = new SpeechOptions { AnswerCrewCalls = answer };
        speech.FoQuestions.Enabled = true;
        _phases.SetPhase(phase);
        using var router = CreateRouter(questions, speech, new ScriptedFeature("gear up"));

        _window.Hear("Are we clear on the right side?");

        Assert.Empty(_arbiter.Requests);
        Assert.Empty(questions.Asked);
    }

    [Theory]
    [InlineData("Welcome aboard.", "Thank you, Captain.")]   // 02:13:54Z -> "Repeat please."
    [InlineData("How you doing?", "Good, thanks, Captain.")] // 02:48:31Z -> "Didn't catch that."
    public void AGreeting_WithTheSwitchOn_GetsAShortReply_AndOffIsSilent(string heard, string reply)
    {
        _phases.SetPhase(FlightPhase.Preflight);
        using (CreateRouter(null, new SpeechOptions { AnswerCrewCalls = true }, new ScriptedFeature("gear up")))
        {
            _window.Hear(heard);
            Assert.Equal(reply, CrewCallReply);
            Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "did-not-catch");
        }

        _arbiter.Requests.Clear();
        using (CreateRouter(new ScriptedFeature("gear up")))
        {
            _window.Hear(heard);
            Assert.Empty(_arbiter.Requests);
        }
    }

    [Fact]
    public void ACrewCall_NeverTakesAPhraseSomebodyOwns()
    {
        var owner = new ScriptedFeature("clear left side");
        _phases.SetPhase(FlightPhase.TaxiOut);
        using var router = CreateRouter(null, new SpeechOptions { AnswerCrewCalls = true }, owner);

        _window.Hear("Clear left side.");

        Assert.Equal(["clear left side"], owner.Handled);
        Assert.Null(CrewCallReply);
    }

    [Fact]
    public void AGreeting_LongEnoughForSmallTalk_IsLeftToSmallTalk()
    {
        _window.FreeFormCapable = true;
        var questions = new ScriptedQuestions();
        var speech = new SpeechOptions { AnswerCrewCalls = true };
        speech.FoQuestions.Enabled = true;
        speech.FoQuestions.SmallTalk = true;
        _phases.SetPhase(FlightPhase.Cruise);
        using var router = CreateRouter(questions, speech, new ScriptedFeature("gear up"));

        _window.Hear("How are you doing today?");

        Assert.Equal(["How are you doing today?"], questions.Asked);
        Assert.Null(CrewCallReply);
    }

    // 2026-12-12: the greeting step runs before the intent tier and must not take a command.
    [Theory]
    [InlineData("Welcome aboard, gear down.", "gear down")]
    [InlineData("Welcome aboard flaps one", "flaps one")]
    public async Task AWelcomeWithACommand_IsNotAGreeting_AndReachesTheCommand(string heard, string command)
    {
        _window.FreeFormCapable = true;
        _intent = new FakeIntentResolver { Tier = "auto" };
        _intent.Picks[heard] = command;   // the resolver is asked with the words as heard
        var feature = new ScriptedFeature(command);
        _phases.SetPhase(FlightPhase.Preflight);
        using var router = CreateRouter(null, new SpeechOptions { AnswerCrewCalls = true, IntentTier = "auto" }, feature);

        _window.Hear(heard);
        await WaitUntil(() => feature.Handled.Count > 0);

        Assert.Equal([command], feature.Handled);
        Assert.Equal([heard], _intent.Asked);
        Assert.Null(CrewCallReply);
    }

    // ---- the intent tier (owner request 2026-11-07) ----

    [Fact]
    public async Task IntentTier_Auto_FiresTheModelsPick_AsIfHeardExactly()
    {
        _window.FreeFormCapable = true;
        _intent = new FakeIntentResolver { Tier = "auto" };
        _intent.Picks["can we get the people on"] = "start boarding";
        var boarding = new ScriptedFeature("start boarding");
        using var router = CreateRouter(null, new SpeechOptions { IntentTier = "auto" }, boarding);

        _window.Hear("can we get the people on");
        await WaitUntil(() => boarding.Handled.Count > 0);

        Assert.Equal(["start boarding"], boarding.Handled);
        Assert.Equal(["can we get the people on"], _intent.Asked);
    }

    [Fact]
    public async Task IntentTier_NoPick_FallsToTheDidNotCatchLine()
    {
        _window.FreeFormCapable = true;
        _intent = new FakeIntentResolver { Tier = "auto" };
        var boarding = new ScriptedFeature("start boarding");
        using var router = CreateRouter(null, new SpeechOptions { IntentTier = "auto" }, boarding);

        _window.Hear("what a lovely morning it is");
        await WaitUntil(() => _arbiter.Requests.Count > 0);

        Assert.Empty(boarding.Handled);
        Assert.Single(_intent.Asked);
        Assert.NotEmpty(_arbiter.Requests); // the did-not-catch line, as before
    }

    [Fact]
    public async Task IntentTier_StandsDown_OnTheOfflineEngine_AndWhenOff()
    {
        _window.FreeFormCapable = false;
        _intent = new FakeIntentResolver { Tier = "auto" };
        _intent.Picks["can we get the people on"] = "start boarding";
        var boarding = new ScriptedFeature("start boarding");
        using var router = CreateRouter(null, new SpeechOptions { IntentTier = "auto" }, boarding);

        _window.Hear("can we get the people on");
        await WaitUntil(() => _arbiter.Requests.Count > 0);
        Assert.Empty(_intent.Asked);
        Assert.Empty(boarding.Handled);

        _window.FreeFormCapable = true;
        _intent.Enabled = false; // tier off, or the model unhealthy
        _window.Hear("can we get the people on");
        await WaitUntil(() => _arbiter.Requests.Count > 1);
        Assert.Empty(_intent.Asked);
        Assert.Empty(boarding.Handled);
    }

    // ---- issue #205: EGLL→LOWW 2026-11-14 — "Say again — which field?" over a checklist line ----

    /// <summary>The Descent checklist's line, as shipped.</summary>
    private static readonly ChecklistItemDefinition LandingElevation = new()
    {
        Say = "Landing Elevation", ExpectedResponse = "SET", AcceptedPhrases = ["set", "auto"],
    };

    /// <summary>The real FCU feature — the one that says "which field?".</summary>
    private ProsimCompanion.Speech.Fcu.FcuExecutor CreateFcu()
    {
        var eventLog = SpeechTestSupport.TempEventLog();
        return new ProsimCompanion.Speech.Fcu.FcuExecutor(
            Mock.Of<IProsimDataRefs>(),
            new ProsimCompanion.Speech.Roles.RoleManager(
                _arbiter, _phases, eventLog, NullLogger<ProsimCompanion.Speech.Roles.RoleManager>.Instance),
            _arbiter,
            eventLog,
            NullLogger<ProsimCompanion.Speech.Fcu.FcuExecutor>.Instance);
    }

    [Fact]
    public void WhichField_IsTheFcuParsersClarifier_ForANumberWithAnFcuWordAndNoField()
    {
        using var fcu = CreateFcu();
        using var router = CreateRouter(fcu);

        _window.Hear("Six hundred feet.");

        var clarifier = Assert.Single(_arbiter.Requests);
        Assert.Equal("clarifier", clarifier.Tag);
        Assert.Equal("Say again — which field?.", clarifier.Text); // the flight's line, to the letter
    }

    [Theory]
    [InlineData("Six hundred feet.")]
    [InlineData("Eight.")]                  // 06:18:38Z, then rejected as not-an-answer
    [InlineData("Six hundred feet, set.")]
    public void TheValueReadBack_OnLandingElevation_CompletesTheLine_AndNoClarifierIsAsked(string heard)
    {
        _host.AwaitingItem = LandingElevation;
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => SpokenChecklistEngine.IsAccepted(LandingElevation, text);
        using var fcu = CreateFcu();
        using var router = CreateRouter(fcu);

        _window.Hear(heard);

        Assert.Equal([(RoutedResponseKind.Phrase, heard)], _host.Completed);
        Assert.Empty(_arbiter.Requests);
        Assert.Empty(_unmatched.Snapshot().Recent);
    }

    // ---- issue #205, the first report (2026-11-01): the minimums read-back took the answer ----

    /// <summary>The Descent checklist's "Minimum" line of an OLDER descent.json (before
    /// 1b8c570a): only "set". A pilot's edited file is kept across updates (ADR-0007).</summary>
    private static readonly ChecklistItemDefinition MinimumOldFile = new()
    {
        Say = "Minimum", ExpectedResponse = "SET", AcceptedPhrases = ["set"],
    };

    private readonly List<string> _readbackLogs = [];

    /// <summary>The real stand-alone read-back feature, switched on.</summary>
    private ProsimCompanion.Speech.Monitoring.StandaloneReadbacks CreateReadbacks()
    {
        var sop = new SopOptions();
        sop.Monitoring.Readbacks.Enabled = true;
        var dataRefs = new Mock<IProsimDataRefs> { DefaultValue = DefaultValue.Mock }.Object;
        var briefing = ProsimCompanion.Core.Tests.TechLog.OptionsSupport.Monitor(new BriefingOptions());
        var log = SpeechTestSupport.TempEventLog();
        _readbackLogs.Add(log.Path);
        _readbackLog = log;
        return new ProsimCompanion.Speech.Monitoring.StandaloneReadbacks(
            ProsimCompanion.Core.Tests.TechLog.OptionsSupport.Monitor(sop),
            _phases,
            new ProsimCompanion.Speech.Briefings.ProcedureSource(
                briefing, dataRefs,
                new ProsimCompanion.Speech.Briefings.DfdNavDataProvider(
                    briefing, ProsimCompanion.Core.Tests.TechLog.OptionsSupport.Monitor(new ProsimOptions()),
                    NullLogger<ProsimCompanion.Speech.Briefings.DfdNavDataProvider>.Instance),
                NullLogger<ProsimCompanion.Speech.Briefings.ProcedureSource>.Instance),
            new ArrivalMinimaStore(),
            dataRefs,
            _arbiter,
            log,
            NullLogger<ProsimCompanion.Speech.Monitoring.StandaloneReadbacks>.Instance);
    }

    private ProsimCompanion.Core.EventLog.JsonlEventLog? _readbackLog;

    private async Task<string[]> ReadbackEventsAsync()
    {
        await _readbackLog!.DisposeAsync();
        return File.ReadAllLines(_readbackLogs[^1]);
    }

    [Fact]
    public async Task Idle_TheMinimumsReadBack_IsStillTheReadBackFeatures()
    {
        using var readbacks = CreateReadbacks();
        using var router = CreateRouter(readbacks);

        _window.Hear("Minimums one eight seven.");

        Assert.Equal("fo.readback", Assert.Single(_arbiter.Requests).Tag);
        Assert.Contains(await ReadbackEventsAsync(), l => l.Contains("\"type\":\"fo.readback\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Minimums one eight seven.")]      // the 2026-11-01 answer: fo.readback {kind minimums, said 187}
    [InlineData("Minimums 187.")]
    [InlineData("Decision altitude one eight seven feet.")]
    [InlineData("Minimum one eight seven.")]
    [InlineData("187")]
    public async Task TheIssuesSequence_OnTheMinimumLineOfAnOlderFile_TheAnswerCompletesTheLine_AndThereIsNoReadBack(string heard)
    {
        // 01:01:00Z the line opened, 01:02:04Z the reminder - the line still awaits its answer.
        _host.AwaitingItem = MinimumOldFile;
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => SpokenChecklistEngine.IsAccepted(MinimumOldFile, text);
        using var readbacks = CreateReadbacks();
        using var router = CreateRouter(readbacks);

        _window.Hear(heard);                                                     // 01:02:12Z

        Assert.Equal([(RoutedResponseKind.Phrase, heard)], _host.Completed);     // the line is answered at once
        Assert.Empty(_arbiter.Requests);                                         // no "…, checked." from the read-back
        Assert.Empty(_unmatched.Snapshot().Recent);
        Assert.DoesNotContain(await ReadbackEventsAsync(), l => l.Contains("fo.readback", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnALineThatDoesNotTakeTheValue_TheReadBackFeatureDeclines_AndTheLinesOwnFlowAnswers()
    {
        // An edited line with no "set" / "checked" of its own: the read-back is not accepted,
        // and the read-back feature must not take it either (the line stayed open for a minute).
        var edited = new ChecklistItemDefinition { Say = "Minimum", AcceptedPhrases = ["confirmed"] };
        _host.AwaitingItem = edited;
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => SpokenChecklistEngine.IsAccepted(edited, text);
        using var readbacks = CreateReadbacks();
        using var router = CreateRouter(readbacks);

        _window.Hear("Minimums one eight seven.");

        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "fo.readback");
        Assert.Single(_host.Completed);                                          // handed to the line: its "didn't catch that" flow
        Assert.Equal("not-an-answer", Assert.Single(_unmatched.Snapshot().Recent).Reason);
        var events = await ReadbackEventsAsync();
        Assert.DoesNotContain(events, l => l.Contains("\"type\":\"fo.readback\"", StringComparison.Ordinal));
        var left = Assert.Single(events, l => l.Contains("\"type\":\"fo.readback-left-to-checklist\"", StringComparison.Ordinal));
        Assert.Contains("\"kind\":\"minimums\"", left, StringComparison.Ordinal);
        Assert.Contains("\"said\":\"187\"", left, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReadBackOfAnotherSubject_IsNotTheLinesAnswer_AndIsNotTakenByTheFeature()
    {
        _host.AwaitingItem = MinimumOldFile;
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => SpokenChecklistEngine.IsAccepted(MinimumOldFile, text);
        using var readbacks = CreateReadbacks();
        using var router = CreateRouter(readbacks);

        _window.Hear("Runway two seven right.");

        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "fo.readback");
        Assert.Equal("not-an-answer", Assert.Single(_unmatched.Snapshot().Recent).Reason);
        Assert.Contains(await ReadbackEventsAsync(), l => l.Contains("fo.readback-left-to-checklist", StringComparison.Ordinal) && l.Contains("\"kind\":\"runway\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARequestThatOpensWithReadBack_IsStillAnswered_WhileALineWaits()
    {
        _host.AwaitingItem = MinimumOldFile;
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => SpokenChecklistEngine.IsAccepted(MinimumOldFile, text);
        using var readbacks = CreateReadbacks();
        using var router = CreateRouter(readbacks);

        _window.Hear("Read back minimums one eight seven.");

        Assert.Empty(_host.Completed);                                           // a command, not the line's answer
        Assert.Equal("fo.readback", Assert.Single(_arbiter.Requests).Tag);
        Assert.Contains(await ReadbackEventsAsync(), l => l.Contains("\"type\":\"fo.readback\"", StringComparison.Ordinal));
    }

    [Fact]
    public void WhileALineIsPending_TheFcuDoesNotAskAboutWordsItCannotPlace_TheLinesOwnFlowAnswers()
    {
        // A line that takes no value ("Descent Briefing … completed"): the number is not its
        // answer, and it is not the FCU's question either.
        _host.AwaitingItem = new ChecklistItemDefinition { Say = "Descent Briefing", AcceptedPhrases = ["complete", "completed", "confirmed"] };
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => SpokenChecklistEngine.IsAccepted(_host.AwaitingItem, text);
        using var fcu = CreateFcu();
        using var router = CreateRouter(fcu);

        _window.Hear("Six hundred feet.");

        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "clarifier");
        Assert.Equal([(RoutedResponseKind.Phrase, "Six hundred feet.")], _host.Completed); // fails acceptance there → "Didn't catch that", once
        var miss = Assert.Single(_unmatched.Snapshot().Recent);
        Assert.Equal("checklist: Descent Briefing", miss.Context);
        Assert.Equal("not-an-answer", miss.Reason);
    }

    [Fact]
    public void WhileALineIsPending_ACompleteFcuInstruction_IsStillTheFcus()
    {
        // Reference semantics kept: the FCU acts on what it can read (here it answers that the
        // captain is flying), it only stops asking.
        _host.AwaitingItem = new ChecklistItemDefinition { Say = "Descent Briefing", AcceptedPhrases = ["completed"] };
        _host.ResponsePending = true;
        _host.IsIdle = false;
        using var fcu = CreateFcu();
        using var router = CreateRouter(fcu);

        _window.Hear("turn left heading two two zero");

        Assert.Empty(_host.Completed);
        Assert.Contains(_arbiter.Requests, r => r.Text == "You're pilot flying — the FCU is yours.");
    }

    [Fact]
    public void TheLinesAnswer_AsHeard_WinsOverAFeatureThatOwnsTheSameWords()
    {
        // The item window carries every feature phrase: the interpreter resolves the transcript
        // to the feature's phrase, and only the transcript itself is the line's answer.
        var feature = new ScriptedFeature("six hundred feet");
        _host.AwaitingItem = LandingElevation;
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => text == "Six hundred feet.";
        using var router = CreateRouter(feature);

        _window.Hear("Six hundred feet.");

        Assert.Empty(feature.Handled);
        Assert.Equal([(RoutedResponseKind.Phrase, "Six hundred feet.")], _host.Completed);
    }

    // ---- EGLL→EFHK on rc.13, 2026-12-10: checklists listen better ----------------------------

    private static readonly ChecklistItemDefinition Strobe = new() { Say = "Strobe", AcceptedPhrases = ["on", "set"] };
    private static readonly ChecklistItemDefinition FlightControls = new() { Say = "Flight Controls", AcceptedPhrases = ["checked", "check"] };

    private static List<ChecklistDefinition> FlightChecklists() =>
    [
        new() { Checklist = "Taxi", Items = [FlightControls] },
        new() { Checklist = "Lineup", Items = [new() { Say = "Cabin", AcceptedPhrases = ["ready"] }, Strobe] },
        new() { Checklist = "Landing", Items = [new() { Say = "Gear", AcceptedPhrases = ["down"] }] },
        new() { Checklist = "Taxi In", Items = [new() { Say = "A P U", AcceptedPhrases = ["as required"] }] },
    ];

    private void HoldLineupAtStrobe()
    {
        _definitions = FlightChecklists();
        _host.HeldItem = Strobe;
        _host.ActiveChecklist = "Lineup";
        _host.ResponsePending = true;
        _host.IsIdle = false;
    }

    [Theory]
    [InlineData("continue checklist")]
    [InlineData("Continue checklist.")]
    [InlineData("continue the checklist")]
    [InlineData("Resume the checklist.")]
    [InlineData("resume checklist")]
    [InlineData("okay, continue the checklist please")]
    public void HeldChecklist_EveryResumeForm_IsTheResumeWord_NeverAClarifier(string heard)
    {
        // 00:52:45Z: "Continue checklist." on the held Lineup checklist was answered with
        // "Say again — did you mean Landing checklist?".
        HoldLineupAtStrobe();
        using var router = CreateRouter();

        _window.Hear(heard);

        Assert.Equal([(RoutedResponseKind.Phrase, VoiceCommands.Resume)], _host.Completed);
        Assert.Empty(_host.Started);
        Assert.Empty(_arbiter.Requests);
    }

    [Theory]
    [InlineData("continue checklist")]
    [InlineData("continue the checklist")]
    [InlineData("resume the checklist")]
    public void ResumeSynonyms_AreGlobalCommands_AndResumeWords(string phrase)
    {
        Assert.Contains(phrase, VoiceCommands.All);
        Assert.Contains(phrase, VoiceCommands.ResumeWords);
        Assert.Equal("resume checklist", ChecklistControlWords.AtEdge($"right {phrase}"));

        // A host that does not say which line it holds (the hold window alone): the phrase
        // still arrives as a phrase for the hold loop, which knows the resume words.
        _host.ResponsePending = true;
        _host.IsIdle = false;
        using var router = CreateRouter();

        _window.Hear(phrase);

        Assert.Equal([(RoutedResponseKind.Phrase, phrase)], _host.Completed);
    }

    [Fact]
    public void BareContinue_FullyIdle_IsStillNotAChecklistWord()
    {
        // Issue #127: idle, "continue" is the minimums decision call and goes to the features.
        var feature = new ScriptedFeature("continue");
        using var router = CreateRouter(feature);

        _window.Hear("continue");

        Assert.Equal(["continue"], feature.Handled);
        Assert.Empty(_host.Completed);
    }

    [Theory]
    [InlineData("lineup checklist")]
    [InlineData("Lineup checklist.")]
    [InlineData("request lineup checklist")]
    public void HeldChecklist_ItsOwnName_ResumesAtTheHeldLine_NoRestart(string heard)
    {
        // 00:53:02Z: "lineup checklist" on the held Lineup checklist started it again from
        // the first line (start and cancelled in the same second).
        HoldLineupAtStrobe();
        using var router = CreateRouter();

        _window.Hear(heard);

        Assert.Equal([(RoutedResponseKind.ResumeNamed, "")], _host.Completed);
        Assert.Empty(_host.Started);
        Assert.Equal(0, _host.Cancelled);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("Strobe on.")]
    public void HeldChecklist_AnAnswerToTheHeldLine_EndsTheHoldAndAnswers(string heard)
    {
        HoldLineupAtStrobe();
        using var router = CreateRouter();

        _window.Hear(heard);

        Assert.Equal([(RoutedResponseKind.HeldAnswer, heard)], _host.Completed);
    }

    [Fact]
    public void HeldChecklist_ALongSentenceWithAnAcceptedWord_DoesNotEndTheHold()
    {
        HoldLineupAtStrobe();
        using var router = CreateRouter();

        _window.Hear("they said the gate is on the left side today");

        Assert.DoesNotContain(_host.Completed, c => c.Kind is RoutedResponseKind.HeldAnswer or RoutedResponseKind.ResumeNamed);
        Assert.Empty(_host.Started);
    }

    [Fact]
    public void HeldChecklist_AnotherChecklistNamed_ReallyReplacesIt()
    {
        HoldLineupAtStrobe();
        using var router = CreateRouter();

        _window.Hear("landing checklist");

        Assert.Equal(["Landing"], _host.Started);
    }

    [Theory]
    [InlineData(FlightPhase.TaxiIn)]
    [InlineData(FlightPhase.LandingRollout)]
    [InlineData(FlightPhase.Shutdown)]
    public void TaxiChecklist_AfterLanding_IsTaxiIn(FlightPhase phase)
    {
        // 03:31:36Z, taxi in at EFHK: "taxi checklist" ran the departure Taxi checklist.
        _definitions = FlightChecklists();
        _phases.SetPhase(phase);
        using var router = CreateRouter();

        _window.Hear("taxi checklist");

        Assert.Equal(["Taxi In"], _host.Started);
    }

    [Fact]
    public void TaxiChecklist_OnTheWayOut_IsTaxi_AndTaxiInIsNeverTaxi()
    {
        _definitions = FlightChecklists();
        _phases.SetPhase(FlightPhase.TaxiOut);
        using var router = CreateRouter();

        _window.Hear("taxi checklist");
        _window.Hear("Taxi in checklist.");

        Assert.Equal(["Taxi", "Taxi In"], _host.Started);
    }

    private void RunTaxiAtFlightControls()
    {
        _definitions = FlightChecklists();
        _host.AwaitingItem = FlightControls;
        _host.ActiveChecklist = "Taxi";
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => text.Contains("check", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("checklist", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunningChecklist_AnotherChecklistNamed_AsksToCancel_YesSwitches()
    {
        // 03:31:47Z: "Taxi in checklist." on the Taxi checklist's "Flight Controls" line was a
        // failed answer (voice.unmatched, not-an-answer).
        RunTaxiAtFlightControls();
        using var router = CreateRouter();

        _window.Hear("Taxi in checklist.");

        Assert.Equal("Cancel Taxi and run Taxi In?", Assert.Single(_arbiter.Requests).Text);
        Assert.Empty(_host.Completed);
        Assert.Empty(_host.Started);
        Assert.Empty(_unmatched.Snapshot().Recent);

        _window.Hear("yes");
        await WaitUntil(() => _host.Started.Count > 0);

        Assert.Equal(["Taxi In"], _host.Started);
        Assert.DoesNotContain(_host.Completed, c => c.Kind == RoutedResponseKind.SayAgain);
    }

    [Fact]
    public async Task RunningChecklist_AnotherChecklistNamed_NoGoesBackToTheLine()
    {
        RunTaxiAtFlightControls();
        using var router = CreateRouter();

        _window.Hear("taxi in checklist");
        _window.Hear("negative");
        await WaitUntil(() => _host.Completed.Count > 0);

        Assert.Contains(_host.Completed, c => c.Kind == RoutedResponseKind.SayAgain);
        Assert.Empty(_host.Started);
    }

    [Theory]
    [InlineData("yes", "yes")]
    [InlineData("negative", "no")]
    public async Task ChecklistSwitchQuestion_IsRecorded_WithItsAnswer(string said, string expected)
    {
        RunTaxiAtFlightControls();
        _routerEvents = SpeechTestSupport.TempEventLog();
        using var router = CreateRouter();

        _window.Hear("Taxi in checklist.");
        _window.Hear(said);
        await WaitUntil(() => _host.Started.Count > 0 || _host.Completed.Count > 0);

        var events = await RouterEvents();
        var asked = Assert.Single(events, e => e.GetProperty("type").GetString() == "checklist.switch-asked").GetProperty("payload");
        Assert.Equal("Taxi", asked.GetProperty("from").GetString());
        Assert.Equal("Taxi In", asked.GetProperty("to").GetString());
        Assert.Equal("Taxi in checklist.", asked.GetProperty("heard").GetString());
        var answered = Assert.Single(events, e => e.GetProperty("type").GetString() == "checklist.switch-answered").GetProperty("payload");
        Assert.Equal("Taxi", answered.GetProperty("from").GetString());
        Assert.Equal("Taxi In", answered.GetProperty("to").GetString());
        Assert.Equal(expected, answered.GetProperty("answer").GetString());
    }

    [Fact]
    public void RunningChecklist_ItsOwnName_IsNotAQuestion()
    {
        RunTaxiAtFlightControls();
        using var router = CreateRouter();

        _window.Hear("taxi checklist");

        Assert.DoesNotContain(_arbiter.Requests, r => r.Text.StartsWith("Cancel ", StringComparison.Ordinal));
        Assert.Empty(_host.Started);
    }

    private sealed class ScriptedAdvisories(bool answerable, string? pending = "icingConditions")
        : ProsimCompanion.Speech.Monitoring.IFlowAdvisoryDecline
    {
        public List<string> Asked { get; } = [];

        public string? PendingAdvisory => pending;

        public bool TryAcknowledge(string heard)
        {
            Asked.Add(heard);
            return answerable;
        }
    }

    [Theory]
    [InlineData("No anti-ice.")]
    [InlineData("Negative.")]
    [InlineData("not required")]
    [InlineData("Disregard.")]
    [InlineData("Copied.")]
    [InlineData("noted")]
    public void DeclineAfterAnAdvisory_IsItsAnswer_NoRejectNoRepeatPlease(string heard)
    {
        // 03:24:00Z: "No anti-ice." nine seconds after the icing advisory → voice.intent
        // outcome none, reject, "Repeat please.".
        var advisories = new ScriptedAdvisories(answerable: true);
        _advisories = advisories;
        _intent = new FakeIntentResolver();
        using var router = CreateRouter();

        _window.Hear(heard);

        Assert.Equal([heard], advisories.Asked);
        Assert.Empty(_arbiter.Requests);
        Assert.Empty(_host.Completed);
        Assert.Empty(_intent.Asked);
        Assert.Empty(_unmatched.Snapshot().Recent);
    }

    [Fact]
    public void Decline_WithNoAdvisoryToAnswer_GoesTheOrdinaryWay()
    {
        var advisories = new ScriptedAdvisories(answerable: false);
        _advisories = advisories;
        using var router = CreateRouter();

        _window.Hear("No anti-ice.");

        Assert.Equal(["No anti-ice."], advisories.Asked);
        Assert.NotEmpty(_arbiter.Requests); // today's did-not-catch line
    }

    [Fact]
    public void Decline_WhileAChecklistLineWaits_IsNotOfferedToTheAdvisories()
    {
        var advisories = new ScriptedAdvisories(answerable: true);
        _advisories = advisories;
        _host.AwaitingItem = Item("negative");
        _host.ResponsePending = true;
        _host.IsIdle = false;
        _host.Accepts = text => text.Contains("negative", StringComparison.OrdinalIgnoreCase);
        using var router = CreateRouter();

        _window.Hear("negative");

        Assert.Empty(advisories.Asked);
        Assert.Equal([(RoutedResponseKind.Phrase, "negative")], _host.Completed);
    }

    // Found in review, 2026-12-11: "Negative, gear down" within 20 s of an advisory got
    // "Copied." and did not run.
    [Theory]
    [InlineData("Negative, gear down.")]
    [InlineData("No, go around.")]
    [InlineData("Negative, flaps three.")]
    [InlineData("No landing lights off.")]
    public void RefusalWithACommandAfterIt_IsNotADecline_AndGoesTheOrdinaryWay(string heard)
    {
        var advisories = new ScriptedAdvisories(answerable: true);
        _advisories = advisories;
        using var router = CreateRouter();

        _window.Hear(heard);

        Assert.Empty(advisories.Asked);
        Assert.NotEmpty(_arbiter.Requests); // routed: here nothing owns the words, so the did-not-catch line
    }

    [Fact]
    public void RefusalWithAnotherAdvisorysSubject_IsNotADecline()
    {
        var advisories = new ScriptedAdvisories(answerable: true, pending: "landingLightsOn");
        _advisories = advisories;
        using var router = CreateRouter();

        _window.Hear("No anti-ice.");

        Assert.Empty(advisories.Asked);
    }

    [Fact]
    public void RefusalWhoseRestIsAnExactCommand_IsNotADecline()
    {
        // "lights" is the landing-lights advisory's subject AND, here, a phrase a feature owns.
        var advisories = new ScriptedAdvisories(answerable: true, pending: "landingLightsOn");
        _advisories = advisories;
        var feature = new ScriptedFeature("lights");
        using var router = CreateRouter(feature);

        _window.Hear("No lights.");

        Assert.Empty(advisories.Asked);
    }

    [Fact]
    public void Decline_WithNoAdvisoryInTheWindow_IsNotOffered()
    {
        var advisories = new ScriptedAdvisories(answerable: true, pending: null);
        _advisories = advisories;
        using var router = CreateRouter();

        _window.Hear("Negative.");

        Assert.Empty(advisories.Asked);
    }

    [Fact]
    public void WordsThatAreNotADecline_AreNotOfferedToTheAdvisories()
    {
        var advisories = new ScriptedAdvisories(answerable: true);
        _advisories = advisories;
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(feature);

        _window.Hear("request refueling");

        Assert.Empty(advisories.Asked);
        Assert.Equal(["request refueling"], feature.Handled);
    }

    // ---- 2026-12-14 (rc.19, W11): "Not yet." 02:09:33Z -> "Repeat please"; "Seat belts on."
    // 02:11:23Z -> "Say again?" ----

    private sealed class Seatbelts(bool takes) : ProsimCompanion.Speech.Cabin.ISeatbeltAnswer
    {
        public List<string> Asked { get; } = [];

        public bool TryTake(string heard)
        {
            Asked.Add(heard);
            return takes;
        }
    }

    [Theory]
    [InlineData("Not yet.")]
    [InlineData("Negative, not yet.")]
    [InlineData("Seat belts on.")]
    [InlineData("Seat belt signs on.")]
    public void SeatbeltWords_AreHandedToTheSeatbeltAnswer_AndGetNoRepeatPlease(string heard)
    {
        var seatbelts = new Seatbelts(takes: true);
        _seatbelts = seatbelts;
        using var router = CreateRouter();

        _window.Hear(heard);

        Assert.Equal([heard], seatbelts.Asked);
        Assert.Empty(_arbiter.Requests); // no "Repeat please" / "Say again?"
    }

    [Fact]
    public void SeatbeltWords_NotTaken_GoTheOrdinaryWay()
    {
        // "Not yet" with no advice to answer: the service says no, the router goes on.
        var seatbelts = new Seatbelts(takes: false);
        _seatbelts = seatbelts;
        using var router = CreateRouter();

        _window.Hear("Not yet.");

        Assert.Single(seatbelts.Asked);
        Assert.NotEmpty(_arbiter.Requests); // the usual "did not catch that"
    }

    [Theory]
    [InlineData("request refueling")]
    [InlineData("Not yet, request refueling.")]
    [InlineData("Seat belts on, request refueling.")]
    public void ACommand_IsNeverOfferedToTheSeatbeltAnswer(string heard)
    {
        var seatbelts = new Seatbelts(takes: true);
        _seatbelts = seatbelts;
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(feature);

        _window.Hear(heard);

        Assert.Empty(seatbelts.Asked);
    }

    [Fact]
    public void ACommand_StillRoutes_WithTheSeatbeltAnswerPresent()
    {
        var seatbelts = new Seatbelts(takes: true);
        _seatbelts = seatbelts;
        var feature = new ScriptedFeature("request refueling");
        using var router = CreateRouter(feature);

        _window.Hear("request refueling");

        Assert.Equal(["request refueling"], feature.Handled);
        Assert.Empty(seatbelts.Asked);
    }

    [Fact]
    public void SeatbeltWords_ThatAreAPhraseAFeatureOwns_GoToTheFeature()
    {
        var seatbelts = new Seatbelts(takes: true);
        _seatbelts = seatbelts;
        var feature = new ScriptedFeature("seat belts on");
        using var router = CreateRouter(feature);

        _window.Hear("Seat belts on.");

        Assert.Empty(seatbelts.Asked);
        Assert.Equal(["seat belts on"], feature.Handled);
    }

    // ---- LGTS-EFHK 2026-12-12 on rc.16: 01:55:02Z "Arrival." (voice.intent timeout) and
    // 01:55:03Z "On time, smooth ahead." -> "Repeat please." / "Didn't catch that.", 45 s
    // after the purser's reply window closed ----

    private sealed class LateCabin(params string[] takes) : ProsimCompanion.Speech.Cabin.ICabinLateAnswer
    {
        public List<string> Asked { get; } = [];

        public bool TryTakeLateAnswer(string heard)
        {
            Asked.Add(heard);
            return takes.Contains(heard);
        }
    }

    [Fact]
    public void ALateCabinAnswer_IsHandedToTheCabin_AndGetsNoRepeatPlease()
    {
        _window.FreeFormCapable = true;
        var cabin = new LateCabin("Arrival.", "On time, smooth ahead.");
        _cabinLate = cabin;
        var questions = new ScriptedQuestions();
        _phases.SetPhase(FlightPhase.Cruise);
        using var router = CreateRouter(questions, new ScriptedFeature("gear up"));

        _window.Hear("Arrival.");
        _window.Hear("On time, smooth ahead.");

        Assert.Equal(["Arrival.", "On time, smooth ahead."], cabin.Asked);
        Assert.Empty(_arbiter.Requests);
        Assert.Empty(questions.Asked);
        Assert.Empty(_unmatched.Snapshot().Recent);
    }

    [Fact]
    public void WhatTheCabinDoesNotTake_IsRoutedAsBefore()
    {
        var cabin = new LateCabin();   // takes nothing: the option is off or the window is over
        _cabinLate = cabin;
        var feature = new ScriptedFeature("gear up");
        _phases.SetPhase(FlightPhase.Cruise);
        using var router = CreateRouter(feature);

        _window.Hear("On time, smooth ahead.");

        Assert.Equal(["On time, smooth ahead."], cabin.Asked);
        Assert.Contains(_arbiter.Requests, r => r.Text == "Didn't catch that.");
    }

    [Fact]
    public void ACommand_IsNeverOfferedToTheCabin()
    {
        var cabin = new LateCabin("gear up");
        _cabinLate = cabin;
        var feature = new ScriptedFeature("gear up");
        _phases.SetPhase(FlightPhase.Cruise);
        using var router = CreateRouter(feature);

        _window.Hear("gear up");

        Assert.Empty(cabin.Asked);
        Assert.Equal(["gear up"], feature.Handled);
    }
}
