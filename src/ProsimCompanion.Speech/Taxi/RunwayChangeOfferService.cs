using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Recognition;
using ProsimCompanion.Speech.SayIntentions;

namespace ProsimCompanion.Speech.Taxi;

/// <summary>The runways the FMS itself has. Null when the FMS has none or cannot be read -
/// never a runway from the OFP, from flight.json or from a manual setting.</summary>
public interface IFmsRunways
{
    string? Departure();

    string? Arrival();
}

/// <summary><see cref="IFmsRunways"/> over the briefing's <see cref="ProcedureSource"/>: the
/// runway counts only when its provenance is "fms" (ProSim's flight plan XML, then the
/// configured FMS dataref). The tiers below it (flight.json, manual) are not the FMS.</summary>
public sealed class ProcedureSourceFmsRunways(ProcedureSource procedures, ILogger<ProcedureSourceFmsRunways> logger) : IFmsRunways
{
    public string? Departure() => Runway(departure: true);

    public string? Arrival() => Runway(departure: false);

    private string? Runway(bool departure)
    {
        try
        {
            var ids = procedures.Resolve(departure);
            return ids.Provenance.TryGetValue("runway", out var tier) && tier == "fms" ? RunwayLocator.NormalizeIdent(ids.Runway) : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "FMS runway lookup failed");
            return null;
        }
    }
}

/// <summary>How a runway change in the MCDU ended.</summary>
/// <param name="FmsAfter">The departure runway the FMS has afterwards, when it could be read.</param>
/// <param name="Reason">Why it failed; null when it worked.</param>
public sealed record RunwayChangeAttempt(bool Changed, string? FmsAfter, string? Reason);

/// <summary>
/// Changes the departure runway in the MCDU. No implementation is registered yet
/// (2026-12-13): the DEPARTURE page of the ProSim MCDU is not known from this repository, and
/// no button is pressed on a page nobody has read. Without one the offer is advice only.
/// </summary>
public interface IDepartureRunwayChanger
{
    /// <summary>True when MCDU actuation is enabled, allowed and the display is there.</summary>
    bool IsArmed { get; }

    Task<RunwayChangeAttempt> ChangeAsync(string runway, CancellationToken cancellationToken = default);
}

/// <summary>
/// The departure runway change offer and the arrival runway notice (2026-12-13; option
/// <c>speech.runwayChangeOffer</c>, off by default). Owner rule: the First Officer offers to
/// change the runway only when the FMS has not already been changed - see
/// <see cref="RunwayChangeRule"/>. Departure: on the ground, from the end of the departure
/// briefing until a line-up or takeoff clearance, once per runway per leg. Arrival: one
/// notice in the descent, never an MCDU write. With the option off this class does nothing.
/// </summary>
public sealed class RunwayChangeOfferService : Core.Hosting.IStartupModule, IDisposable
{
    public const string OfferedEvent = "runway.change-offered";
    public const string ResultEvent = "runway.change-result";
    public const string Tag = "runway.change";
    public const string DepartureBriefingTag = "briefing.departure";

    internal static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(90);

    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly OfpStore _ofp;

    // The airport the aircraft departs from (rc.19, DepartureAirportRule): after an arrival
    // and before the next plan it is not the plan's origin. Null = the plan's origin.
    private readonly IDepartureAirportSource? _departureAirport;
    private readonly WeatherStore _weather;
    private readonly TaxiRouteStore _routes;
    private readonly IFmsRunways _fms;
    private readonly RunwayChangeOfferStore _store;
    private readonly ISpeechArbiter _arbiter;
    private readonly FoLineGate _gate;
    private readonly IFlightPhaseSource _phase;
    private readonly GroundOpsSignals _signals;
    private readonly ISpokenText _spokenText;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<RunwayChangeOfferService> _logger;
    private readonly SayIntentionsFrequencyMonitor? _monitor;
    private readonly IDepartureRunwayChanger? _changer;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _state = new();
    private readonly HashSet<string> _handled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _logged = new(StringComparer.Ordinal);
    private IDisposable? _weatherWatch;

