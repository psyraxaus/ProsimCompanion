using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.VoiceReference;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Recognition;
using ProsimCompanion.Speech.SayIntentions;

namespace ProsimCompanion.Speech.Taxi;

/// <summary>The taxi network is wanted while the read-out is on (crossing or backtrack needs
/// it). Off: nothing asks the simulator.</summary>
public sealed class TaxiRouteReadoutNeed(IOptionsMonitor<SpeechOptions> options) : ITaxiNetworkNeed
{
    public bool IsNeeded => options.CurrentValue.TaxiRouteReadout;
}

/// <summary>
/// The First Officer reads out SayIntentions' taxi route (2026-12-13; option
/// <c>speech.taxiRouteReadout</c>, off by default). Three moments: one sentence at the end of
/// the departure briefing; once after a taxi clearance was read back - what comes after a
/// hold-short, a crossing ATC did not name, the length; and on request ("what's our taxi
/// route"). Never in the landing rollout: the route SayIntentions writes there is said only
/// after Ground's clearance or when asked. The two lines the FO starts himself go through
/// <see cref="FoLineGate"/>. With the option off this class hears nothing and says nothing.
/// </summary>
public sealed class TaxiRouteReadoutService : Core.Hosting.IStartupModule, IVoiceFeature, IBriefingEpilogue, IDisposable
{
    public const string Event = "taxi.route-readout";
    public const string Tag = "taxi.route-readout";

    /// <summary>A taxi clearance and a route change belong together within this time.</summary>
    public static readonly TimeSpan PairWindow = TimeSpan.FromSeconds(15);

    /// <summary>How long the line waits for the read-back to go out. The captain's own
    /// read-back (FO radios off) is not seen: the line then waits this long and for COM1.</summary>
    internal static readonly TimeSpan ReadbackWait = TimeSpan.FromSeconds(40);

    internal static readonly TimeSpan NoFoRadiosSettle = TimeSpan.FromSeconds(10);

    /// <summary>A line that could not be said within this time is not said.</summary>
    internal static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(60);

    internal static readonly TimeSpan RequestMaxHold = TimeSpan.FromSeconds(20);

    private static readonly string[] QueryPhrases =
        ["what's our taxi route", "what is our taxi route", "say the taxi route", "taxi route"];

    private static readonly string[] NormalizedPhrases = [.. QueryPhrases.Select(CommandMatcher.Normalize)];

    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly TaxiRouteStore _routes;
    private readonly TaxiRouteChecker _checker;
    private readonly ISpeechArbiter _arbiter;
    private readonly FoLineGate _gate;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<TaxiRouteReadoutService> _logger;
    private readonly SayIntentionsFrequencyMonitor? _monitor;
    private readonly FoRadiosService? _foRadios;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _state = new();

    // Guarded by _state.
    private (string Text, DateTimeOffset At, long Serial)? _taxiLine;
    private DateTimeOffset? _routeChangedAt;
    private long _serial;
    private long _readSerial;
    private long _readbackSentSerial;
    private TaskCompletionSource? _readback;

    public TaxiRouteReadoutService(
        IOptionsMonitor<SpeechOptions> options,
        TaxiRouteStore routes,
        TaxiRouteChecker checker,
        ISpeechArbiter arbiter,
        FoLineGate gate,
        JsonlEventLog eventLog,
        ILogger<TaxiRouteReadoutService> logger,
        SayIntentionsFrequencyMonitor? monitor = null,
        FoRadiosService? foRadios = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _routes = routes;
        _checker = checker;
        _arbiter = arbiter;
        _gate = gate;
        _eventLog = eventLog;
        _logger = logger;
        _monitor = monitor;
        _foRadios = foRadios;
    }

    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>The last clearance read-out, for the tests to await.</summary>
    internal Task LastReadout { get; private set; } = Task.CompletedTask;

    /// <summary>Roster declaration (see <see cref="VoiceFeatureDeclaration"/>): beside the
    /// minima query, after the briefings.</summary>
    public static VoiceFeatureDeclaration Declared { get; } = new()
    {
        Precedence = 172,
        Gate = VoiceFeatureGate.ByOption("speech.taxiRouteReadout", VoiceReferenceTextIds.OffSpeechFo),
        Description = new DescribedVoiceReference("taxiRoute", "voiceReference.group.taxiRoute.title", VoiceReferenceTab.FirstOfficer, VoiceSpeaker.FirstOfficer,
        [
            new(["what's our taxi route", "say the taxi route", "taxi route"],
                "voiceReference.group.taxiRoute.query", TaxiRouteLine.NoRoute),
        ]),
    };

    VoiceFeatureDeclaration IVoiceFeature.Declaration => Declared;

    public bool Enabled => _options.CurrentValue.TaxiRouteReadout;

    public IEnumerable<string> Phrases => QueryPhrases;

    public bool ValueParse => false;

    public void Start()
    {
        _routes.Changed += OnRouteChanged;
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved += OnAtcTransmission;
        }

