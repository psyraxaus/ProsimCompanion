using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Geo;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Questions;

/// <summary>What one question came to — for the session event and the tests.</summary>
public enum FoAnswerOutcome
{
    /// <summary>The model's answer was spoken (streamed, verified sentence by sentence).</summary>
    Answered,

    /// <summary>The streamed answer failed verification before a word was spoken; the strict re-ask verified and was spoken.</summary>
    AnsweredOnRetry,

    /// <summary>Nothing verifiable arrived: the fixed "no verified answer" line was spoken.</summary>
    Unverified,

    /// <summary>The time budget ran out before the first spoken word: the fixed line was spoken.</summary>
    TimedOut,

    /// <summary>Sterile cockpit: the question was recorded and dropped without a word.</summary>
    Sterile,

    /// <summary>The LLM is known-unhealthy or not configured: the offline advisory was spoken.</summary>
    LlmOffline,

    /// <summary>Another question is still being answered.</summary>
    Busy,

    /// <summary>A Critical callout cut the answer short; nothing more was said.</summary>
    Preempted,
}

/// <summary>
/// Free-form questions to the FO (issue #149): the <see cref="IFreeFormQuestionHandler"/> the
/// router consults last. A question is answered by the LLM from the live
/// <see cref="FoFactSheet"/> through the streaming narrator, every number verified against the
/// sheet; a failed verification before any speech earns ONE strict re-ask (non-streamed), and
/// after that the fixed line. The answer is speech and a session event — it is never parsed,
/// never routed and never reaches any aircraft, radio, MCDU or GSX path.
/// <para>
/// Sterile cockpit (below the sterile ceiling in climb / descent / approach, and the
/// takeoff-roll / initial-climb / rollout phases): the question is dropped WITHOUT a reply and
/// recorded as such — the FO staying silent is the SOP, and a "stand by, after ten thousand"
/// would itself be the chatter the rule forbids. Owner decision 2026-10-03.
/// </para>
/// </summary>
public sealed class FoQuestionService : IFreeFormQuestionHandler, IDisposable
{
    public const string QueryEvent = "fo.query";
    public const string AnswerEvent = "fo.answer";
    public const string Tag = "fo.answer";

    private readonly IOptionsMonitor<SpeechOptions> _speech;
    private readonly IOptionsMonitor<BriefingOptions> _briefing;
    private readonly OpenAiChatClient _llm;
    private readonly StreamingNarrator _narrator;
    private readonly ISpeechArbiter _arbiter;
    private readonly IFlightPhaseSource _flight;
    private readonly FoFactSource _facts;
    private readonly LlmHealthStore _llmHealth;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FoQuestionService> _logger;
    private readonly Persona.PersonaService? _persona;
    private readonly IPlaceLookup? _places;
    private readonly IPlaceSummarySource? _summaries;
    // Optional: the spoken airport name for the on-ground place answer (2026-12-10).
    private readonly Core.Airports.IAirportNames? _airportNames;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private Task? _inFlight;

    public FoQuestionService(
        IOptionsMonitor<SpeechOptions> speech,
        IOptionsMonitor<BriefingOptions> briefing,
        OpenAiChatClient llm,
        StreamingNarrator narrator,
        ISpeechArbiter arbiter,
        IFlightPhaseSource flight,
        FoFactSource facts,
        LlmHealthStore llmHealth,
        JsonlEventLog eventLog,
        ILogger<FoQuestionService> logger,
        Persona.PersonaService? persona = null,
        IPlaceLookup? places = null,
        IPlaceSummarySource? summaries = null,
        Core.Airports.IAirportNames? airportNames = null)
    {
        _airportNames = airportNames;
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(briefing);
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(narrator);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(llmHealth);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _speech = speech;
        _briefing = briefing;
        _llm = llm;
        _narrator = narrator;
        _arbiter = arbiter;
        _flight = flight;
        _facts = facts;
        _llmHealth = llmHealth;
        _eventLog = eventLog;
        _logger = logger;
        _persona = persona;
        _places = places;
        _summaries = summaries;
    }

