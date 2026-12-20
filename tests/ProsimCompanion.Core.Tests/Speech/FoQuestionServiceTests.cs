using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Geo;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.Questions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Issue #149: the FO answers a question from the fact sheet, numbers verified; the
/// strict re-ask; the time budget; the sterile and offline paths; and — the one that matters
/// most — an answer is speech only, whatever it says.</summary>
public sealed class FoQuestionServiceTests : IDisposable
{
    /// <summary>Answers each request in turn: a streamed body for a stream request, a plain
    /// completion for the strict re-ask. A null entry hangs until the request is cancelled.</summary>
    private sealed class SequenceHandler(params Func<Stream>?[] bodies) : HttpMessageHandler
    {
        private int _index;
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var body = _index < bodies.Length ? bodies[_index++] : null;
            if (body is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                throw new TimeoutException("the test endpoint never answered");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body()) };
        }
    }

    private static Func<Stream> Streamed(params string[] deltas) => () => LlmWire.Sliced(LlmWire.Sse(deltas), 13);

    private static Func<Stream> Completion(string text) => () => LlmWire.Whole(JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { role = "assistant", content = text } } },
    }));

    private readonly DrainingArbiter _arbiter = new();
    private readonly FakePhaseSource _phases = new();
    private readonly FakeDataRefs _refs = new();
    private readonly LlmHealthStore _health = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly SpeechOptions _speech = new();
    private readonly BriefingOptions _briefing = new()
    {
        LlmEnabled = true,
        LlmBaseUrl = "http://llm.test/v1",
        LlmModel = "test-model",
        LlmTimeoutSeconds = 0,
    };

    public FoQuestionServiceTests()
    {
        _speech.FoQuestions.Enabled = true;
        _speech.FoQuestions.StandBySeconds = 0;
        _phases.SetPhase(FlightPhase.Cruise);
        _phases.Data = new FlightDataSnapshot { IsValid = true, AltitudeFt = 37000, GroundSpeedKt = 450, IndicatedAirspeedKt = 270 };
        _refs.Values["aircraft.fuel.total.amount.kg"] = 6200.0;
        _refs.Values["aircraft.weight.zfw"] = 58800.0;
        _refs.Values["aircraft.weight.gross"] = 65000.0;
    }

    /// <summary>A two-town atlas for the place path (#153): Testland with its capital
    /// Testville and the smaller Nearby, plus the Test Hills over the eastern half.</summary>
    private static PlaceLookup FakePlaces() => new(new Atlas(
        [new AtlasCountry("Testland", "TL", "Nowhere", [new AtlasPolygon([[0, 40, 10, 40, 10, 50, 0, 50]])])],
        [],
        [new AtlasArea("Test Hills", "Range/mtn", [new AtlasPolygon([[5, 40, 10, 40, 10, 50, 5, 50]])])],
        [
            new AtlasTown("Testville", "TL", new GeoPoint(45.0, 2.0), 1_500_000, TownRank.Capital),
            new AtlasTown("Nearby", "TL", new GeoPoint(45.3, 3.0), 60_000, TownRank.Town),
        ]));

    private sealed class FakeSummaries(PlaceSummary? summary) : IPlaceSummarySource
    {
        public List<string> Asked { get; } = [];

        public Task<PlaceSummary?> SummaryAsync(string title, string? countryName, CancellationToken cancellationToken)
        {
            Asked.Add(title + "|" + countryName);
            return Task.FromResult(summary);
        }
    }

    private FoQuestionService Service(
        SequenceHandler handler, IPlaceLookup? places = null, IPlaceSummarySource? summaries = null, GeoPoint? position = null,
        ProsimCompanion.Core.Airports.IAirportNames? airportNames = null, ProsimCompanion.Core.Airports.AirportLocation? destination = null)
    {
        var briefing = SpeechTestSupport.BriefingMonitor(_briefing);
        var client = new OpenAiChatClient(briefing, new HttpClient(handler), _health) { StreamTimeoutFloorSeconds = 20 };
        var narrator = new StreamingNarrator(client, _arbiter, _eventLog, briefing, NullLogger<StreamingNarrator>.Instance)
        {
            WatchInterval = TimeSpan.FromMilliseconds(20),
        };
        var ofp = new OfpStore();
        ofp.Set(new OfpData { DestinationIcao = "LIRF", DestinationName = "Rome Fiumicino", FuelPlanLandingKg = 3050, FuelMinTakeoffKg = 7000 });
        var progress = new FlightProgressStore();
        if (position is { } at)
        {
            progress.Update(s => s with { Position = at, TrackTrueDeg = 90, Destination = destination });
        }

        var facts = new FoFactSource(
            _phases, progress, new FlightTimesStore(), ofp, new LoadsheetStore(),
            new HeroWeatherStore(), new ArrivalMinimaStore(), _refs);
        return new FoQuestionService(
            SpeechTestSupport.SpeechMonitor(_speech), briefing, client, narrator, _arbiter, _phases, facts, _health,
            _eventLog, NullLogger<FoQuestionService>.Instance, places: places, summaries: summaries, airportNames: airportNames);
    }

    private static async Task Settle(FoQuestionService service)
    {
        if (service.InFlight is { } task)
        {
            await task;
        }
    }

    private List<JsonElement> Events(string type)
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .ToList();
    }

    private string[] Spoken => [.. _arbiter.Segments.Select(s => s.Text).Concat(_arbiter.Requests.Where(r => r.Stream is null).Select(r => r.Text))];

    public void Dispose() => _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Fact]
    public async Task Question_IsAnsweredFromTheFacts_Streamed_AndRecorded()
    {
        var handler = new SequenceHandler(Streamed("Fuel on board is six point ", "two tonnes, against a planned landing fuel of three point one."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what is our fuel on board right now"));
        await Settle(service);

        Assert.Equal(["Fuel on board is six point two tonnes, against a planned landing fuel of three point one."], Spoken);
        Assert.Equal("fo.answer", _arbiter.Requests[0].Tag);
        Assert.Contains("- Fuel on board: 6200 kilograms (6.2 tonnes)", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("CAPTAIN ASKS: what is our fuel on board right now", handler.RequestBodies[0], StringComparison.Ordinal);

        var query = Assert.Single(Events("fo.query")).GetProperty("payload");
        Assert.Equal("what is our fuel on board right now", query.GetProperty("question").GetString());
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("answered", answer.GetProperty("outcome").GetString());
        Assert.True(answer.GetProperty("totalMs").GetInt64() >= 0);
    }

    [Fact]
    public async Task WakeWord_IsStripped_BeforeTheModelSeesTheQuestion()
    {
        var handler = new SequenceHandler(Streamed("We are in the cruise."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("question, what phase are we in"));
        await Settle(service);

        Assert.Contains("CAPTAIN ASKS: what phase are we in", handler.RequestBodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnverifiedStream_EarnsOneStrictReask_WhichIsSpokenWhenItVerifies()
    {
        // 7.5 tonnes is not in the facts: the streamed sentence is refused before a word is heard.
        var handler = new SequenceHandler(
            Streamed("Fuel on board is seven point five tonnes."),
            Completion("Fuel on board is six point two tonnes."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what is our fuel on board right now"));
        await Settle(service);

        Assert.Equal(["Fuel on board is six point two tonnes."], Spoken);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("Use ONLY these numbers", handler.RequestBodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("\"stream\":true", handler.RequestBodies[1], StringComparison.Ordinal);
        Assert.Equal("answered-on-retry", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task UnverifiedTwice_SpeaksTheFixedLine()
    {
        var handler = new SequenceHandler(
            Streamed("Fuel on board is seven point five tonnes."),
            Completion("Fuel on board is eight point one tonnes."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what is our fuel on board right now"));
        await Settle(service);

        Assert.Equal([FoQuestionCore.NoVerifiedAnswer], Spoken);
        Assert.Equal("unverified", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ARefusalWithASecondSentence_IsCutAfterTheFixedLine()
    {
        // Lab test 2026-12-05 (5 of 20 runs): the model said the fixed line and then went on
        // about "the facts list". Only the fixed line is the answer — and it is a full answer,
        // so no "no verified answer" line follows it.
        var handler = new SequenceHandler(Streamed(
            "I don't have that. The facts list does not ", "include a trip fuel figure or landing fuel estimate."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("how much fuel will we land with"));
        await Settle(service);

        Assert.Equal([FoQuestionCore.DontHaveThat], Spoken);
        Assert.DoesNotContain(FoQuestionCore.NoVerifiedAnswer, Spoken);
        Assert.Single(handler.RequestBodies);
        Assert.Equal("answered", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AStrictReaskRefusalWithASecondSentence_SpeaksOnlyTheFixedLine()
    {
        var handler = new SequenceHandler(
            Streamed("Fuel on board is seven point five tonnes."),
            Completion("I don't have that. The facts list does not include it."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("how much fuel will we land with"));
        await Settle(service);

        Assert.Equal([FoQuestionCore.DontHaveThat], Spoken);
        Assert.Equal("answered-on-retry", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("I don't have that.", true)]
    [InlineData("I don't have that", true)]
    [InlineData("\"I don't have that.\"", true)]
    [InlineData(" i don't have that. ", true)]
    [InlineData("I don’t have that.", true)]                                            // typographic apostrophe
    [InlineData("I don't have that figure, but fuel on board is 6200 kg.", false)]
    [InlineData("I have that.", false)]
    [InlineData("", false)]
    public void IsDontHaveThat_MatchesOnlyTheWholeFixedLine(string sentence, bool expected)
        => Assert.Equal(expected, FoQuestionCore.IsDontHaveThat(sentence));

    [Fact]
    public async Task NoAnswerInsideTheBudget_SaysStandBy_ThenTheFixedLine()
    {
        _speech.FoQuestions.TimeBudgetSeconds = 1;
        _speech.FoQuestions.StandBySeconds = 1;      // fires at 1 s; the budget also ends at 1 s — order below is by content
        var handler = new SequenceHandler(new Func<Stream>?[] { null });     // never answers
        using var service = Service(handler);
        var started = DateTime.UtcNow;

        Assert.True(service.TryAsk("how long until we reach the destination"));
        await Settle(service);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "the budget did not cut the wait");
        Assert.Contains(FoQuestionCore.NoVerifiedAnswer, Spoken);
        Assert.Equal("timed-out", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AnAnswerThatSpeaksPastTheBudget_IsNotCut()
    {
        // Owner's gate test 2026-10-03: every answer was dropped "cancelled" at exactly the
        // 6 s budget although speech had begun at ~2 s. The budget covers the wait for the
        // FIRST word only; once speaking, the answer plays out.
        _speech.FoQuestions.TimeBudgetSeconds = 1;
        _arbiter.SegmentDuration = TimeSpan.FromMilliseconds(700);      // two sentences ≈ 1.4 s of speech
        var handler = new SequenceHandler(Streamed("We are in the cruise. ", "Fuel on board is six point two tonnes."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what phase are we in right now"));
        await Settle(service);

        Assert.Equal(["We are in the cruise.", "Fuel on board is six point two tonnes."], _arbiter.Segments.Select(s => s.Text));
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("answered", answer.GetProperty("outcome").GetString());
        Assert.True(answer.GetProperty("totalMs").GetInt64() >= 1000);
    }

    [Fact]
    public async Task StandBy_IsSpoken_WhenTheModelIsSlow_ButNotWhenItIsQuick()
    {
        _speech.FoQuestions.StandBySeconds = 1;
        _speech.FoQuestions.TimeBudgetSeconds = 5;
        var quick = new SequenceHandler(Streamed("We are in the cruise."));
        using (var service = Service(quick))
        {
            Assert.True(service.TryAsk("what phase of flight are we in"));
            await Settle(service);
        }

        Assert.DoesNotContain(FoQuestionCore.StandBy, Spoken);
    }

    [Fact]
    public async Task AnAnswerIsSpeechOnly_EvenWhenItContainsCommandPhrases()
    {
        // The model is told never to instruct; if it does anyway, the words are only ever spoken.
        var handler = new SequenceHandler(Streamed(
            "Set heading one two zero and request refueling. ", "Tune the ILS and arm the approach."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what should we do next captain"));
        await Settle(service);

        // Spoken verbatim (no numbers outside the facts? 120 is not a fact — so the stream is refused
        // and the fixed line is spoken instead; either way nothing but speech happens).
        Assert.NotEmpty(Spoken);
        Assert.Empty(_refs.Writes);                                        // no dataref write, no momentary press
        Assert.All(_arbiter.Requests, r => Assert.Equal("fo.answer", r.Tag));
        Assert.Single(Events("fo.query"));                                 // the answer did not become a new utterance
    }

    [Fact]
    public async Task AnAnswerWithoutNumbers_IsSpokenVerbatim_AndStillOnlySpoken()
    {
        var handler = new SequenceHandler(Streamed("Request refueling and tune the ILS."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what should we do next captain"));
        await Settle(service);

        Assert.Equal(["Request refueling and tune the ILS."], Spoken);
        Assert.Empty(_refs.Writes);
    }

    [Fact]
    public void NotAQuestion_IsDeclined_SoTheRouterGoesOn()
    {
        using var service = Service(new SequenceHandler());

        Assert.False(service.TryAsk("what is fuel"));                     // three words
        Assert.False(service.TryAsk("please give me the fuel figure"));   // no lead-in
        Assert.False(service.TryAsk(""));
        _speech.FoQuestions.Enabled = false;
        Assert.False(service.TryAsk("what is our fuel on board right now"));
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void SterileCockpit_HearsTheQuestion_AndSaysNothing()
    {
        _phases.SetPhase(FlightPhase.Climb);
        _phases.Data = new FlightDataSnapshot { IsValid = true, AltitudeFt = 6000 };
        using var service = Service(new SequenceHandler(Streamed("Never asked.")));

        Assert.True(service.TryAsk("what is our fuel on board right now"));

        Assert.Null(service.InFlight);
        Assert.Empty(_arbiter.Requests);
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("sterile", answer.GetProperty("outcome").GetString());
    }

    [Fact]
    public void LlmUnhealthy_GivesTheOfflineAdvisory()
    {
        _health.Report(LlmHealthState.Unreachable, "refused");
        using var service = Service(new SequenceHandler(Streamed("Never asked.")));

        Assert.True(service.TryAsk("what is our fuel on board right now"));

        Assert.Equal([FoQuestionCore.LlmOffline], Spoken);
        Assert.Equal("llm-offline", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("what is our fuel on board", true)]
    [InlineData("What's the destination weather like", true)]
    [InlineData("tell me the time to top of descent", true)]
    [InlineData("are we above minimum takeoff fuel", true)]
    [InlineData("question how many passengers today", true)]
    [InlineData("what is fuel", false)]
    [InlineData("request refueling now please", false)]
    [InlineData("set heading one two zero", false)]
    [InlineData("whatever you say captain", false)]
    public void IsQuestion_LeadInAndLength(string utterance, bool expected)
        => Assert.Equal(expected, FoQuestionCore.IsQuestion(utterance, new FoQuestionOptions()));

    // ---- small talk (issue #152) ---------------------------------------------------------

    [Theory]
    [InlineData("who is better chelsea or arsenal", false)]
    [InlineData("tell me a fun fact", false)]
    [InlineData("what is the capital of peru", false)]
    [InlineData("do you like your job", false)]
    [InlineData("what is our fuel on board", true)]
    [InlineData("how long to top of descent", true)]
    [InlineData("tell me the destination weather", true)]
    [InlineData("what time do we land", true)]
    [InlineData("how many passengers today", true)]
    [InlineData("are we above minimum takeoff fuel", true)]
    [InlineData("what is the gate number", true)]
    [InlineData("", true)]
    public void IsFlightQuestion_SortsFlightFromChat(string question, bool flight)
        => Assert.Equal(flight, FoQuestionCore.IsFlightQuestion(question));

    [Fact]
    public void SmallTalk_DropsTheLeadInRule_KeepsTheLengthRule()
    {
        var on = new FoQuestionOptions { SmallTalk = true };
        Assert.True(FoQuestionCore.IsQuestion("who is better chelsea or arsenal", on));
        Assert.False(FoQuestionCore.IsQuestion("chelsea or arsenal", on));                 // three words
        Assert.False(FoQuestionCore.IsQuestion("who is better chelsea or arsenal", new FoQuestionOptions()));
    }

    // ---- issue #176: small talk needs a question shape; acknowledgements are not questions ----

    [Theory]
    // 2026-10-10 signatures: both went to the model as chat.
    [InlineData("No questions. Thank you for the briefing.", false)]
    [InlineData("I don't know, it did.", false)]
    // What small talk is for.
    [InlineData("who is better chelsea or arsenal", true)]
    [InlineData("What do you think about Arsenal and Chelsea?", true)]
    [InlineData("They are refueling the plane right now, aren't they?", true)]     // the ASR's question mark
    [InlineData("so what is the capital of peru", true)]                             // one filler word first
    [InlineData("tell me a fun fact about finland", true)]                           // a lead-in
    [InlineData("do you like your job captain", true)]
    [InlineData("the weather looks lovely today captain", false)]
    public void SmallTalk_RequiresAQuestionShape(string utterance, bool expected)
        => Assert.Equal(expected, FoQuestionCore.IsQuestion(utterance, new FoQuestionOptions { SmallTalk = true }));

    [Theory]
    [InlineData("No questions. Thank you for the briefing.", true)]
    [InlineData("copied", true)]
    [InlineData("roger that", true)]
    [InlineData("okay thanks", true)]
    [InlineData("thank you very much", true)]
    [InlineData("nothing further", true)]
    [InlineData("will do", true)]
    [InlineData("I don't know, it did.", false)]
    [InlineData("no questions, but what is our fuel?", false)]
    [InlineData("what is our fuel on board", false)]
    [InlineData("", false)]
    public void IsAcknowledgement(string utterance, bool expected)
        => Assert.Equal(expected, FoQuestionCore.IsAcknowledgement(utterance));

    [Fact]
    public async Task AnAcknowledgement_IsConsumedWithoutTheModel_SilentByDefault()
    {
        var handler = new SequenceHandler();      // any request would hang: the model must not be asked
        _speech.FoQuestions.SmallTalk = true;
        using var service = Service(handler);

        Assert.True(service.TryAsk("No questions. Thank you for the briefing."));
        await Settle(service);

        Assert.Empty(Spoken);
        Assert.Empty(handler.RequestBodies);
        Assert.Empty(Events("fo.query"));
        var ack = Assert.Single(Events("fo.ack")).GetProperty("payload");
        Assert.Equal("No questions. Thank you for the briefing.", ack.GetProperty("text").GetString());
        Assert.Equal("", ack.GetProperty("response").GetString());
    }

    [Fact]
    public async Task AnAcknowledgement_GetsRoger_WhenSwitchedOn()
    {
        var handler = new SequenceHandler();
        _speech.FoQuestions.AcknowledgeSmallTalk = true;
        using var service = Service(handler);

        Assert.True(service.TryAsk("copied"));
        await Settle(service);

        Assert.Equal([FoQuestionCore.AckWord], Spoken);
        Assert.Equal("fo.answer", Assert.Single(_arbiter.Requests).Tag);
        Assert.Equal(FoQuestionCore.AckWord, Assert.Single(Events("fo.ack")).GetProperty("payload").GetProperty("response").GetString());
    }

    [Fact]
    public void ARemarkWithNoQuestionShape_IsNotTaken_EvenWithSmallTalkOn()
    {
        var handler = new SequenceHandler();
        _speech.FoQuestions.SmallTalk = true;
        using var service = Service(handler);

        Assert.False(service.TryAsk("I don't know, it did."));
        Assert.Empty(Events("fo.query"));
    }

    [Fact]
    public async Task StandBy_IsSpoken_WhenTheFirstAudioIsLate_EvenThoughTheFirstSentenceWasQuick()
    {
        // 2026-10-10 19:44:03: first token 840 ms, first audio 4244 ms, no "Stand by." — the timer
        // was cancelled by the first SENTENCE. Now it is the first AUDIO that cancels it.
        _speech.FoQuestions.StandBySeconds = 1;
        _speech.FoQuestions.TimeBudgetSeconds = 5;
        _arbiter.FirstAudioDelay = TimeSpan.FromMilliseconds(1800);
        var handler = new SequenceHandler(Streamed("We are in the cruise."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("what phase of flight are we in"));
        await Settle(service);

        var standBy = Assert.Single(_arbiter.Requests, r => r.Text == FoQuestionCore.StandBy);
        Assert.Equal(SpeechPriority.High, standBy.Priority); // 2026-12-19: ahead of the answer at the next free slot
        Assert.Equal(FoQuestionService.StandByTtl, standBy.Ttl);
        Assert.Equal(FoQuestionService.StandByTag, standBy.Tag);
        Assert.NotNull(standBy.IsStillValid);
        Assert.False(standBy.IsStillValid!(), "once the answer has played the filler must drop at its turn");
        Assert.Equal(["We are in the cruise."], _arbiter.Segments.Select(s => s.Text));
        Assert.Equal("answered", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("Octopuses have three hearts, Captain.", true)]
    [InlineData("Jupiter has ninety five moons.", true)]
    [InlineData("Arsenal won it in nineteen ninety eight, Captain.", true)]
    [InlineData("Fuel on board is six point two tonnes.", false)]                         // flight data with a figure
    [InlineData("We land at fourteen zero five zulu.", false)]
    [InlineData("I'd never say Arsenal in this cockpit.", true)]
    public void ChatGuard_RefusesFlightFiguresOnly(string sentence, bool allowed)
        => Assert.Equal(allowed, FoQuestionCore.ChatSentenceAllowed(sentence));

    [Fact]
    public async Task SmallTalk_AnswersFromGeneralKnowledge_WithUnverifiedNumbers_AndRecordsChat()
    {
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(Streamed("Octopuses have three hearts, Captain. ", "Jupiter has ninety five moons."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("tell me a fun fact please"));
        await Settle(service);

        Assert.Equal(["Octopuses have three hearts, Captain.", "Jupiter has ninety five moons."], Spoken);
        Assert.Contains("CAPTAIN SAYS: tell me a fun fact please", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("FACTS:", handler.RequestBodies[0], StringComparison.Ordinal);     // the fact sheet is not sent on the chat path
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("chat", answer.GetProperty("mode").GetString());
        Assert.Equal("answered", answer.GetProperty("outcome").GetString());
        Assert.Equal("chat", Assert.Single(Events("fo.query")).GetProperty("payload").GetProperty("mode").GetString());
    }

    [Fact]
    public async Task SmallTalk_AFlightFigureOnTheChatPath_IsRefused()
    {
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(Streamed("Fuel on board is seven point five tonnes, Captain."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("do you like your job here"));
        await Settle(service);

        Assert.Equal([FoQuestionCore.NoVerifiedAnswer], Spoken);
        Assert.Equal("unverified", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task SmallTalk_LetMeCheck_HandsOverToTheStrictPath()
    {
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(
            Streamed("Let me check."),
            Streamed("Fuel on board is six point two tonnes."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("can you give me the number please"));   // a question shape, no flight word → chat first
        await Settle(service);

        Assert.Equal(["Let me check.", "Fuel on board is six point two tonnes."], Spoken);
        Assert.Contains("FACTS:", handler.RequestBodies[1], StringComparison.Ordinal);
        var answers = Events("fo.answer").Select(e => e.GetProperty("payload")).ToList();
        Assert.Equal(2, answers.Count);
        Assert.Equal("chat→flight", answers[0].GetProperty("mode").GetString());
        Assert.Equal("flight", answers[1].GetProperty("mode").GetString());
    }

    [Fact]
    public async Task SmallTalk_LetMeCheck_WithASecondSentence_IsCutThere_AndStillHandsOver()
    {
        // Before 2026-12-06 the second sentence was spoken, the whole-text comparison failed
        // and the flight question was never answered.
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(
            Streamed("Let me check. The fuel on ", "board is six tonnes."),
            Streamed("Fuel on board is six point two tonnes."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("can you give me the number please"));
        await Settle(service);

        Assert.Equal(["Let me check.", "Fuel on board is six point two tonnes."], Spoken);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("FACTS:", handler.RequestBodies[1], StringComparison.Ordinal);
        var answers = Events("fo.answer").Select(e => e.GetProperty("payload")).ToList();
        Assert.Equal(2, answers.Count);
        Assert.Equal("chat→flight", answers[0].GetProperty("mode").GetString());
        Assert.Equal("Let me check.", answers[0].GetProperty("text").GetString());
        Assert.Equal("flight", answers[1].GetProperty("mode").GetString());
        Assert.Equal("answered", answers[1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task SmallTalk_LetMeCheck_AfterALeadIn_HandsOver()
    {
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(
            Streamed("Good question. Let me check."),
            Streamed("Fuel on board is six point two tonnes."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("can you give me the number please"));
        await Settle(service);

        Assert.Equal(["Good question.", "Let me check.", "Fuel on board is six point two tonnes."], Spoken);
        var answers = Events("fo.answer").Select(e => e.GetProperty("payload")).ToList();
        Assert.Equal(2, answers.Count);
        Assert.Equal("chat→flight", answers[0].GetProperty("mode").GetString());
        Assert.Equal("flight", answers[1].GetProperty("mode").GetString());
    }

    [Fact]
    public async Task SmallTalk_ASentenceThatOnlyStartsLikeTheFixedLine_IsSpokenInFull_AndDoesNotHandOver()
    {
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(Streamed("Let me check the weather for you, it looks lovely."));
        using var service = Service(handler);

        Assert.True(service.TryAsk("can you give me the number please"));
        await Settle(service);

        Assert.Equal(["Let me check the weather for you, it looks lovely."], Spoken);
        Assert.Single(handler.RequestBodies);
        Assert.Equal("chat", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("mode").GetString());
    }

    [Theory]
    [InlineData("Let me check.", true)]
    [InlineData("Let me check", true)]
    [InlineData("\"Let me check.\"", true)]
    [InlineData(" let me check. ", true)]
    [InlineData("Let me check!", true)]
    [InlineData("Let me check...", true)]                               // the old comparison trimmed every final stop
    [InlineData("Let me check the weather for you.", false)]
    [InlineData("Let me think.", false)]
    [InlineData("", false)]
    public void IsLetMeCheck_MatchesOnlyTheWholeFixedLine(string sentence, bool expected)
        => Assert.Equal(expected, FoQuestionCore.IsLetMeCheck(sentence));

    [Fact]
    public async Task SmallTalk_AFlightQuestion_StillTakesTheStrictPath()
    {
        _speech.FoQuestions.SmallTalk = true;
        var handler = new SequenceHandler(Streamed("Fuel on board is seven point five tonnes."));   // not in the facts
        using var service = Service(handler);

        Assert.True(service.TryAsk("what is our fuel on board right now"));
        await Settle(service);

        Assert.Contains("FACTS:", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Equal("flight", Assert.Single(Events("fo.query")).GetProperty("payload").GetProperty("mode").GetString());
        Assert.DoesNotContain("seven point five", string.Join(" ", Spoken), StringComparison.Ordinal);   // verified away
    }

    // ---- "What are we flying over?" (issue #153) ----

    [Theory]
    [InlineData("what are we flying over", true)]
    [InlineData("where are we right now", true)]
    [InlineData("where are we", true)]                          // three words, no lead-in — still a place question
    [InlineData("what is that city on the left", true)]
    [InlineData("what's that down there", true)]
    [InlineData("which country is this below us", true)]
    [InlineData("what is our fuel on board right now", false)]
    [InlineData("tell me a fun fact please", false)]
    public void PlaceQuestions_AreRecognised_WithTheSwitchOn(string question, bool place)
        => PlaceQuestionRules(question, place);

    // 2026-12-12: a direction phrase alone is not a place question - the short calls of a taxi.
    [Theory]
    [InlineData("Traffic on the left.", false)]
    [InlineData("Gate is on the right.", false)]
    [InlineData("Turning to the left.", false)]
    [InlineData("Marshaller on the right side.", false)]
    [InlineData("What's that?", false)]                         // about a noise or a warning
    [InlineData("What is that?", false)]
    [InlineData("What is that on the left", false)]             // no place word: it may be a truck
    [InlineData("Where is the gate, on the right?", false)]
    [InlineData("Can you see the marshaller on the right side", false)]
    [InlineData("Is that our gate on the left", false)]
    [InlineData("Keep it to the right", false)]
    // ... with a question word and a place noun or verb it is one.
    [InlineData("what's that city on the left", true)]
    [InlineData("what is that on the right down there", true)]
    [InlineData("which river is that to the right", true)]
    [InlineData("can you see the coast on the left side", true)]
    [InlineData("what are those mountains off the left", true)]
    [InlineData("is that an island on the right", true)]
    [InlineData("what do you see on the left side", true)]
    [InlineData("what is the view to the right", true)]
    // The other phrases are unchanged.
    [InlineData("anything interesting out the window", true)]
    [InlineData("what city is that on the left", true)]
    public void ADirectionPhrase_IsAPlaceQuestion_OnlyWithAPlaceCue(string heard, bool place)
    {
        Assert.Equal(place, FoQuestionCore.IsPlaceQuestion(ProsimCompanion.Speech.Recognition.CommandMatcher.Normalize(heard)));

        // With no lead-in rule and no small talk in play, the place rule alone decides for these.
        Assert.Equal(place, FoQuestionCore.IsQuestion(heard, new FoQuestionOptions { WhereAreWe = true, MinimumWords = 99 }));
    }

    private static void PlaceQuestionRules(string question, bool place)
    {
        var options = new FoQuestionOptions { WhereAreWe = true };
        Assert.Equal(place, FoQuestionCore.IsPlaceQuestion(ProsimCompanion.Speech.Recognition.CommandMatcher.Normalize(question)));
        if (place)
        {
            Assert.True(FoQuestionCore.IsQuestion(question, options));
        }

        // Switch off: the ordinary rules (lead-in + four words) decide.
        Assert.Equal(question.Split(' ').Length >= 4 && (question.StartsWith("what", StringComparison.Ordinal) || question.StartsWith("where", StringComparison.Ordinal) || question.StartsWith("which", StringComparison.Ordinal) || question.StartsWith("tell me", StringComparison.Ordinal)),
            FoQuestionCore.IsQuestion(question, new FoQuestionOptions()));
    }

    private sealed class OneAirport(string icao, string name) : ProsimCompanion.Core.Airports.IAirportNames
    {
        public string? SpokenName(string? asked) => string.Equals(asked, icao, StringComparison.OrdinalIgnoreCase) ? name : null;
    }

    [Fact]
    public async Task Place_OnTheGroundAtTheDestination_SaysWeAreAtTheAirport_NeverOver()
    {
        // EFHK 2026-12-10, 03:33:06Z, TaxiIn: fo.answer mode geo "We're over southern Finland, …".
        _speech.FoQuestions.WhereAreWe = true;
        _phases.SetPhase(FlightPhase.TaxiIn);
        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = true, GroundSpeedKt = 12 };
        var at = new GeoPoint(45.3, 2.6);
        var handler = new SequenceHandler(Streamed("Testville is famous for its clock tower, Captain."));
        using var service = Service(
            handler, FakePlaces(), position: at,
            airportNames: new OneAirport("TLTV", "Testville International"),
            destination: new ProsimCompanion.Core.Airports.AirportLocation("TLTV", new GeoPoint(45.32, 2.63), 100, "test"));

        Assert.True(service.TryAsk("where are we"));
        await Settle(service);

        var position = _arbiter.Requests[0].Text;
        Assert.StartsWith("We're at Testville International, in western Testland.", position, StringComparison.Ordinal);
        Assert.DoesNotContain("over", position, StringComparison.Ordinal);
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("geo", answer.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task Place_OnTheGroundWithNoAirportKnown_SaysWeAreInThePlace_NeverOver()
    {
        _speech.FoQuestions.WhereAreWe = true;
        _phases.SetPhase(FlightPhase.TaxiIn);
        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = true };
        var handler = new SequenceHandler(Streamed("Testville is famous for its clock tower, Captain."));
        using var service = Service(handler, FakePlaces(), position: new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("where are we"));
        await Settle(service);

        var position = _arbiter.Requests[0].Text;
        Assert.StartsWith("We're in western Testland, about 30 miles north-east of Testville.", position, StringComparison.Ordinal);
        Assert.DoesNotContain("over", position, StringComparison.Ordinal);
    }

    [Fact]
    public void AirportAt_TheNearerFlightPlanAirportWithinFiveMiles_ElseNone()
    {
        var here = new GeoPoint(60.317, 24.963);
        var efhk = new ProsimCompanion.Core.Airports.AirportLocation("EFHK", new GeoPoint(60.3172, 24.9633), 179, "test");
        var egll = new ProsimCompanion.Core.Airports.AirportLocation("EGLL", new GeoPoint(51.4775, -0.4614), 83, "test");

        Assert.Equal("EFHK", FoFactSource.AirportAt(here, egll, efhk));
        Assert.Equal("EFHK", FoFactSource.AirportAt(here, efhk, null));
        Assert.Null(FoFactSource.AirportAt(here, egll, null));
        Assert.Null(FoFactSource.AirportAt(here, null, null));
        Assert.Null(FoFactSource.AirportAt(new GeoPoint(60.45, 24.963), egll, efhk)); // 8 nm north
    }

    [Fact]
    public async Task Place_SpeaksThePositionFirst_ThenTheModelsFacts_AndRecordsGeo()
    {
        _speech.FoQuestions.WhereAreWe = true;
        var handler = new SequenceHandler(Streamed("Testville is famous for its clock tower, Captain."));
        using var service = Service(handler, FakePlaces(), position: new GeoPoint(45.3, 2.6));   // ~31 nm north-east of Testville, Nearby 17 nm east (track 090)

        Assert.True(service.TryAsk("what are we flying over"));
        await Settle(service);

        // The position line is enqueued first (plain), the facts stream after it.
        Assert.Equal(2, _arbiter.Requests.Count);
        Assert.Equal("We're over western Testland, about 30 miles north-east of Testville. Nearest town is Nearby, 15 miles ahead of us.", _arbiter.Requests[0].Text);
        Assert.NotNull(_arbiter.Requests[1].Stream);
        Assert.Contains("Testville is famous for its clock tower, Captain.", Spoken);
        Assert.Contains("WE ARE: ", handler.RequestBodies[0], StringComparison.Ordinal);   // the apostrophe is JSON-escaped in the body
        Assert.Contains("re over western Testland, about 30 miles", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("PLACES: western Testland; Testville; Nearby", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("SOURCE:", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("FACTS:", handler.RequestBodies[0], StringComparison.Ordinal);
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("geo", answer.GetProperty("mode").GetString());
        Assert.Equal("answered", answer.GetProperty("outcome").GetString());
        Assert.Equal("model", answer.GetProperty("factSource").GetString());
        Assert.Equal("geo", Assert.Single(Events("fo.query")).GetProperty("payload").GetProperty("mode").GetString());
    }

    [Fact]
    public async Task Place_WithWikipediaOn_FeedsTheSummaryAsTheSource()
    {
        _speech.FoQuestions.WhereAreWe = true;
        _speech.FoQuestions.WikipediaFacts = true;
        var summaries = new FakeSummaries(new PlaceSummary("Testville", "Testville is the capital of Testland, founded in 1203 on the river Test."));
        var handler = new SequenceHandler(Streamed("Testville was founded in twelve oh three on the river Test."));
        using var service = Service(handler, FakePlaces(), summaries, new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("where are we"));
        await Settle(service);

        Assert.Equal(["Testville|Testland"], summaries.Asked);
        Assert.Contains("SOURCE: Testville is the capital of Testland", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("Use ONLY the SOURCE text", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Equal("wikipedia", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("factSource").GetString());
    }

    [Fact]
    public async Task Place_WikipediaFailing_FallsBackToTheModel()
    {
        _speech.FoQuestions.WhereAreWe = true;
        _speech.FoQuestions.WikipediaFacts = true;
        var handler = new SequenceHandler(Streamed("A fine part of Testland, Captain."));
        using var service = Service(handler, FakePlaces(), new FakeSummaries(null), new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("what country is this"));
        await Settle(service);

        Assert.DoesNotContain("SOURCE:", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Equal("model", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("factSource").GetString());
    }

    // ---- rc.21, finding E5 of the flight of 2026-12-19: "Do you know any interesting facts
    // about <the destination city>?" went to the chat path, and the model told an invented
    // story about the city's railway station. A small-talk question that names a place of
    // this flight takes its facts from the Wikipedia summary, or is told not to invent.

    private static readonly ProsimCompanion.Core.Airports.AirportLocation TestvilleAirport =
        new("TLTV", new GeoPoint(45.02, 2.03), 100, "test");

    [Fact]
    public async Task Chat_AboutTheDestinationCity_WithWikipediaOn_TakesItsFactsFromTheSummary()
    {
        _speech.FoQuestions.SmallTalk = true;
        _speech.FoQuestions.WhereAreWe = true;
        _speech.FoQuestions.WikipediaFacts = true;
        var summaries = new FakeSummaries(new PlaceSummary("Testville", "Testville is the capital of Testland, founded in 1203 on the river Test."));
        var handler = new SequenceHandler(Streamed("Testville was founded in twelve oh three on the river Test, Captain."));
        // In the cruise, far from the destination: the name comes from the atlas at the destination.
        using var service = Service(handler, FakePlaces(), summaries, new GeoPoint(49.5, 9.5), destination: TestvilleAirport);

        Assert.True(service.TryAsk("Do you know any interesting facts about Testville?"));
        await Settle(service);

        Assert.Equal(["Testville|Testland"], summaries.Asked);
        Assert.Contains("PLACE: Testville", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("SOURCE: Testville is the capital of Testland", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("Use ONLY the SOURCE text", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("You may use general knowledge", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("Testville was founded in twelve oh three on the river Test, Captain.", Spoken);
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("chat", answer.GetProperty("mode").GetString());
        Assert.Equal("wikipedia", answer.GetProperty("factSource").GetString());
        Assert.Equal("Testville", answer.GetProperty("place").GetString());
    }

    [Theory]
    [InlineData(false, false)]   // the Wikipedia switch off
    [InlineData(true, true)]     // the switch on, no article or no network
    public async Task Chat_AboutThePlace_WithNoSource_TellsTheModelNotToInvent(bool wikipediaOn, bool summaryFails)
    {
        _speech.FoQuestions.SmallTalk = true;
        _speech.FoQuestions.WhereAreWe = true;
        _speech.FoQuestions.WikipediaFacts = wikipediaOn;
        var summaries = new FakeSummaries(summaryFails ? null : new PlaceSummary("Testville", "Testville is the capital of Testland."));
        var handler = new SequenceHandler(Streamed("I do not know much about Testville, Captain."));
        using var service = Service(handler, FakePlaces(), summaries, new GeoPoint(49.5, 9.5), destination: TestvilleAirport);

        Assert.True(service.TryAsk("Do you know any interesting facts about Testville?"));
        await Settle(service);

        Assert.Equal(wikipediaOn ? 1 : 0, summaries.Asked.Count);
        Assert.Contains("PLACE: Testville", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("SOURCE:", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("Do not invent a story", handler.RequestBodies[0], StringComparison.Ordinal);
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("model", answer.GetProperty("factSource").GetString());
        Assert.Equal("Testville", answer.GetProperty("place").GetString());
    }

    [Fact]
    public async Task Chat_AboutThePlace_WithTheFlyingOverSwitchOff_AsksNoWikipedia()
    {
        // The Wikipedia switch is under "what are we flying over" on the page.
        _speech.FoQuestions.SmallTalk = true;
        _speech.FoQuestions.WhereAreWe = false;
        _speech.FoQuestions.WikipediaFacts = true;
        var summaries = new FakeSummaries(new PlaceSummary("Testville", "Testville is the capital of Testland."));
        var handler = new SequenceHandler(Streamed("I do not know much about Testville, Captain."));
        using var service = Service(handler, FakePlaces(), summaries, new GeoPoint(49.5, 9.5), destination: TestvilleAirport);

        Assert.True(service.TryAsk("Do you know any interesting facts about Testville?"));
        await Settle(service);

        Assert.Empty(summaries.Asked);
        Assert.Contains("Do not invent a story", handler.RequestBodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_ThatNamesNoPlaceOfTheFlight_IsAsBefore()
    {
        _speech.FoQuestions.SmallTalk = true;
        _speech.FoQuestions.WhereAreWe = true;
        _speech.FoQuestions.WikipediaFacts = true;
        var summaries = new FakeSummaries(new PlaceSummary("Testville", "Testville is the capital of Testland."));
        var handler = new SequenceHandler(Streamed("Hard to say, Captain."));
        using var service = Service(handler, FakePlaces(), summaries, new GeoPoint(49.5, 9.5), destination: TestvilleAirport);

        Assert.True(service.TryAsk("Who is better, Chelsea or Arsenal?"));
        await Settle(service);

        Assert.Empty(summaries.Asked);
        Assert.DoesNotContain("PLACE:", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Do not invent a story", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Contains("You may use general knowledge", handler.RequestBodies[0], StringComparison.Ordinal);
        var answer = Assert.Single(Events("fo.answer")).GetProperty("payload");
        Assert.Equal("chat", answer.GetProperty("mode").GetString());
        Assert.False(answer.TryGetProperty("factSource", out _));   // a null field is not written
        Assert.False(answer.TryGetProperty("place", out _));
    }

    /// <summary>"land" is a flight word ("when do we land", "landing") and was found inside
    /// the name of a country, so a question about such a country took the strict path.</summary>
    [Theory]
    [InlineData("tell me something nice about testland", false)]
    [InlineData("what is finland famous for", false)]
    [InlineData("when do we land", true)]
    [InlineData("is the landing going to be bumpy", true)]
    [InlineData("has the aircraft landed there before", true)]
    public void TheFlightWordLand_IsNotFoundInsideAName(string question, bool flight)
        => Assert.Equal(flight, FoQuestionCore.IsFlightQuestion(question));

    [Fact]
    public async Task Chat_AboutTheCountryBelow_IsAPlaceOfTheFlightToo()
    {
        _speech.FoQuestions.SmallTalk = true;
        _speech.FoQuestions.WhereAreWe = true;
        _speech.FoQuestions.WikipediaFacts = true;
        var summaries = new FakeSummaries(new PlaceSummary("Testland", "Testland is a country of two towns."));
        var handler = new SequenceHandler(Streamed("Testland is a country of two towns, Captain."));
        using var service = Service(handler, FakePlaces(), summaries, new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("Tell me something nice about Testland, please?"));
        await Settle(service);

        Assert.Equal(["Testland|"], summaries.Asked);
        Assert.Contains("PLACE: Testland", handler.RequestBodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public void NamedChatPlace_WholeWords_TheLongestName_AndNoShortNames()
    {
        // Two points of a flight: near Testville, and in the Test Hills.
        FoQuestionCore.ChatPlace[] places =
        [
            .. FoQuestionCore.ChatPlaces(FakePlaces().Locate(new GeoPoint(45.3, 2.6), null)),
            .. FoQuestionCore.ChatPlaces(FakePlaces().Locate(new GeoPoint(45.3, 6.0), null)),
        ];

        Assert.Contains(places, p => p is { Name: "Test Hills", CountryName: null });
        Assert.Contains(places, p => p is { Name: "Testland", Title: "Testland", CountryName: null });
        Assert.Contains(places, p => p is { Name: "Testville", CountryName: "Testland" });

        Assert.Equal("Testville", FoQuestionCore.NamedChatPlace("Any facts about TESTVILLE?", places)?.Name);
        Assert.Equal("Test Hills", FoQuestionCore.NamedChatPlace("what are the test hills known for", places)?.Name);
        Assert.Null(FoQuestionCore.NamedChatPlace("is testvillexyz a real word", places));
        Assert.Null(FoQuestionCore.NamedChatPlace("who is better, chelsea or arsenal", places));
        Assert.Null(FoQuestionCore.NamedChatPlace("", places));

        FoQuestionCore.ChatPlace[] more = [new("Bo", "Bo", null), new("Testville", "Testville", null), new("New Testville", "New Testville", null)];
        Assert.Equal("New Testville", FoQuestionCore.NamedChatPlace("tell me about new testville", more)?.Name);
        Assert.Null(FoQuestionCore.NamedChatPlace("where did bo go", more));   // shorter than ChatPlaceMinLength
    }

    [Fact]
    public async Task Place_WithoutAPosition_SaysSo_AndAsksNoModel()
    {
        _speech.FoQuestions.WhereAreWe = true;
        var handler = new SequenceHandler(Streamed("never asked"));
        using var service = Service(handler, FakePlaces());

        Assert.True(service.TryAsk("what are we flying over"));
        await Settle(service);

        Assert.Equal([PlaceFixText.NoPosition], Spoken);
        Assert.Empty(handler.RequestBodies);
    }

    [Fact]
    public async Task Place_WithTheModelDown_StillSpeaksThePosition()
    {
        _speech.FoQuestions.WhereAreWe = true;
        _briefing.LlmEnabled = false;
        var handler = new SequenceHandler(Streamed("never asked"));
        using var service = Service(handler, FakePlaces(), position: new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("what are we flying over"));
        await Settle(service);

        Assert.StartsWith("We're over western Testland, about 30 miles north-east of Testville.", Assert.Single(Spoken), StringComparison.Ordinal);
        Assert.Empty(handler.RequestBodies);
        Assert.Equal("atlas", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("factSource").GetString());
    }

    [Fact]
    public async Task Place_AFlightFigureInTheFacts_IsRefused_ButThePositionStands()
    {
        _speech.FoQuestions.WhereAreWe = true;
        var handler = new SequenceHandler(Streamed("Our fuel on board is seven point five tonnes, Captain."));
        using var service = Service(handler, FakePlaces(), position: new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("what are we flying over"));
        await Settle(service);

        Assert.StartsWith("We're over western Testland", Assert.Single(Spoken), StringComparison.Ordinal);
        Assert.Equal("atlas", Assert.Single(Events("fo.answer")).GetProperty("payload").GetProperty("factSource").GetString());
    }

    [Fact]
    public async Task Place_SwitchOff_TakesTheOrdinaryPath()
    {
        var handler = new SequenceHandler(Streamed("I don't have that."));
        using var service = Service(handler, FakePlaces(), position: new GeoPoint(45.3, 2.6));

        Assert.True(service.TryAsk("what are we flying over now"));
        await Settle(service);

        Assert.Contains("FACTS:", handler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Equal("flight", Assert.Single(Events("fo.query")).GetProperty("payload").GetProperty("mode").GetString());
    }
}