        if (_foRadios is not null)
        {
            _foRadios.ReadbackTransmitted += OnReadbackTransmitted;
        }
    }

    public void Dispose()
    {
        _routes.Changed -= OnRouteChanged;
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved -= OnAtcTransmission;
        }

        if (_foRadios is not null)
        {
            _foRadios.ReadbackTransmitted -= OnReadbackTransmitted;
        }

        _stopping.Cancel();
        _stopping.Dispose();
    }

    /// <summary>True for an ATC line that gives a taxi route: "Taxi to holding point runway
    /// 34 via Charlie ...", "taxi via ...". Not "contact Ground", not a bare "hold position".</summary>
    public static bool IsTaxiClearance(string? atcText)
        => !string.IsNullOrWhiteSpace(atcText)
            && atcText.Contains("taxi", StringComparison.OrdinalIgnoreCase)
            && (atcText.Contains(" via ", StringComparison.OrdinalIgnoreCase)
                || atcText.Contains("taxi to", StringComparison.OrdinalIgnoreCase));

    // ---- on request ----

    /// <summary>A whole-utterance match only: "taxi route, flaps one" is not this.</summary>
    public bool TryHandle(string utterance)
    {
        if (!Enabled || !NormalizedPhrases.Contains(CommandMatcher.Normalize(utterance)))
        {
            return false;
        }

        _ = AnswerAsync();
        return true;
    }

    internal async Task AnswerAsync()
    {
        try
        {
            var trace = _checker.Trace();
            var text = TaxiRouteLine.OnRequest(trace);
            var result = await _gate.WaitAsync(RequestMaxHold, dropWhenCritical: true, _stopping.Token).ConfigureAwait(false);
            Record("request", trace, text, result.Clear ? "spoken" : "not-said", result, atc: null);
            if (result.Clear)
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
            _logger.LogWarning(ex, "Taxi route answer failed");
        }
    }

    // ---- the departure briefing ----

    public Task<IReadOnlyList<string>> LinesAsync(BriefingFacts facts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        try
        {
            // The departure briefing only, and only a route of the departure side: after a
            // flight the store can still hold the route to the gate.
            if (Enabled && facts.IsDeparture && !_routes.Current.IsArrival
                && _checker.Trace() is { } trace && TaxiRouteLine.Briefing(trace) is { } line)
            {
                Record("briefing", trace, line, "spoken", gate: null, atc: null);
                return Task.FromResult<IReadOnlyList<string>>([line]);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Taxi route briefing line failed");
        }

        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    // ---- after the taxi clearance ----

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission tx) => OnAtcLine(tx.Text);

    /// <summary>An ATC line on COM1. Internal for the tests (the monitor's event is its own).</summary>
    internal void OnAtcLine(string text)
    {
        if (!Enabled || !IsTaxiClearance(text))
        {
            return;
        }

        lock (_state)
        {
            _taxiLine = (text, Now(), ++_serial);
        }

        TryPair();
    }

    private void OnRouteChanged(TaxiRouteSnapshot snapshot)
    {
        if (!Enabled)
        {
            return;
        }

        lock (_state)
        {
            _routeChangedAt = snapshot.Route is null ? null : Now();
        }

        TryPair();
    }

    /// <summary>The FO's read-back of an ATC line went out. Internal for the tests.</summary>
    internal void OnReadbackTransmitted(string atcText)
    {
        lock (_state)
        {
            if (_taxiLine is { } line && line.Text == atcText)
            {
                _readbackSentSerial = line.Serial;
                _readback?.TrySetResult();
            }
        }
    }

    private void TryPair()
    {
        (string Text, DateTimeOffset At, long Serial) line;
        TaskCompletionSource readback;
        lock (_state)
        {
            if (_taxiLine is not { } taxi || _routeChangedAt is not { } changed
                || taxi.Serial == _readSerial || (taxi.At - changed).Duration() > PairWindow)
            {
                return;
            }

            _readSerial = taxi.Serial; // once for this clearance
            line = taxi;
            readback = _readback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_readbackSentSerial == taxi.Serial)
            {
                readback.TrySetResult(); // the read-back went out before the route changed
            }
        }

        LastReadout = ReadOutAsync(line.Text, readback.Task);
    }

    private async Task ReadOutAsync(string atcText, Task readback)
    {
        try
        {
            // After the read-back. With the FO on the radios its transmission is the signal;
            // without, a short settle, and the gate then waits for COM1 itself.
            var wait = _foRadios?.IsActive == true ? ReadbackWait : NoFoRadiosSettle;
            await Task.WhenAny(readback, Delay(wait, _stopping.Token)).ConfigureAwait(false);
            _stopping.Token.ThrowIfCancellationRequested();

            var result = await _gate.WaitAsync(MaxHold, dropWhenCritical: false, _stopping.Token).ConfigureAwait(false);
            var snapshot = _routes.Current;
            var trace = _checker.Trace(atcText);
            if (trace is null)
            {
                Record("clearance", null, "", "no-route", result, atcText);
                return;
            }

            var text = TaxiRouteLine.AfterClearance(trace, atcText, snapshot.LengthM > 0 ? snapshot.LengthM : trace.LengthM);
            if (text is null)
            {
                Record("clearance", trace, "", "nothing-to-add", result, atcText);
                return;
            }

            Record("clearance", trace, text, result.Clear ? "spoken" : "not-said", result, atcText);
            if (result.Clear)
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
            _logger.LogWarning(ex, "Taxi route read-out failed");
        }
    }

    private void Record(string trigger, TaxiRouteTrace? trace, string text, string outcome, FoLineGateResult? gate, string? atc)
    {
        _logger.LogInformation("Taxi route read-out ({Trigger}, {Outcome}): \"{Text}\"", trigger, outcome, text);
        _eventLog.Record(Event, new
        {
            trigger,
            outcome,
            text,
            route = trace?.Route.Text,
            onNetwork = trace?.OnNetwork ?? false,
            missing = trace?.Missing.ToArray() ?? [],
            atc,
            waitReason = gate?.Reason,
            waitedMs = (int)(gate?.Waited.TotalMilliseconds ?? 0),
        });
    }
}