    private FoQuestionOptions Options => _speech.CurrentValue.FoQuestions;

    public bool Enabled => Options.Enabled;

    /// <summary>The answer in progress, for tests to await. Null when idle.</summary>
    internal Task? InFlight => _inFlight;

    /// <summary>Clock for the budget timers; tests shorten it.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public const string AckEvent = "fo.ack";

    public bool TryAsk(string rawUtterance)
    {
        var options = Options;
        if (!options.Enabled)
        {
            return false;
        }

        // A plain acknowledgement is not a question (issue #176, 2026-10-10: "No questions.
        // Thank you for the briefing." went to the model as small talk and came back as
        // "Let's get this show on the road."). Consumed here: one fixed word, or nothing —
        // never the model, never a "didn't catch that".
        if (FoQuestionCore.IsAcknowledgement(rawUtterance))
        {
            var response = options.AcknowledgeSmallTalk ? FoQuestionCore.AckWord : "";
            _logger.LogInformation("FO acknowledgement \"{Text}\" -> \"{Response}\"", rawUtterance, response);
            _eventLog.Record(AckEvent, new { text = rawUtterance, response });
            if (response.Length > 0)
            {
                Speak(response);
            }

            return true;
        }

        if (!FoQuestionCore.IsQuestion(rawUtterance, options))
        {
            return false;
        }

        var question = FoQuestionCore.StripWakeWord(rawUtterance);
        var context = Context();
        var mode = Mode(question);
        _eventLog.Record(QueryEvent, new { question, mode, phase = context.Phase.ToString(), sterile = IsSterile(context) });

        if (IsSterile(context))
        {
            // Dropped on purpose — see the class summary. Recorded so the flight review can
            // see the question was heard.
            _logger.LogInformation("FO question dropped in the sterile cockpit: \"{Question}\"", question);
            Record(question, FoAnswerOutcome.Sterile, "", null, null, 0);
            return true;
        }

        // The place path needs no model for the position line — it answers from the atlas
        // and only adds facts when the model is up (#153).
        if (mode != "geo" && (!_llm.IsConfigured || !_briefing.CurrentValue.LlmEnabled || _llmHealth.Snapshot().IsUnhealthy))
        {
            Speak(FoQuestionCore.LlmOffline);
            Record(question, FoAnswerOutcome.LlmOffline, FoQuestionCore.LlmOffline, null, null, 0);
            return true;
        }

        if (!_oneAtATime.Wait(0))
        {
            Speak(FoQuestionCore.StandBy);
            Record(question, FoAnswerOutcome.Busy, FoQuestionCore.StandBy, null, null, 0);
            return true;
        }

        _inFlight = Task.Run(async () =>
        {
            try
            {
                await AnswerAsync(question).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "FO question failed: \"{Question}\"", question);
                Speak(FoQuestionCore.NoVerifiedAnswer);
                Record(question, FoAnswerOutcome.Unverified, FoQuestionCore.NoVerifiedAnswer, null, null, 0);
            }
            finally
            {
                _oneAtATime.Release();
            }
        });
        return true;
    }

    /// <summary>"geo" (the place below, issue #153 — checked first, "where are we" has a flight
    /// word in it), "flight" (strict, fact sheet, verified) or "chat" (small talk, issue #152) —
    /// chat only with the switch on and no flight word in the question.</summary>
    private string Mode(string question)
    {
        if (Options.WhereAreWe && _places is not null && FoQuestionCore.IsPlaceQuestion(CommandMatcher.Normalize(question)))
        {
            return "geo";
        }

        return Options.SmallTalk && !FoQuestionCore.IsFlightQuestion(question) ? "chat" : "flight";
    }

    private async Task AnswerAsync(string question)
    {
        var mode = Mode(question);
        if (mode == "geo")
        {
            await AnswerPlaceAsync(question).ConfigureAwait(false);
            return;
        }

        if (mode == "chat")
        {
            var checkedInstead = await AnswerChatAsync(question).ConfigureAwait(false);
            if (!checkedInstead)
            {
                return;
            }

            // The model said "Let me check." — the question was about the flight after all.
        }

        await AnswerFlightAsync(question).ConfigureAwait(false);
    }

    /// <summary>The small-talk path (issue #152): general knowledge allowed, numbers not
    /// verified (trivia, not flight data), but every sentence passes the chat guard — a line
    /// about THIS flight with a figure in it is refused. Returns true when the model answered
    /// "Let me check." so the caller re-runs the strict path.</summary>
    private async Task<bool> AnswerChatAsync(string question)
    {
        var options = Options;
        var clock = Stopwatch.StartNew();
        var personaFragment = _persona?.SystemPromptFragment(Persona.PersonaStyleCategory.Advisory) ?? "";

        // A question about a place of this flight (flight of 2026-12-19: an invented story
        // about the destination city): the facts come from the place's Wikipedia summary when
        // that switch is on and the fetch answers; else the model is told not to invent. The
        // fetch is before the time budget, so it does not take time from the model.
        var place = NamedPlace(question);
        string? source = null;
        if (place is not null && options.WhereAreWe && options.WikipediaFacts && _summaries is not null)
        {
            var summary = await _summaries.SummaryAsync(place.Title, place.CountryName, CancellationToken.None).ConfigureAwait(false);
            source = string.IsNullOrWhiteSpace(summary?.Extract) ? null : summary.Extract;
        }

        var factSource = place is null ? null : source is null ? "model" : "wikipedia";
        var systemPrompt = place is null
            ? FoQuestionCore.ChatSystemPrompt(personaFragment)
            : FoQuestionCore.ChatPlaceSystemPrompt(personaFragment, source is not null);
        var userPrompt = place is null
            ? FoQuestionCore.ChatUserPrompt(question)
            : FoQuestionCore.ChatPlaceUserPrompt(question, place.Name, source);

        using var audio = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, options.TimeBudgetSeconds)));
        var latch = new FirstAudioLatch();
        var standBy = StandByAsync(options, latch, audio.Token);

        var plan = new NarrationPlan(
            "fo.chat", systemPrompt, userPrompt, [], [],
            new SpeechRequest("FO chat", SpeechPriority.Normal, TimeSpan.FromSeconds(30), Tag: Tag), [])
        {
            VerifyNumbers = false,
            Guard = FoQuestionCore.ChatSentenceAllowed,
            OnFirstSpeech = () => StandDown(budget),
            OnFirstAudio = () => latch.Mark(audio),
            // "Let me check." hands the question to the strict path: nothing may follow it. The
            // model is told "and nothing more" and does not always stop (lab test 2026-12-05,
            // same server: 5 of 20 runs went on after a fixed line).
            StopAfter = FoQuestionCore.IsLetMeCheck,
        };

        NarrationResult? result = null;
        var timedOut = false;
        try
        {
            result = await _narrator.RunAsync(plan, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            timedOut = true;
        }
        finally
        {
            latch.Mark(audio);
            await standBy.ConfigureAwait(false);
        }

        if (timedOut)
        {
            Speak(FoQuestionCore.NoVerifiedAnswer);
            Record(question, FoAnswerOutcome.TimedOut, FoQuestionCore.NoVerifiedAnswer, null, null, clock.ElapsedMilliseconds, "chat", factSource, place?.Name);
            return false;
        }

        if (result!.Preempted)
        {
            Record(question, FoAnswerOutcome.Preempted, result.Text, result.FirstTokenMs, result.FirstAudioMs, clock.ElapsedMilliseconds, "chat", factSource, place?.Name);
            return false;
        }

        if (result.LlmSentences > 0 && result.Takeover == TakeoverReason.None)
        {
            // The hand-over is decided by the LAST spoken sentence: the plan stops after the
            // fixed line, so a lead-in ("Good question. Let me check.") hands over too. Before
            // 2026-12-06 the WHOLE text had to be the line — one extra sentence and the flight
            // question was never answered.
            var chunker = new SentenceChunker();
            var last = chunker.Push(result.Text.Trim()).LastOrDefault();
            last = chunker.Flush() ?? last;
            var escaped = last is not null && FoQuestionCore.IsLetMeCheck(last);
            Record(question, FoAnswerOutcome.Answered, result.Text, result.FirstTokenMs, result.FirstAudioMs, clock.ElapsedMilliseconds, escaped ? "chat→flight" : "chat", factSource, place?.Name);
            return escaped;
        }

        // Refused by the guard, or nothing said: the fixed line (no strict re-ask for chat —
        // there is no fact to re-ask about).
        Speak(FoQuestionCore.NoVerifiedAnswer);
        Record(question, FoAnswerOutcome.Unverified, (result.Text + " " + FoQuestionCore.NoVerifiedAnswer).Trim(),
            result.FirstTokenMs, result.FirstAudioMs, clock.ElapsedMilliseconds, "chat", factSource, place?.Name);
        return false;
    }

    /// <summary>The place of this flight that a small-talk question names, from the atlas at
    /// the destination, at the position now and at the origin (in that order). Null with no
    /// atlas, with no known point, or when the question names none of them. No network.</summary>
    private FoQuestionCore.ChatPlace? NamedPlace(string question)
    {
        if (_places is null)
        {
            return null;
        }

        try
        {
            var places = _facts.FlightPlaces().SelectMany(point => FoQuestionCore.ChatPlaces(_places.Locate(point, null)));
            return FoQuestionCore.NamedChatPlace(question, places);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FO chat: the place of the question could not be read");
            return null;
        }
    }

    /// <summary>The place path (issue #153). The position line is spoken AT ONCE from the atlas
    /// — no model in that loop, so where we are never waits on, or comes from, the LLM. Then,
    /// with the model up, one or two facts about the named places: from a Wikipedia summary
    /// when that switch is on and the fetch answers inside its three seconds, else from the
    /// model's own knowledge under the chat guard. A slow or silent model after the position
    /// line costs nothing — the Captain already has the answer, so there is no fixed line.</summary>
    private async Task AnswerPlaceAsync(string question)
    {
        var options = Options;
        var clock = Stopwatch.StartNew();
        var located = _facts.PositionAndTrack();
        if (located is null)
        {
            Speak(PlaceFixText.NoPosition);
            Record(question, FoAnswerOutcome.Unverified, PlaceFixText.NoPosition, null, null, clock.ElapsedMilliseconds, "geo");
            return;
        }

        var fix = _places!.Locate(located.Value.Position, located.Value.TrackTrueDeg);
        // On the ground we are AT an airport or IN a place, never "over" (EFHK 2026-12-10).
        var (onGround, airportIcao) = _facts.GroundPlace();
        var position = PlaceFixText.Spoken(fix, onGround, onGround ? _airportNames?.SpokenName(airportIcao) : null);
        Speak(position);
        if (fix.IsEmpty)
        {
            Record(question, FoAnswerOutcome.Answered, position, null, null, clock.ElapsedMilliseconds, "geo", "atlas");
            return;
        }

        var llmUp = _llm.IsConfigured && _briefing.CurrentValue.LlmEnabled && !_llmHealth.Snapshot().IsUnhealthy;
        if (!llmUp)
        {
            Record(question, FoAnswerOutcome.Answered, position, null, null, clock.ElapsedMilliseconds, "geo", "atlas");
            return;
        }

        var factSource = "model";
        string? source = null;
        if (options.WikipediaFacts && _summaries is not null)
        {
            var town = fix.Reference ?? fix.Nearest;
            var title = town?.Town.Name ?? fix.Region?.Name ?? fix.Country?.Name;
            if (title is not null)
            {
                var summary = await _summaries.SummaryAsync(title, fix.Country?.Name, CancellationToken.None).ConfigureAwait(false);
                if (summary is not null)
                {
                    source = summary.Extract;
                    factSource = "wikipedia";
                }
            }
        }

        var personaFragment = _persona?.SystemPromptFragment(Persona.PersonaStyleCategory.Advisory) ?? "";
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, options.TimeBudgetSeconds)));
        var plan = new NarrationPlan(
            "fo.place", FoQuestionCore.PlaceSystemPrompt(personaFragment, source is not null),
            FoQuestionCore.PlaceUserPrompt(position, PlaceFixText.PlaceNames(fix), source, question), [], [],
            new SpeechRequest("FO place facts", SpeechPriority.Normal, TimeSpan.FromSeconds(30), Tag: Tag), [])
        {
            VerifyNumbers = false,
            Guard = FoQuestionCore.ChatSentenceAllowed,
            OnFirstSpeech = () =>
            {
                try
                {
                    budget.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    // Already finished.
                }
            },
        };

        NarrationResult? result = null;
        try
        {
            result = await _narrator.RunAsync(plan, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            // The position was said; the facts did not come in time. Nothing more to say.
        }

        var facts = result is { LlmSentences: > 0, Takeover: TakeoverReason.None } ? result.Text : "";
        var text = (position + " " + facts).Trim();
        var outcome = result is { Preempted: true } ? FoAnswerOutcome.Preempted : FoAnswerOutcome.Answered;
        Record(question, outcome, text, result?.FirstTokenMs, result?.FirstAudioMs, clock.ElapsedMilliseconds, "geo", facts.Length > 0 ? factSource : "atlas");
    }

    private async Task AnswerFlightAsync(string question)
    {
        var options = Options;
        var clock = Stopwatch.StartNew();
        var sheet = _facts.Build(DateTimeOffset.UtcNow);
        var personaFragment = _persona?.SystemPromptFragment(Persona.PersonaStyleCategory.Advisory) ?? "";
        var system = FoQuestionCore.SystemPrompt(personaFragment);

        // The budget runs until the first spoken word, then the answer plays out. The
        // "stand by" line fills the gap when the model (or the synthesizer) is slow but still
        // inside the budget — measured to the first AUDIO (issue #176).
        using var audio = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, options.TimeBudgetSeconds)));
        var latch = new FirstAudioLatch();
        var standBy = StandByAsync(options, latch, audio.Token);

        var plan = new NarrationPlan(
            "fo.answer", system, FoQuestionCore.UserPrompt(sheet, question), sheet.AllowedNumbers, [],
            new SpeechRequest("FO answer", SpeechPriority.Normal, TimeSpan.FromSeconds(30), Tag: Tag), [])
        {
            // The first sentence is handed over: the time budget stands down. The budget token
            // is the one the arbiter item was enqueued with — left armed, it cut every answer
            // at exactly 6.0 s mid-sentence (owner's gate test 2026-10-03: three answers,
            // totalMs 6012–6020, outcome preempted).
            OnFirstSpeech = () => StandDown(budget),
            // The first word is actually heard: the "stand by" timer stands down.
            OnFirstAudio = () => latch.Mark(audio),
            // "I don't have that." is the whole answer: the model is told "and nothing more"
            // and does not always stop (lab test 2026-12-05: 5 of 20 runs went on about "the
            // facts list").
            StopAfter = FoQuestionCore.IsDontHaveThat,
        };

        NarrationResult? result = null;
        var timedOut = false;
        try
        {
            result = await _narrator.RunAsync(plan, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            timedOut = true;
        }
        finally
        {
            latch.Mark(audio);
            await standBy.ConfigureAwait(false);
        }

        if (timedOut)
        {
            Speak(FoQuestionCore.NoVerifiedAnswer);
            Record(question, FoAnswerOutcome.TimedOut, FoQuestionCore.NoVerifiedAnswer, null, null, clock.ElapsedMilliseconds, "flight");
            return;
        }

        if (result!.Preempted)
        {
            Record(question, FoAnswerOutcome.Preempted, result.Text, result.FirstTokenMs, result.FirstAudioMs, clock.ElapsedMilliseconds, "flight");
            return;
        }

        if (result.LlmSentences > 0 && result.Takeover == TakeoverReason.None)
        {
            Record(question, FoAnswerOutcome.Answered, result.Text, result.FirstTokenMs, result.FirstAudioMs, clock.ElapsedMilliseconds, "flight");
            return;
        }

        if (result.LlmSentences > 0)
        {
            // Part of the answer was heard and the rest failed: finish honestly, no re-ask —
            // a second answer after half of a first one would be worse than the fixed line.
            Speak(FoQuestionCore.NoVerifiedAnswer);
            Record(question, FoAnswerOutcome.Unverified, result.Text + " " + FoQuestionCore.NoVerifiedAnswer,
                result.FirstTokenMs, result.FirstAudioMs, clock.ElapsedMilliseconds, "flight");
            return;
        }

        // Nothing was spoken (verification failed, the model said nothing, or errored before
        // speech): ONE strict re-ask inside what is left of the budget, non-streamed.
        if (result.Takeover == TakeoverReason.VerifyFailed && !budget.IsCancellationRequested)
        {
            var retry = await StrictRetryAsync(system, sheet, question, budget.Token).ConfigureAwait(false);
            if (retry is not null)
            {
                Speak(retry);
                Record(question, FoAnswerOutcome.AnsweredOnRetry, retry, result.FirstTokenMs, null, clock.ElapsedMilliseconds, "flight");
                return;
            }
        }

        Speak(FoQuestionCore.NoVerifiedAnswer);
        Record(question, budget.IsCancellationRequested ? FoAnswerOutcome.TimedOut : FoAnswerOutcome.Unverified,
            FoQuestionCore.NoVerifiedAnswer, result.FirstTokenMs, null, clock.ElapsedMilliseconds, "flight");
    }

    private async Task<string?> StrictRetryAsync(string system, FoFactSheet sheet, string question, CancellationToken budget)
    {
        try
        {
            var text = await _llm.CompleteAsync(system, FoQuestionCore.StrictUserPrompt(sheet, question), budget).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            // The same rule as the streamed path: the fixed line is the whole answer, whatever
            // the model added after it. Cut like the narrator cuts, so both paths agree.
            var chunker = new SentenceChunker();
            var first = chunker.Push(text.Trim()).FirstOrDefault() ?? chunker.Flush();
            if (first is not null && FoQuestionCore.IsDontHaveThat(first))
            {
                return FoQuestionCore.DontHaveThat;
            }

            var check = NumberVerifier.Check(SpokenNumberText.ToDigits(text), sheet.AllowedNumbers);
            if (check.Ok)
            {
                return text.Trim();
            }

            _logger.LogWarning("FO answer strict re-ask still unverified: {Tokens}", string.Join(", ", check.Offending));
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FO answer strict re-ask failed");
            return null;
        }
    }

    /// <summary>The arbiter tag of the "Stand by." filler, so the flight review can tell it
    /// from the answer.</summary>
    public const string StandByTag = "fo.standby";

    /// <summary>How long the filler may wait for a free speech slot — as long as the answer.</summary>
    internal static readonly TimeSpan StandByTtl = TimeSpan.FromSeconds(30);

    /// <summary>"Stand by." when no AUDIO of the answer has started by the deadline (issue
    /// #176). A validity check: the arbiter drops it unspoken if the answer started playing
    /// (or ended) before it reached the front of the queue — it is a filler, never a line
    /// after the answer. A separate fixed line, never a segment of the answer.
    /// High priority and a long TTL since 2026-12-19: on 2026-12-17 it was a Low line with
    /// the 6 s budget as its TTL. A ground-crew line held the speech slot for 7 s, the
    /// answer (Normal) went ahead of it when the slot was free, and the filler expired
    /// unspoken after ten seconds of silence. High puts it ahead of the answer and of every
    /// routine line at the next free slot; it does not cut a line that is playing. The
    /// validity check, not the clock, is what ends it.</summary>
    private async Task StandByAsync(FoQuestionOptions options, FirstAudioLatch latch, CancellationToken audio)
    {
        if (options.StandBySeconds <= 0)
        {
            return;
        }

        try
        {
            await Delay(TimeSpan.FromSeconds(options.StandBySeconds), audio).ConfigureAwait(false);
            if (latch.Started)
            {
                return;
            }

            _logger.LogInformation("FO answer: no audio {Seconds} s after the question — saying stand by", options.StandBySeconds);
            _ = _arbiter.EnqueueAsync(new SpeechRequest(
                FoQuestionCore.StandBy, SpeechPriority.High,
                Ttl: StandByTtl,
                IsStillValid: () => !latch.Started,
                Tag: StandByTag), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The answer began (or ended) first.
        }
    }

    /// <summary>The time budget is withdrawn once the model's first sentence is on its way.</summary>
    private static void StandDown(CancellationTokenSource budget)
    {
        try
        {
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The answer already finished.
        }
    }

    /// <summary>Set once the answer's first audio plays — or the answer is over, whichever
    /// comes first; either way the "stand by" stands down.</summary>
    private sealed class FirstAudioLatch
    {
        private volatile bool _started;

        public bool Started => _started;

        public void Mark(CancellationTokenSource audio)
        {
            _started = true;
            try
            {
                audio.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The answer already finished and the token with it.
            }
        }
    }

    private SpeechContext Context()
    {
        var view = _flight.Snapshot();
        return new SpeechContext(view.Phase, view.Data?.AltitudeFt ?? 0, view.Data?.IsValid ?? false);
    }

    private bool IsSterile(SpeechContext context)
        => context.Phase is FlightPhase.TakeoffRoll or FlightPhase.InitialClimb or FlightPhase.LandingRollout
            || SterileCockpitRule.IsSterile(_speech.CurrentValue, context);

    /// <summary>The ONLY way an answer leaves this class: text to the arbiter. Nothing here
    /// ever calls a feature, a dataref or a router.</summary>
    private void Speak(string text)
        => _ = _arbiter.EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, TimeSpan.FromSeconds(30), Tag: Tag));

    private void Record(string question, FoAnswerOutcome outcome, string text, double? firstTokenMs, double? firstAudioMs, long totalMs, string? mode = null, string? factSource = null, string? place = null)
    {
        _logger.LogInformation("FO question \"{Question}\" -> {Outcome} in {TotalMs} ms: \"{Answer}\"", question, outcome, totalMs, text);
        _eventLog.Record(AnswerEvent, new
        {
            question,
            mode = mode ?? Mode(question),
            outcome = outcome switch
            {
                FoAnswerOutcome.Answered => "answered",
                FoAnswerOutcome.AnsweredOnRetry => "answered-on-retry",
                FoAnswerOutcome.Unverified => "unverified",
                FoAnswerOutcome.TimedOut => "timed-out",
                FoAnswerOutcome.Sterile => "sterile",
                FoAnswerOutcome.LlmOffline => "llm-offline",
                FoAnswerOutcome.Busy => "busy",
                _ => "preempted",
            },
            text,
            firstTokenMs = firstTokenMs is { } t ? Math.Round(t) : (double?)null,
            firstAudioMs = firstAudioMs is { } a ? Math.Round(a) : (double?)null,
            totalMs,
            model = _briefing.CurrentValue.LlmModel,
            // The place path (#153): "atlas" (position line alone), "wikipedia" or "model"; and
            // a small-talk question that names a place of this flight (rc.21): "wikipedia" or
            // "model", with the name in "place". Null on each other answer.
            factSource,
            place,
        });
    }

    public void Dispose() => _oneAtATime.Dispose();
}