    // Guarded by _state; all per leg (the two sets above too).
    private bool _briefed;
    private bool _closed;
    private string? _atcRunway;
    private bool _arrivalSaid;
    private RunwayChangeOffer? _pending;

    public RunwayChangeOfferService(
        IOptionsMonitor<SpeechOptions> options,
        OfpStore ofp,
        WeatherStore weather,
        TaxiRouteStore routes,
        IFmsRunways fms,
        RunwayChangeOfferStore store,
        ISpeechArbiter arbiter,
        FoLineGate gate,
        IFlightPhaseSource phase,
        GroundOpsSignals signals,
        ISpokenText spokenText,
        JsonlEventLog eventLog,
        ILogger<RunwayChangeOfferService> logger,
        SayIntentionsFrequencyMonitor? monitor = null,
        IDepartureRunwayChanger? changer = null,
        IDepartureAirportSource? departureAirport = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(weather);
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(fms);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(phase);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(spokenText);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _ofp = ofp;
        _weather = weather;
        _routes = routes;
        _fms = fms;
        _store = store;
        _arbiter = arbiter;
        _gate = gate;
        _phase = phase;
        _signals = signals;
        _spokenText = spokenText;
        _eventLog = eventLog;
        _logger = logger;
        _monitor = monitor;
        _changer = changer;
        _departureAirport = departureAirport;
    }

    /// <summary>The last thing started here (a line, an MCDU change), for the tests to await.</summary>
    internal Task LastWork { get; private set; } = Task.CompletedTask;

    public bool Enabled => _options.CurrentValue.RunwayChangeOffer;

