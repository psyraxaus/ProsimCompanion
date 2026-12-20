using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.VoiceReference;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>One data-driven ATC request from config/atc-requests.json.</summary>
public sealed class AtcRequestDefinition
{
    public List<string> Phrases { get; set; } = [];
    public string Station { get; set; } = "";
    public string CommType { get; set; } = "";
    public bool IsDeparture { get; set; }
    public string Icao { get; set; } = "";
    public string Faa { get; set; } = "";
}

/// <summary>
/// SayIntentions integration (Prosim2FO semantics): flight.json polled at 1 Hz for the active
/// flight context, ATC requests transmitted via GET sayAs on COM1 (255-char cap), optional
/// getWX comms lookup for auto-tune via setFreq, and who works the radios:
/// <list type="bullet">
/// <item>the comms hand-over by flight phase (issue #171, <c>sayIntentions.commsHandover.*</c>,
/// off by default) — <see cref="CommsHandoverCore"/> decides from the app's own phase edges,
/// its runway geometry and ATC's hand-offs; this shell writes <c>SIAI_COPILOT</c>, speaks the
/// one FO line and records <c>sayintentions.comms</c>;</item>
/// <item>the legacy departure gate (<c>departureGatingEnabled</c>): a new active flight hands
/// comms to the SI copilot (SIAI_COPILOT=1); flight.json's <c>distance_to_runway</c> ≤ 0.3 nm
/// takes them back, tunes Tower, announces, and the takeoff request restores them. Ignored
/// while the hand-over is on.</item>
/// </list>
/// The SIAI L:var radio-clear gate (<see cref="RadioClearGate"/>, 2026-10-08) holds a
/// transmission while COM1 is busy; without a sim connection it is the predecessor's fixed
/// 400 ms settle. Request text comes from <see cref="AtcRequestTemplate"/> (issue #140): a
/// stand SayIntentions has not named yet falls back to the stand GSX loaded, and a clause
/// with no value is dropped whole.
/// </summary>
public sealed class SayIntentionsService : IVoiceFeature, Core.Hosting.IStartupModule, IDisposable
{
    private const string ApiBase = "https://apipri.sayintentions.ai/sapi";
    private const int ReadoutMaxChars = 220;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static readonly string[] CaptainOverridePhrases =
        ["i have the radios", "i have comms", "my radios"];

    private static readonly string[] CopilotOverridePhrases =
        ["you have the radios", "you have comms", "your radios"];

    private readonly IOptionsMonitor<SayIntentionsOptions> _options;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SayIntentionsService> _logger;
    private readonly OfpStore? _ofp; // issue #184: the {diversion} template value
    private readonly Core.State.ConfigProblemStore? _configProblems;
    private readonly IFlightPhaseSource? _phase;
    private readonly RunwayLocator? _runways;
    private readonly IDepartureRunwaySource? _departureRunway;
    private readonly PushbackChoiceStore? _pushback;
    private readonly GsxDiagnosticsStore? _gsx;
    private readonly SayIntentionsFrequencyMonitor? _frequencyMonitor;

    /// <summary>The FO working the radios (owner request 2026-10-25): while its switch is on the
    /// hand-over by phase, the legacy gate and the readouts here are inert and SIAI_COPILOT is
    /// always written 0; the voice override flips its owner instead.</summary>
    private readonly FoRadiosService? _foRadios;
    private readonly StepClimbStore? _stepClimb; // {stepLevel} for "request climb" (issue #189)
    private readonly Core.Airports.Taxi.TaxiRouteStore? _taxiRoutes; // the route for the other pillars (2026-12-13)
    private readonly RadioClearGate _radioGate;
    private readonly Com1TransmitGate _transmitGate;

    /// <summary>The COM1 transmit gate of this service; the composition test asks that the two
    /// services that transmit have the same one (rc.21, DO).</summary>
    internal Com1TransmitGate TransmitGate => _transmitGate;

    private readonly AtcRadioWatch? _atcRadio;
    private readonly CommsHandoverCore _handover = new();
    private readonly RunwayLookupCache _runwayCache = new();
    private readonly object _gate = new();

    private List<AtcRequestDefinition> _requests = [];
    private Timer? _timer;
    private FlightContext _flight = FlightContext.Empty;
    private bool _wasActive;
    private DepartureState _departure = DepartureState.Idle;
    private RunwayGeometry? _departureThreshold;
    private int _runwayLookupBusy;

    private enum DepartureState
    {
        Idle,
        CommsTakenBack,
        Requested,
        Restored,
    }

    private sealed record FlightContext(
        bool IsActive,
        string? ApiKey,
        string? Callsign,
        string? Gate,
        string? DepartureRunway,
        string? Airport,
        string? Origin,
        double DistanceToRunway)
    {
        /// <summary>The taxi fields of the same read (rc.16). Kept apart from the rest: the
        /// taxi-route event is built from this alone, never from the record, which carries
        /// the API key.</summary>
        public TaxiRouteReading Taxi { get; init; } = TaxiRouteReading.None;

        public static FlightContext Empty { get; } =
            new(false, null, null, null, null, null, null, double.MaxValue);
    }