    public void Start()
    {
        _arbiter.Observed += OnSpeech;
        _routes.Changed += OnRouteChanged;
        _phase.PhaseChanged += OnPhaseChanged;
        _signals.FlightCycleReset += OnFlightCycleReset;
        _store.Answered += OnAnswered;
        _weatherWatch = _weather.Observe(_ => Evaluate());
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved += OnAtcTransmission;
        }
    }

    public void Dispose()
    {
        _arbiter.Observed -= OnSpeech;
        _routes.Changed -= OnRouteChanged;
        _phase.PhaseChanged -= OnPhaseChanged;
        _signals.FlightCycleReset -= OnFlightCycleReset;
        _store.Answered -= OnAnswered;
        _weatherWatch?.Dispose();
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved -= OnAtcTransmission;
        }

        _stopping.Cancel();
        _stopping.Dispose();
    }

    // ---- what starts a look ----

    private void OnSpeech(SpeechArbiterEvent e)
    {
        if (e.Kind == SpeechEventKind.Spoken && e.Tag == DepartureBriefingTag)
        {
            OnDepartureBriefed();
        }
    }

    /// <summary>The departure briefing was said to its end. Internal for the tests.</summary>
    internal void OnDepartureBriefed()
    {
        if (!Enabled)
        {
            return;
        }

        lock (_state)
        {
            _briefed = true;
        }

        Evaluate();
    }

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission tx) => OnAtcLine(tx.Text);

    /// <summary>An ATC line on COM1. Internal for the tests.</summary>
    internal void OnAtcLine(string text)
    {
        if (!Enabled)
        {
            return;
        }

        lock (_state)
        {
            if (TakeoffClearanceLine.IsLineUpOrTakeoff(text))
            {
                _closed = true; // no offer after the line-up clearance
                return;
            }

            if (RunwayChangeRule.HoldingPointRunway(text) is not { } runway)
            {
                return;
            }

            _atcRunway = runway;
        }

        Evaluate();
    }

    private void OnRouteChanged(TaxiRouteSnapshot _) => Evaluate();

    private void OnPhaseChanged(object? sender, FlightPhaseChangedEventArgs e) => Evaluate();

    private void OnFlightCycleReset(FlightCycleResetKind _)
    {
        lock (_state)
        {
            _briefed = false;
            _closed = false;
            _atcRunway = null;
            _handled.Clear();
            _logged.Clear();
            _arrivalSaid = false;
            _pending = null;
        }
    }

    // ---- the look ----

    /// <summary>Looks at both sides. Internal for the tests.</summary>
    internal void Evaluate()
    {
        try
        {
            if (!Enabled)
            {
                return;
            }

            var phase = _phase.CurrentPhase;
            if (phase is FlightPhase.Preflight or FlightPhase.Departure or FlightPhase.PushbackAndStart or FlightPhase.TaxiOut)
            {
                EvaluateDeparture();
            }
            else if (phase is FlightPhase.Descent or FlightPhase.Approach)
            {
                EvaluateArrival();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Runway change look failed");
        }
    }

    /// <summary>The runway in use for the departure, first available: Ground's taxi
    /// clearance, SayIntentions' departure runway, the ATIS.</summary>
    internal (IReadOnlyList<string> Runways, string Source) DepartureInUse()
    {
        string? atc;
        lock (_state)
        {
            atc = _atcRunway;
        }

        if (atc is not null)
        {
            return ([atc], "atc");
        }

        var route = _routes.Current;
        if (!route.IsArrival && RunwayLocator.NormalizeIdent(route.Route?.TrailingRunway ?? route.DepartureRunway) is { } si)
        {
            return ([si], "sayintentions");
        }

        // The ATIS of the airport the aircraft stands at (commit BI): after an arrival the
        // plan's origin is the airport it left.
        var airport = _departureAirport is null ? _ofp.Current?.OriginIcao : _departureAirport.CurrentIcao;
        return (RunwayChangeRule.RunwaysIn(_weather.Snapshot().ForIcao(airport)?.ActiveRunway), "atis");
    }

    private void EvaluateDeparture()
    {
        var (inUse, source) = DepartureInUse();
        if (inUse.Count == 0)
        {
            return;
        }

        var fms = _fms.Departure();
        var planned = RunwayLocator.NormalizeIdent(_ofp.Current?.PlannedRunwayOut);
        var decision = RunwayChangeRule.Decide(inUse, fms, planned);
        var runway = inUse[0];
        lock (_state)
        {
            if (!_briefed || _closed)
            {
                return;
            }

            if (decision.Action == RunwayChangeAction.Nothing)
            {
                if (decision.Reason == "fms-has-runway-in-use" && _logged.Add(runway))
                {
                    _logger.LogInformation("Runway in use {InUse} ({Source}): the FMS has it - nothing to say", runway, source);
                }

                return;
            }

            if (_store.Asking.QuestionStands || !_handled.Add(runway))
            {
                return; // once per runway per leg
            }
        }

        var offer = new RunwayChangeOffer(runway, fms!, planned ?? "", source);
        if (decision.Action == RunwayChangeAction.Statement)
        {
            var text = RunwayChangeLines.Statement(offer);
            Record(OfferedEvent, offer, "statement", decision.Reason, text);
            LastWork = SayAsync(text, offer, "statement");
            return;
        }

        if (_changer?.IsArmed != true)
        {
            var text = RunwayChangeLines.Advice(offer);
            Record(OfferedEvent, offer, "advice", decision.Reason, text);
            LastWork = SayAsync(text, offer, "advice");
            return;
        }

        lock (_state)
        {
            _pending = offer;
        }

        if (!_store.Ask(RunwayChangeLines.CardPrompt(offer), offer))
        {
            lock (_state)
            {
                _pending = null;
                _handled.Remove(runway);
            }

            return;
        }

        Record(OfferedEvent, offer, "question", decision.Reason, RunwayChangeLines.Question(offer));
    }

    private void EvaluateArrival()
    {
        var ofp = _ofp.Current;
        var inUse = RunwayChangeRule.RunwaysIn(_weather.Snapshot().ForIcao(ofp?.DestinationIcao)?.ActiveRunway);
        var fms = _fms.Arrival();
        var planned = RunwayLocator.NormalizeIdent(ofp?.PlannedRunwayIn);

        // The same "already changed" rule: only while the FMS still has the planned runway.
        if (RunwayChangeRule.Decide(inUse, fms, planned).Action != RunwayChangeAction.Offer)
        {
            return;
        }

        lock (_state)
        {
            if (_arrivalSaid)
            {
                return;
            }

            _arrivalSaid = true;
        }

        var offer = new RunwayChangeOffer(inUse[0], fms!, planned!, "atis");
        var text = RunwayChangeLines.ArrivalNotice(offer, _spokenText.Airport(ofp!.DestinationIcao));
        Record(OfferedEvent, offer, "arrival-notice", "fms-is-planned", text);
        LastWork = SayAsync(text, offer, "arrival-notice", arrival: true);
    }

    // ---- the answer ----

    private void OnAnswered(object? sender, (bool Accepted, string Source) answer)
    {
        RunwayChangeOffer? offer;
        lock (_state)
        {
            offer = _pending;
            if (offer is null || !string.Equals(_store.Asking.Answer?.Subject, offer.Subject, StringComparison.Ordinal))
            {
                return;
            }

            _pending = null;
        }

        if (answer.Accepted)
        {
            LastWork = ChangeAsync(offer, answer.Source);
            return;
        }

        if (answer.Source == "timeout")
        {
            // No answer: nothing more is said, and this runway is not offered again.
            Record(ResultEvent, offer, "unanswered", answer.Source, "", _fms.Departure());
            return;
        }

        Record(ResultEvent, offer, "declined", answer.Source, RunwayChangeLines.Declined, _fms.Departure());
        _ = _arbiter.EnqueueAsync(new SpeechRequest(RunwayChangeLines.Declined, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(30), Tag: Tag));
    }

    private async Task ChangeAsync(RunwayChangeOffer offer, string answeredBy)
    {
        var attempt = new RunwayChangeAttempt(false, null, "no MCDU changer");
        try
        {
            if (_changer is { IsArmed: true } changer)
            {
                attempt = await changer.ChangeAsync(offer.InUse, _stopping.Token).ConfigureAwait(false);
            }
            else if (_changer is not null)
            {
                attempt = new RunwayChangeAttempt(false, null, "MCDU actuation is not armed");
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Runway change to {Runway} failed", offer.InUse);
            attempt = new RunwayChangeAttempt(false, null, ex.GetType().Name);
        }

        var text = attempt.Changed ? RunwayChangeLines.Changed(offer.InUse) : RunwayChangeLines.Failed;
        Record(ResultEvent, offer, attempt.Changed ? "changed" : "failed", answeredBy, text, attempt.FmsAfter ?? _fms.Departure(), attempt.Reason);
        _ = _arbiter.EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(30), Tag: Tag));
    }

    /// <summary>A line with no question: through the FO's line gate.</summary>
    private async Task SayAsync(string text, RunwayChangeOffer offer, string form, bool arrival = false)
    {
        try
        {
            var gate = await _gate.WaitAsync(MaxHold, dropWhenCritical: false, _stopping.Token).ConfigureAwait(false);
            var fmsAfter = arrival ? _fms.Arrival() : _fms.Departure();
            Record(ResultEvent, offer, gate.Clear ? form : "not-said", "none", gate.Clear ? text : "", fmsAfter, gate.Clear ? null : gate.Reason);
            if (gate.Clear)
            {
                await _arbiter.EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(30), Tag: Tag), _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Runway change line failed");
        }
    }

    private void Record(string type, RunwayChangeOffer offer, string outcome, string detail, string text, string? fmsAfter = null, string? reason = null)
    {
        _logger.LogInformation(
            "{Event} {Outcome} ({Detail}): in use {InUse} ({Source}), FMS {Fms}, planned {Planned}",
            type, outcome, detail, offer.InUse, offer.Source, offer.Fms, offer.Planned);
        if (type == OfferedEvent)
        {
            _eventLog.Record(type, new { form = outcome, rule = detail, text, inUse = offer.InUse, fms = offer.Fms, planned = offer.Planned, source = offer.Source });
        }
        else
        {
            _eventLog.Record(type, new { outcome, answeredBy = detail, text, fmsBefore = offer.Fms, fmsAfter, inUse = offer.InUse, planned = offer.Planned, source = offer.Source, reason });
        }
    }
}

/// <summary>The First Officer's sentences about a runway change. Pure.</summary>
public static class RunwayChangeLines
{
    public const string Declined = "Your runway.";
    public const string Failed = "I couldn't change the runway, please do it.";

    private static readonly IReadOnlyList<string> Grammar =
    [
        .. ConfirmVocabulary.Affirm, .. ConfirmVocabulary.Negative, .. ConfirmVocabulary.SayAgain,
        "set it", "go ahead", "please do", "no thanks i'll do it", "i'll do it", "i will do it", "leave it",
    ];

    /// <summary>The offer as a captain's question (see <see cref="Gsx.CaptainsQuestionDialogue"/>).</summary>
    public static Gsx.CaptainsQuestionPhrases Table { get; } = new(
        Topic: RunwayChangeOfferStore.QuestionDefinition.Topic,
        LogName: "Runway change offer",
        MicOwner: "runwayChangeOffer",
        EventName: "runway.change-question",
        Grammar: _ => Grammar,
        SpokenPrompt: question => RunwayChangeOffer.Parse(question.Subject) is { } offer ? Question(offer) : question.Prompt,
        Interpret: (heard, _) => Interpret(heard) switch
        {
            true => Gsx.QuestionReply.Yes,
            false => Gsx.QuestionReply.No,
            null => null,
        },
        UnclearPrompt: _ => "Say again - shall I set it, yes or no?",
        UnansweredPhrase: (_, _) => "",
        RaisedPayload: question => new { subject = question.Subject, prompt = question.Prompt },
        AnsweredPayload: (question, reply, heard) => new { subject = question.Subject, outcome = reply.Kind == Gsx.QuestionReplyKind.Yes ? "accepted" : "declined", heard },
        UnansweredPayload: (question, _) => new { subject = question.Subject, outcome = "unanswered" });