    /// <summary>Optional <paramref name="configProblems"/>: a malformed atc-requests.json
    /// surfaces on the web UI (issue #74) instead of only a log warning. Optional
    /// <paramref name="simVars"/>: the SIAI L:vars for the radio-clear gate; null = the fixed
    /// 400 ms settle. The remaining optional collaborators serve the comms hand-over (issue
    /// #171: phase edges, runway geometry) and the stand fallback (issue #140: the stand GSX
    /// loaded, via the pushback advisor's store or the GSX gate context); each is null in a
    /// composition that lacks it and the feature degrades to "unknown".</summary>
    public SayIntentionsService(
        IOptionsMonitor<SayIntentionsOptions> options,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<SayIntentionsService> logger,
        Core.State.ConfigProblemStore? configProblems = null,
        Core.Aircraft.ISimVars? simVars = null,
        IFlightPhaseSource? phase = null,
        RunwayLocator? runways = null,
        IDepartureRunwaySource? departureRunway = null,
        PushbackChoiceStore? pushback = null,
        GsxDiagnosticsStore? gsx = null,
        SayIntentionsFrequencyMonitor? frequencyMonitor = null,
        OfpStore? ofp = null,
        StepClimbStore? stepClimb = null,
        FoRadiosService? foRadios = null,
        Core.Airports.Taxi.TaxiRouteStore? taxiRoutes = null,
        AtcRadioWatch? atcRadio = null,
        Com1TransmitGate? transmitGate = null)
    {
        _atcRadio = atcRadio;
        // The shared gate of the composition; with none (a test), a gate of its own.
        _transmitGate = transmitGate ?? new Com1TransmitGate();
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _taxiRoutes = taxiRoutes;
        _ofp = ofp;
        _options = options;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _configProblems = configProblems;
        _phase = phase;
        _runways = runways;
        _departureRunway = departureRunway;
        _pushback = pushback;
        _gsx = gsx;
        _frequencyMonitor = frequencyMonitor;
        _foRadios = foRadios;
        _stepClimb = stepClimb;
        _radioGate = new RadioClearGate(simVars, logger, () => frequencyMonitor?.LastAtcTextUtc);
    }

    /// <summary>Roster declaration (see <see cref="VoiceFeatureDeclaration"/>): the ATC requests,
    /// composed from atc-requests.json, after the company features and before ground control.</summary>
    public static VoiceFeatureDeclaration Declared { get; } = new()
    {
        Precedence = 200,
        Gate = VoiceFeatureGate.ByOption("sayIntentions.enabled", VoiceReferenceTextIds.OffSayIntentions),
        Description = new ComposedVoiceReference(AtcVoiceReference.Compose),
    };

    VoiceFeatureDeclaration IVoiceFeature.Declaration => Declared;

    public bool Enabled => _options.CurrentValue.Enabled;

    /// <summary>flight.json's <c>assigned_gate</c> as read on every 1 Hz poll (null when
    /// SayIntentions has no active flight). Consumed by
    /// <see cref="SayIntentionsArrivalGateSource"/>; timer thread.</summary>
    public event Action<string?>? AssignedGateObserved;

    public IEnumerable<string> Phrases
    {
        get
        {
            var phrases = _requests.SelectMany(r => r.Phrases);
            var handover = _options.CurrentValue.CommsHandover;
            return handover.Enabled && handover.VoiceOverride
                ? phrases.Concat(CaptainOverridePhrases).Concat(CopilotOverridePhrases)
                : phrases;
        }
    }

    /// <summary>The loaded request phrasebook (atc-requests.json) — the Voice Reference drawer
    /// (issue #136) shows each request with its station and transmission.</summary>
    public IReadOnlyList<AtcRequestDefinition> Requests => _requests;

    /// <summary>Who has the radios as far as the hand-over knows (status surfaces).</summary>
    public CommsOwner CommsOwner
    {
        get
        {
            lock (_gate)
            {
                return _handover.Owner;
            }
        }
    }

    public bool ValueParse => false;

    public void Start()
    {
        LoadRequests();
        if (_phase is not null)
        {
            _phase.PhaseChanged += OnPhaseChanged;
        }

        if (_frequencyMonitor is not null)
        {
            _frequencyMonitor.AtcTransmissionObserved += OnAtcTransmission;
        }

        _timer = new Timer(_ => PollFlightJson(), null, 1000, 1000);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        if (_phase is not null)
        {
            _phase.PhaseChanged -= OnPhaseChanged;
        }

        if (_frequencyMonitor is not null)
        {
            _frequencyMonitor.AtcTransmissionObserved -= OnAtcTransmission;
        }

        _radioGate.Dispose();
    }

    public bool TryHandle(string utterance)
    {
        var options = _options.CurrentValue;
        if (!options.Enabled)
        {
            return false;
        }

        var text = CommandMatcher.Normalize(utterance);
        if (options.CommsHandover is { Enabled: true, VoiceOverride: true } && TryHandleOverride(text, options))
        {
            return true;
        }

        var request = _requests.FirstOrDefault(r =>
            r.Phrases.Any(p => CommandMatcher.Normalize(p).Equals(text, StringComparison.Ordinal)));
        if (request is null)
        {
            return false;
        }

        FlightContext flight;
        lock (_gate)
        {
            flight = _flight;
        }

        if (!flight.IsActive)
        {
            _ = _arbiter.SpeakAsync("SayIntentions has no active flight.", SpeechPriority.Normal);
            return true;
        }

        // Positive acknowledgement BEFORE any network work (issue #52): the silent-clearance
        // defect was exactly this gap — the request transmitted with no FO feedback at all.
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            PickAcknowledgement(request.Station),
            SpeechPriority.Normal,
            Ttl: TimeSpan.FromSeconds(20),
            Tag: "sayintentions.ack"));

        _ = TransmitRequestAsync(request, flight, options);
        return true;
    }

    /// <summary>Every request that went out on COM1 (voice or the beacon sequence), after sayAs —
    /// the push-clearance radio notes "requested" from it.</summary>
    internal event Action<AtcRequestDefinition>? RequestTransmitted;

    /// <summary>True when a request can go out now: pillar on, a flight filed, a key at hand.</summary>
    internal bool CanTransmitRequests
    {
        get
        {
            var options = _options.CurrentValue;
            if (!options.Enabled)
            {
                return false;
            }

            FlightContext flight;
            lock (_gate)
            {
                flight = _flight;
            }

            return flight.IsActive && ResolveApiKey(flight, options) is not null;
        }
    }

    /// <summary>Transmits the catalog request one of whose phrases is <paramref name="phrase"/>
    /// exactly as a spoken request would go — acknowledgement, radio-clear gate, the FO's
    /// voice, sayAs. False when there is no such request, no active flight or no key. The
    /// beacon-orchestrated pushback asks for push and start through this (2026-11-07).</summary>
    internal async Task<bool> TransmitRequestByPhraseAsync(string phrase)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(phrase);
        var options = _options.CurrentValue;
        var text = CommandMatcher.Normalize(phrase);
        var request = _requests.FirstOrDefault(r =>
            r.Phrases.Any(p => CommandMatcher.Normalize(p).Equals(text, StringComparison.Ordinal)));
        if (request is null || !options.Enabled)
        {
            return false;
        }

        FlightContext flight;
        lock (_gate)
        {
            flight = _flight;
        }

        if (!flight.IsActive || ResolveApiKey(flight, options) is null)
        {
            return false;
        }

        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            PickAcknowledgement(request.Station),
            SpeechPriority.Normal,
            Ttl: TimeSpan.FromSeconds(20),
            Tag: "sayintentions.ack"));
        await TransmitRequestAsync(request, flight, options).ConfigureAwait(false);
        return true;
    }

    /// <summary>"I have the radios" / "you have the radios": the pilot flips the owner.</summary>
    private bool TryHandleOverride(string normalized, SayIntentionsOptions options)
    {
        CommsOwner wanted;
        if (CaptainOverridePhrases.Any(p => CommandMatcher.Normalize(p).Equals(normalized, StringComparison.Ordinal)))
        {
            wanted = CommsOwner.Captain;
        }
        else if (CopilotOverridePhrases.Any(p => CommandMatcher.Normalize(p).Equals(normalized, StringComparison.Ordinal)))
        {
            wanted = CommsOwner.Copilot;
        }
        else
        {
            return false;
        }

        if (options.FoRadios.Enabled && _foRadios is not null)
        {
            // The FO works the radios: the override parks or wakes the FO; the SI copilot stays off.
            var captain = wanted == CommsOwner.Captain;
            if (_foRadios.CaptainOwns == captain)
            {
                _ = _arbiter.SpeakAsync(captain ? "The radios are already yours." : "I already have the radios.", SpeechPriority.Normal);
                return true;
            }

            _foRadios.SetCaptainOwns(captain);
            _ = _arbiter.SpeakAsync(captain ? "Your radios, Captain." : "I have the radios.", SpeechPriority.Normal);
            return true;
        }

        FlightContext flight;
        CommsHandoverDecision? decision;
        lock (_gate)
        {
            flight = _flight;
            decision = _handover.Override(wanted);
        }

        if (!flight.IsActive)
        {
            _ = _arbiter.SpeakAsync("SayIntentions has no active flight.", SpeechPriority.Normal);
            return true;
        }

        if (decision is null)
        {
            _ = _arbiter.SpeakAsync(
                wanted == CommsOwner.Captain ? "The radios are already yours." : "I already have the radios.",
                SpeechPriority.Normal);
            return true;
        }

        _ = ApplyHandoverAsync(decision, flight, options);
        return true;
    }

    /// <summary>Rotating "Roger — calling {station}" so repeated requests don't sound like a
    /// recording. Deterministic enough not to matter; variety is the whole point.</summary>
    private static string PickAcknowledgement(string station)
    {
        var name = string.IsNullOrWhiteSpace(station) ? "them" : station;
        string[] variants =
        [
            $"Roger — calling {name}.",
            $"Roger, I'll call {name}.",
            $"Copied — calling {name} now.",
        ];
        return variants[Random.Shared.Next(variants.Length)];
    }

    private async Task TransmitRequestAsync(
        AtcRequestDefinition request, FlightContext flight, SayIntentionsOptions options)
    {
        Com1TransmitGate.Lease? com1 = null;
        try
        {
            var apiKey = ResolveApiKey(flight, options);
            if (apiKey is null)
            {
                _logger.LogWarning("SayIntentions request skipped — no API key");
                _ = _arbiter.SpeakAsync(
                    "I can't reach SayIntentions — no API key.", SpeechPriority.Normal);
                return;
            }

            // One transmission on COM1 at a time, shared with the FO's read-backs and
            // check-ins (rc.21, DO): the tune, the wait, the voice and sayAs are one unit.
            com1 = await _transmitGate.EnterAsync("request").ConfigureAwait(false);
            if (options.AutoTuneFrequency && request.CommType.Length > 0)
            {
                await TryAutoTuneAsync(apiKey, flight, request.CommType).ConfigureAwait(false);
            }

            // Radio-clear gate: hold while ATC is talking on COM1 (SIAI L:vars), bounded.
            var gate = await _radioGate.WaitForClearAsync().ConfigureAwait(false);
            var (radioWait, radioBusy) = (gate.Waited, gate.TimedOut);
            var (values, standFrom, gsxStandFrom) = Values(flight);
            var message = AtcRequestTemplate.Fill(PickTemplate(request, options), values);

            // The audible FO→ATC call (issue #52): the FO voices the exact transmission text
            // locally, awaited so it finishes before sayAs makes ATC react. Off when
            // SayIntentions itself voices sayAs audibly (live-verify) — double audio.
            if (options.FoSpeaksTransmission)
            {
                // RadioSpeech (2026-10-29): "runway 27R" → "two seven right", the spelled stand's
                // hyphens → spaces, as for every FO read-back; sayAs still gets the text form.
                await _arbiter.EnqueueAsync(new SpeechRequest(
                    RadioSpeech.Spoken(message, RadioSpeech.Style(options.Phraseology), flight.Callsign),
                    SpeechPriority.Normal,
                    Ttl: TimeSpan.FromSeconds(30),
                    Tag: "sayintentions.tx")).ConfigureAwait(false);
            }

            await SayAsAsync(apiKey, message).ConfigureAwait(false);
            com1.Dispose();
            try
            {
                RequestTransmitted?.Invoke(request);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A request-transmitted listener failed");
            }

            _eventLog.Record("sayintentions.request", new
            {
                station = request.Station,
                message,
                radioWaitMs = (int)radioWait.TotalMilliseconds,
                radioBusyAtTx = radioBusy,
                standFrom,
                gsxStand = gsxStandFrom,
                // What the gate read (2026-12-19, telemetry only).
                receivingAtGateStart = gate.ReceivingAtStart,
                receivingStale = gate.Unreadable,
                msSinceAtcText = gate.MsSinceAtcText,
                gateWaitedForEdge = gate.WaitedForEdge,
            });

            // Legacy gate only: the takeoff request hands the radios back so the SI copilot
            // reads the clearance back. Under the hand-over the captain keeps them through
            // the takeoff clearance and the first departure hand-off (issue #171, step d).
            // With the FO working the radios (2026-10-29) the hand-back must not happen
            // either — SIAI_COPILOT=1 would put the SI copilot on the takeoff clearance
            // beside our own FO.
            if (request.IsDeparture && !options.CommsHandover.Enabled && !options.FoRadios.Enabled)
            {
                lock (_gate)
                {
                    _departure = DepartureState.Requested;
                }

                await SetVarAsync(apiKey, "SIAI_COPILOT", "1").ConfigureAwait(false);
                lock (_gate)
                {
                    _departure = DepartureState.Restored;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SayIntentions request failed");
            _ = _arbiter.SpeakAsync(
                "The SayIntentions request failed — see the log.", SpeechPriority.Normal);
        }
        finally
        {
            com1?.Dispose(); // nothing when it was given back already
        }
    }

    /// <summary>The template values for <paramref name="flight"/>, with the stand fallback
    /// (issue #140): SayIntentions' <c>assigned_gate</c>, else the stand as GSX names it, else
    /// the pushback advisor's stand — only on the ground before the takeoff roll, where every
    /// request that names a stand is made. <c>GsxStandFrom</c> says which of the two GSX-side
    /// sources answered (<see cref="StandFromGateContext"/> / <see cref="StandFromPushbackAdvisor"/>);
    /// null when <c>StandFrom</c> is not "gsx".</summary>
    private (AtcRequestValues Values, string StandFrom, string? GsxStandFrom) Values(FlightContext flight)
    {
        var gate = flight.Gate?.Trim();
        var standFrom = "none";
        string? gsxStandFrom = null;
        if (!string.IsNullOrWhiteSpace(gate))
        {
            standFrom = "sayintentions";
        }
        else if (GsxStandName() is { } gsxStand)
        {
            gate = gsxStand.Name;
            standFrom = "gsx";
            gsxStandFrom = gsxStand.Source;
        }

        // Issue #184: the diversion destination while one overlays the OFP; blank otherwise, so
        // the "request diversion to {diversion}" entry is dropped whole without one.
        var diversion = _ofp is { IsDiverted: true } ? _ofp.Current?.DestinationIcao : null;
        var stepLevel = _stepClimb?.Snapshot().NextFlightLevel is { } fl ? fl.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return (new AtcRequestValues(flight.Callsign, gate, flight.DepartureRunway, flight.Airport, flight.Origin, diversion, stepLevel), standFrom, gsxStandFrom);
    }

    /// <summary>The <c>gsxStand</c> value of the <c>sayintentions.request</c> event when GSX's
    /// own gate context named the stand.</summary>
    internal const string StandFromGateContext = "gate-context";

    /// <summary>The <c>gsxStand</c> value when GSX had no gate context and the pushback
    /// advisor's stand was used.</summary>
    internal const string StandFromPushbackAdvisor = "pushback-advisor";

    /// <summary>The departure stand for the radio: the name GSX shows (the gate context's last
    /// segment, "Terminal 5B (531-548)|Stand 546R" → "Stand 546R"), else the pushback advisor's
    /// stand ("Gate 208", the parking catalogue's display name). Null after the takeoff roll —
    /// the arrival stand is a different question.</summary>
    private (string Name, string Source)? GsxStandName()
    {
        var phase = _phase?.CurrentPhase ?? FlightPhase.Unknown;
        if (!(phase.IsBeforeTaxiOut() || phase is FlightPhase.TaxiOut or FlightPhase.Unknown))
        {
            return null;
        }

        return DepartureStandName(_gsx?.Snapshot().GateContextKey, _pushback?.Snapshot().Stand);
    }

    /// <summary>GSX's name first, the advisor's only when GSX has none. Pure.
    /// 2026-12-10, EGLL 545L on rc.13: the advisor came first and said "Gate 545W" — at a stand
    /// with left and right positions GSX's context did not resolve Exact in the parking
    /// catalogue, so the advisor took the scenery's nearest parking by position, and Ground
    /// heard "stand five-four-five-Whiskey" while GSX, the pilot and the charts said 545L.</summary>
    internal static (string Name, string Source)? DepartureStandName(string? gsxGateContextKey, string? advisorStand)
    {
        if (!string.IsNullOrWhiteSpace(gsxGateContextKey))
        {
            var last = gsxGateContextKey
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last))
            {
                return (last, StandFromGateContext);
            }
        }

        return string.IsNullOrWhiteSpace(advisorStand) ? null : (advisorStand.Trim(), StandFromPushbackAdvisor);
    }

    private readonly TaxiRouteIntake _taxiRoute = new();

    /// <summary>SayIntentions' taxi route, for a later feature (rc.16): an event when the route
    /// text or the point count changes, and the origin hold point once per change. Only the
    /// taxi fields, the assigned gate and the departure runway are written - nothing else of
    /// flight.json, and never the API key. No speech, no option.</summary>
    private void RecordTaxiRoute(TaxiRouteReading taxi, string? gate, string? departureRunway)
    {
        var phase = _phase?.CurrentPhase ?? FlightPhase.Unknown;
        var departing = phase.IsBeforeTaxiOut() || phase is FlightPhase.TaxiOut or FlightPhase.TakeoffRoll;

        // A reading left over from an earlier flight is not used (2026-12-13, EFHK, 2 s after
        // the session started: the arrival route of an earlier flight and a hold point at
        // LGTS; a briefing in the 16 s before the right route came would have read it). Not
        // in the store, not the tracker's last route, no hold-point event - one line and one
        // event per distinct reading.
        var observed = _taxiRoute.Observe(taxi, gate, departing ? departureRunway : null, phase, _phase?.Snapshot().Data?.Position);
        if (observed.Ignored is { } ignored)
        {
            _logger.LogInformation(
                "SayIntentions taxi route ignored ({Reason}, {DistanceKm} km): {Route} to {Gate}",
                ignored.Reason, ignored.DistanceKm, (ignored.Route ?? "none").ReplaceLineEndings(" "),
                (ignored.Gate ?? "no gate").ReplaceLineEndings(" "));
            _eventLog.Record("sayintentions.taxi-route-ignored", new
            {
                reason = ignored.Reason,
                route = ignored.Route,
                gate = ignored.Gate,
                distanceKm = ignored.DistanceKm,
                points = ignored.Points,
                phase = ignored.Phase,
            });
            return;
        }

        if (observed.Route is { } route)
        {
            // The same change, for the features that use the route (2026-12-13): the text in
            // parts and every point. In memory only; nothing is asked and nothing is said here.
            _taxiRoutes?.Set(new Core.Airports.Taxi.TaxiRouteSnapshot(
                Core.Airports.Taxi.TaxiRouteParser.Parse(taxi.Route),
                [.. taxi.Path.Select(p => new GeoPoint(p.Lat, p.Lon))],
                route.LengthM,
                route.Gate,
                phase,
                DateTimeOffset.UtcNow)
            {
                DepartureRunway = departing ? departureRunway : null,
            });
            _logger.LogInformation(
                "SayIntentions taxi route: {Route} ({Points} points, {LengthM} m)",
                (route.Route ?? "none").ReplaceLineEndings(" "), route.Points, route.LengthM);
            _eventLog.Record("sayintentions.taxi-route", new
            {
                route = route.Route,
                points = route.Points,
                first = Point(route.First),
                last = Point(route.Last),
                lengthM = route.LengthM,
                gate = route.Gate,
                runway = route.Runway,
                phase = route.Phase,
                path = route.Path.Select(p => new { lat = p.Lat, lon = p.Lon }).ToArray(),
            });
        }

        if (observed.Cleared is { } cleared)
        {
            // SayIntentions sent no route after one was held: the store above now holds
            // none (rc.19). One event, beside the taxi-route event with route null.
            _logger.LogInformation(
                "SayIntentions taxi route cleared (was {Route}, {Points} points)",
                (cleared.PreviousRoute ?? "none").ReplaceLineEndings(" "), cleared.PreviousPoints);
            _eventLog.Record("sayintentions.taxi-route-cleared", new
            {
                previousRoute = cleared.PreviousRoute,
                previousPoints = cleared.PreviousPoints,
                gate = cleared.Gate,
                phase = cleared.Phase,
            });
        }

        if (observed.HoldPoint is { } hold)
        {
            _eventLog.Record("sayintentions.hold-point", new { lat = hold.Lat, lon = hold.Lon, heading = hold.Heading });
        }

        static object? Point(TaxiPoint? p) => p is null ? null : new { lat = p.Lat, lon = p.Lon };
    }

    private void PollFlightJson()
    {
        try
        {
            var options = _options.CurrentValue;
            if (!options.Enabled)
            {
                return;
            }

            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SayIntentionsAI", "flight.json");
            var flight = ReadFlightJson(path);
            var handover = options.CommsHandover;
            var legacyGate = options.DepartureGatingEnabled && !handover.Enabled && !options.FoRadios.Enabled;

            bool becameActive;
            bool gateTripped;
            var needRunway = false;
            CommsHandoverDecision? decision = null;
            lock (_gate)
            {
                becameActive = flight.IsActive && !_wasActive;
                if (!flight.IsActive)
                {
                    _departure = DepartureState.Idle;
                    if (_wasActive)
                    {
                        _handover.Reset();
                    }
                }

                gateTripped = flight.IsActive
                    && _departure == DepartureState.Idle
                    && legacyGate
                    && flight.DistanceToRunway <= options.DepartureGateDistanceNm;
                if (gateTripped)
                {
                    _departure = DepartureState.CommsTakenBack;
                }

                _wasActive = flight.IsActive;
                _flight = flight;

                if (handover.Enabled && flight.IsActive)
                {
                    var rules = CommsHandoverRules.From(handover);
                    if (becameActive)
                    {
                        decision = _handover.OnFlightActive(_phase?.CurrentPhase ?? FlightPhase.Unknown, rules);
                    }

                    needRunway = _handover.Phase == FlightPhase.TaxiOut && _departureThreshold is null;
                    decision ??= _handover.OnDistanceToRunway(DistanceToDepartureRunwayNm(), rules);
                }
            }

            if (needRunway)
            {
                _ = PrimeDepartureRunwayAsync();
            }

            // Every poll, raw (null while no flight): the arrival-gate source dedupes and
            // phase-gates on its side. Raised on the timer thread.
            AssignedGateObserved?.Invoke(flight.IsActive ? flight.Gate : null);

            if (flight.IsActive)
            {
                RecordTaxiRoute(flight.Taxi, flight.Gate, flight.DepartureRunway);
            }

            if (becameActive && legacyGate)
            {
                // The SI copilot owns comms on the ground and handles readbacks.
                _ = WithApiKey(flight, options, key => SetVarAsync(key, "SIAI_COPILOT", "1"));
            }

            if (gateTripped)
            {
                _ = TakeCommsForDepartureAsync(flight, options);
            }

            if (decision is not null)
            {
                _ = ApplyHandoverAsync(decision, flight, options);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "flight.json poll failed");
        }
    }

    // ---- Comms hand-over (issue #171) ----

    private void OnPhaseChanged(object? sender, FlightPhaseChangedEventArgs e)
    {
        try
        {
            var options = _options.CurrentValue;
            if (!options.Enabled || !options.CommsHandover.Enabled)
            {
                return;
            }

            if (e.Current == FlightPhase.TaxiOut)
            {
                _ = PrimeDepartureRunwayAsync();
            }

            FlightContext flight;
            CommsHandoverDecision? decision;
            lock (_gate)
            {
                flight = _flight;
                decision = _handover.OnPhaseChanged(e.Current, CommsHandoverRules.From(options.CommsHandover));
            }

            if (decision is null)
            {
                return;
            }

            if (!flight.IsActive)
            {
                _logger.LogDebug("Comms hand-over {Trigger} skipped — SayIntentions has no active flight", decision.Trigger);
                return;
            }

            _ = ApplyHandoverAsync(decision, flight, options);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Comms hand-over on phase change failed");
        }
    }

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission tx)
    {
        try
        {
            var options = _options.CurrentValue;
            var handover = options.CommsHandover;
            if (!options.Enabled || !handover.Enabled || options.FoRadios.Enabled)
            {
                return;
            }

            FlightContext flight;
            CommsHandoverDecision? decision = null;
            CommsOwner owner;
            FlightPhase phase;
            lock (_gate)
            {
                flight = _flight;
                owner = _handover.Owner;
                phase = _handover.Phase;
                if (tx.Handoff is { } handoff && handoff.Station.Contains("tower", StringComparison.OrdinalIgnoreCase))
                {
                    decision = _handover.OnTowerHandoff(CommsHandoverRules.From(handover));
                }
            }

            if (decision is not null && flight.IsActive)
            {
                _ = ApplyHandoverAsync(decision, flight, options);
                return;
            }

            // The captain heard ATC himself; the FO relays only while the copilot has the radios.
            if (owner != CommsOwner.Copilot)
            {
                return;
            }

            if (tx.Handoff is { } assigned)
            {
                if (!handover.AnnounceHandoffs)
                {
                    return;
                }

                var frequency = Callouts.Aviation.ToDigits(
                    (assigned.Khz / 1000.0).ToString("F3", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.'));
                var station = SayIntentionsFrequencyMonitor.SpeakableStation(assigned.Station);
                Readout("handoff", $"ATC handed us to {station}, {frequency}.", tx.Text);
                return;
            }

            if (handover.ReadTaxiClearance
                && phase is FlightPhase.PushbackAndStart or FlightPhase.TaxiOut
                && tx.Text.Contains("taxi", StringComparison.OrdinalIgnoreCase))
            {
                var text = tx.Text.Length > ReadoutMaxChars ? tx.Text[..ReadoutMaxChars].TrimEnd() + "…" : tx.Text;
                Readout("taxi", $"Taxi clearance: {text}", tx.Text);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ATC transmission readout failed");
        }
    }

    private void Readout(string kind, string spoken, string source)
    {
        _eventLog.Record("sayintentions.atc-readout", new { kind, text = spoken, source });
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            spoken, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(45), Tag: "sayintentions.readout"));
    }

    /// <summary>One hand-over: the setVar write, Tower at the holding point, the FO line and
    /// the <c>sayintentions.comms</c> event. Failures log and leave the core's owner as decided
    /// — the next edge corrects it.</summary>
    private async Task ApplyHandoverAsync(CommsHandoverDecision decision, FlightContext flight, SayIntentionsOptions options)
    {
        if (options.FoRadios.Enabled)
        {
            _logger.LogDebug("Comms hand-over {Trigger} skipped — the FO works the radios", decision.Trigger);
            return;
        }

        var handover = options.CommsHandover;
        var line = decision.Owner == CommsOwner.Copilot
            ? handover.CopilotLine
            : decision.Trigger switch
            {
                "holding-point" => handover.HoldingPointLine,
                "approach" or "tower-handoff" => handover.ApproachLine,
                _ => handover.CaptainLine,
            };

        _logger.LogInformation(
            "Comms hand-over: {Owner} has the radios ({Trigger}, {Phase})",
            decision.Owner, decision.Trigger, decision.Phase);
        _eventLog.Record("sayintentions.comms", new
        {
            owner = decision.Owner.ToString().ToLowerInvariant(),
            trigger = decision.Trigger,
            phase = decision.Phase.ToString(),
            text = line,
        });

        try
        {
            var apiKey = ResolveApiKey(flight, options);
            if (apiKey is null)
            {
                _logger.LogWarning("Comms hand-over {Trigger} not sent — no API key", decision.Trigger);
                return;
            }

            await SetVarAsync(apiKey, "SIAI_COPILOT", decision.Owner == CommsOwner.Copilot ? "1" : "0").ConfigureAwait(false);
            if (decision.Trigger == "holding-point" && handover.TuneTowerAtHoldingPoint)
            {
                // Not while a transmission is on COM1 (rc.21, DO).
                await _transmitGate.RunAsync("tune-tower", () => TuneTowerAsync(apiKey, flight)).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                await _arbiter.EnqueueAsync(new SpeechRequest(
                    line.Trim(), SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(45), Tag: "sayintentions.comms")).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Comms hand-over {Trigger} failed", decision.Trigger);
        }
    }

    /// <summary>Tower on COM1: ATC's last hand-off when it named a Tower, else the airport's
    /// comms list (getWX). Nothing known = nothing tuned.</summary>
    private async Task TuneTowerAsync(string apiKey, FlightContext flight)
    {
        var assigned = _frequencyMonitor?.CurrentAssignment;
        if (assigned is not null && assigned.Station.Contains("tower", StringComparison.OrdinalIgnoreCase))
        {
            await SetFreqAsync(apiKey, (assigned.Khz / 1000.0).ToString("F3", CultureInfo.InvariantCulture)).ConfigureAwait(false);
            return;
        }

        await TryAutoTuneAsync(apiKey, flight, "TOWER").ConfigureAwait(false);
    }

    /// <summary>Resolves the departure runway threshold once per (airport, runway) — the FMS
    /// runway via the briefing procedure source when the Speech pillar has it, else
    /// flight.json's — through the same gateway/DFD tiers as the pushback advisor.</summary>
    private async Task PrimeDepartureRunwayAsync()
    {
        if (_runways is null || Interlocked.Exchange(ref _runwayLookupBusy, 1) == 1)
        {
            return;
        }

        try
        {
            FlightContext flight;
            lock (_gate)
            {
                flight = _flight;
            }

            string? icao = null, runway = null;
            if (_departureRunway?.Current() is { } live)
            {
                (icao, runway) = live;
            }
            else if (RunwayLocator.NormalizeIdent(flight.DepartureRunway) is { } ident)
            {
                icao = flight.Origin ?? flight.Airport;
                runway = ident;
            }

            if (string.IsNullOrWhiteSpace(icao) || string.IsNullOrWhiteSpace(runway))
            {
                return;
            }

            var key = RunwayLookupCache.Key(icao, runway, null);
            RunwayGeometry? geometry;
            lock (_gate)
            {
                if (_runwayCache.TryGet(key, DateTimeOffset.UtcNow, out geometry))
                {
                    _departureThreshold = geometry;
                    return;
                }
            }

            geometry = await _runways.FindAsync(icao, runway).ConfigureAwait(false);
            lock (_gate)
            {
                _runwayCache.Store(key, geometry, DateTimeOffset.UtcNow);
                _departureThreshold = geometry;
            }

            _logger.LogInformation(
                "Comms hand-over: departure runway {Icao} {Runway} threshold {Result}",
                icao, runway, geometry is null ? "unknown — no holding-point hand-over" : $"from {geometry.Source}");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Departure runway lookup for the comms hand-over failed");
        }
        finally
        {
            Interlocked.Exchange(ref _runwayLookupBusy, 0);
        }
    }

    /// <summary>Great-circle distance from the aircraft to the departure runway threshold,
    /// null while either is unknown. Called under the lock on the poll thread; a missing
    /// threshold is primed outside the lock by the caller (the cache keeps a miss from hitting
    /// the gateway every second).</summary>
    private double? DistanceToDepartureRunwayNm()
    {
        if (_phase is null || _handover.Phase != FlightPhase.TaxiOut || _departureThreshold is null)
        {
            return null;
        }

        var view = _phase.Snapshot();
        if (!view.IsLive || view.Data?.Position is not { } position)
        {
            return null;
        }

        // The runway as a strip, not its threshold (2026-10-25 EKCH 22R: holding short at
        // intersection A1, ~1 nm from the threshold, never tripped the 0.3 nm rule).
        return Core.Airports.RunwayGeometryDistance.DistanceToRunwayNm(_departureThreshold, position);
    }

    // ---- Legacy departure gate ----

    private async Task TakeCommsForDepartureAsync(FlightContext flight, SayIntentionsOptions options)
    {
        try
        {
            var apiKey = ResolveApiKey(flight, options);
            if (apiKey is null)
            {
                return;
            }

            await SetVarAsync(apiKey, "SIAI_COPILOT", "0").ConfigureAwait(false);
            await _transmitGate.RunAsync("departure-gate", async () =>
            {
                await TryAutoTuneAsync(apiKey, flight, "TOWER").ConfigureAwait(false);
                await _radioGate.WaitForClearAsync().ConfigureAwait(false);
                await SayAsAsync(apiKey, AtcRequestTemplate.Fill("Contact tower, {callsign}", Values(flight).Values)).ConfigureAwait(false);
            }).ConfigureAwait(false);
            _eventLog.Record("sayintentions.departureGate", new { });
            await _arbiter.EnqueueAsync(new SpeechRequest(
                "Comms are ours — call the takeoff request when ready.", SpeechPriority.Normal,
                Tag: "sayintentions")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Departure comms gate failed");
        }
    }

    private async Task TryAutoTuneAsync(string apiKey, FlightContext flight, string commType)
    {
        try
        {
            var airport = flight.Airport ?? flight.Origin;
            if (airport is null)
            {
                return;
            }

            using var response = await Http.GetAsync(
                $"{ApiBase}/getWX?api_key={Uri.EscapeDataString(apiKey)}&icao={Uri.EscapeDataString(airport)}&with_comms=1")
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            var freq = FindCommFrequency(doc.RootElement, commType);
            if (freq is not null)
            {
                await SetFreqAsync(apiKey, freq).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Auto-tune failed");
        }
    }

    private static async Task SetFreqAsync(string apiKey, string freq)
    {
        using var tune = await Http.GetAsync(
            $"{ApiBase}/setFreq?api_key={Uri.EscapeDataString(apiKey)}&freq={Uri.EscapeDataString(freq)}&com=1&mode=active")
            .ConfigureAwait(false);
    }

    private static string? FindCommFrequency(JsonElement root, string commType)
    {
        // comms[] can sit at root or one level deep.
        foreach (var element in EnumerateSelfAndChildren(root))
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in element.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty("type", out var type)
                        && entry.TryGetProperty("freq", out var freq)
                        && (type.GetString()?.Contains(commType, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        return freq.ValueKind == JsonValueKind.String
                            ? freq.GetString()
                            : freq.GetRawText();
                    }
                }
            }
        }

        return null;
    }

    private static IEnumerable<JsonElement> EnumerateSelfAndChildren(JsonElement root)
    {
        yield return root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in root.EnumerateObject())
            {
                yield return property.Value;
            }
        }
    }

    private async Task SayAsAsync(string apiKey, string message)
    {
        var truncated = message.Length > 255 ? message[..255] : message;
        using var response = await Http.GetAsync(
            $"{ApiBase}/sayAs?api_key={Uri.EscapeDataString(apiKey)}&channel=COM1&message={Uri.EscapeDataString(truncated)}")
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("sayAs failed: {Status}", (int)response.StatusCode);
        }

        // What ATC says next is its answer to this call (rc.21, DA).
        _atcRadio?.NoteOwnTransmission();
    }

    private async Task SetVarAsync(string apiKey, string name, string value)
    {
        if (name == "SIAI_COPILOT" && _options.CurrentValue.FoRadios.Enabled)
        {
            value = "0"; // the FO works the radios — the SI copilot never comes back on
        }

        using var response = await Http.GetAsync(
            $"{ApiBase}/setVar?api_key={Uri.EscapeDataString(apiKey)}&var={Uri.EscapeDataString(name)}&value={Uri.EscapeDataString(value)}&category=L")
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("setVar {Name} failed: {Status}", name, (int)response.StatusCode);
        }
    }

    private static async Task WithApiKey(
        FlightContext flight, SayIntentionsOptions options, Func<string, Task> action)
    {
        var key = ResolveApiKey(flight, options);
        if (key is not null)
        {
            await action(key).ConfigureAwait(false);
        }
    }

    private static string? ResolveApiKey(FlightContext flight, SayIntentionsOptions options)
        => options.ApiKeySource.Equals("manual", StringComparison.OrdinalIgnoreCase)
            ? (string.IsNullOrWhiteSpace(options.ManualApiKey) ? null : options.ManualApiKey)
            : flight.ApiKey;

    private static string PickTemplate(AtcRequestDefinition request, SayIntentionsOptions options)
        => options.Phraseology.Equals("faa", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(request.Faa)
            ? request.Faa
            : request.Icao;

    private static FlightContext ReadFlightJson(string path)
    {
        if (!File.Exists(path))
        {
            return FlightContext.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(FlightJsonFile.ReadAllText(path));
            var root = doc.RootElement.TryGetProperty("flight_details", out var details)
                ? details
                : doc.RootElement;
            var current = root.TryGetProperty("current_flight", out var cf) ? cf : default;

            string? Str(JsonElement e, string name)
                => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                    ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
                    : null;

            var callsign = Str(root, "callsign") ?? Str(root, "callsign_icao");
            var distance = double.TryParse(
                Str(root, "distance_to_runway"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var d) ? d : double.MaxValue;

            return new FlightContext(
                IsActive: callsign is not null,
                ApiKey: Str(root, "api_key"),
                Callsign: callsign,
                Gate: Str(current, "assigned_gate"),
                DepartureRunway: Str(current, "flight_plan_departing_runway"),
                Airport: Str(root, "current_airport"),
                Origin: Str(current, "flight_origin"),
                DistanceToRunway: distance)
            {
                Taxi = TaxiRouteReader.Read(current),
            };
        }
        catch (IOException)
        {
            return FlightContext.Empty; // mid-write — keep polling
        }
        catch (JsonException)
        {
            return FlightContext.Empty;
        }
    }

    private void LoadRequests()
    {
        // User tree, not the install dir (ADR-0007) — seeded from shipped defaults at startup.
        var path = Core.Configuration.UserConfigPaths.File("atc-requests.json");
        try
        {
            if (!File.Exists(path))
            {
                _configProblems?.ClearArea(Core.State.ConfigAreas.AtcRequests);
                return;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("requests", out var requests))
            {
                _requests = JsonSerializer.Deserialize<List<AtcRequestDefinition>>(
                    requests.GetRawText(), ChecklistDefinition.JsonOptions) ?? [];
            }

            _logger.LogInformation("Loaded {Count} SayIntentions ATC requests", _requests.Count);
            _configProblems?.ClearArea(Core.State.ConfigAreas.AtcRequests);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "atc-requests.json load failed");
            // Surface on the web UI too (issue #74) — this load runs once at Start, so a
            // malformed file otherwise means a whole session of silently missing phrases.
            _configProblems?.Report(Core.State.ConfigAreas.AtcRequests, path, ex.Message);
        }
    }
}