    /// <summary>"ATIS has runway three four in use, we planned two eight"</summary>
    public static string Lead(RunwayChangeOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var inUse = Runway(offer.InUse);
        var first = offer.Source switch
        {
            "atc" => $"Ground gave us runway {inUse}",
            "sayintentions" => $"SayIntentions has runway {inUse} for departure",
            _ => $"ATIS has runway {inUse} in use",
        };
        return $"{first}, we planned {Runway(offer.Planned)}";
    }

    public static string Question(RunwayChangeOffer offer) => $"{Lead(offer)}. Shall I set {Runway(offer.InUse)} in the MCDU?";

    public static string Advice(RunwayChangeOffer offer) => $"{Lead(offer)}, you'll want to change it in the MCDU.";

    public static string Statement(RunwayChangeOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return $"Runway in use is {Runway(offer.InUse)}, the FMS has {Runway(offer.Fms)}.";
    }

    public static string ArrivalNotice(RunwayChangeOffer offer, string airport)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var name = string.IsNullOrWhiteSpace(airport) ? "The" : airport.Trim();
        return $"{name} ATIS has runway {Runway(offer.InUse)} for landing, the FMS has {Runway(offer.Fms)}.";
    }

    public static string Changed(string runway) => $"Runway {Runway(runway)} set. Please select the SID and recheck the takeoff data.";

    public static string CardPrompt(RunwayChangeOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return $"Runway {offer.InUse} is in use ({offer.Source}), we planned {offer.Planned}. Shall I set {offer.InUse} in the MCDU?";
    }

    /// <summary>Yes, no, or not an answer (null).</summary>
    public static bool? Interpret(string heard)
    {
        ArgumentNullException.ThrowIfNull(heard);
        var text = CommandMatcher.Normalize(heard);
        if (text.Contains("i ll do it", StringComparison.Ordinal) || text.Contains("i will do it", StringComparison.Ordinal)
            || text.Contains("leave it", StringComparison.Ordinal)
            || text.Contains("don t", StringComparison.Ordinal) || text.Contains("do not", StringComparison.Ordinal))
        {
            return false;
        }

        if (text.Contains("set it", StringComparison.Ordinal) || text.Contains("go ahead", StringComparison.Ordinal)
            || text.Contains("please do", StringComparison.Ordinal))
        {
            return true;
        }

        if (ConfirmVocabulary.Negative.Any(n => text == n || text.StartsWith(n + " ", StringComparison.Ordinal)))
        {
            return false;
        }

        return ConfirmVocabulary.Affirm.Any(a => text == a || text.StartsWith(a + " ", StringComparison.Ordinal)) ? true : null;
    }

    private static string Runway(string designator) => SpokenText.RunwayOrNull(designator) ?? designator;
}
