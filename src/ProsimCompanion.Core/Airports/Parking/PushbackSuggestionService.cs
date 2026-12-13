using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Hosting;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Airports.Parking;

/// <summary>
/// Keeps <see cref="PushbackChoiceStore"/>'s suggestion current while the aircraft is at the
/// departure stand: finds the stand (GSX's loaded parking name when it has one, else the
/// stand nearest the aircraft within <see cref="StandRadiusM"/>), the departure runway (the
/// OFP's planned runway out) and asks <see cref="PushbackAdvisor"/> which push faces it.
/// Re-evaluated on OFP changes, GSX gate-context changes and every <see cref="TickInterval"/>
/// while at the gate — the pilot may be repositioned or the runway re-planned. Startup
/// module: construction wires the events; the host calls <see cref="Start"/>.
/// </summary>
public sealed class PushbackSuggestionService : IStartupModule, IDisposable
{
    /// <summary>How far the aircraft may be from a stand's position to count as parked on it
    /// (a heavy stand's own radius is ~35 m; the GSX detection threshold is 25 m).</summary>
    public const double StandRadiusM = 80;

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);

    private readonly PushbackChoiceStore _store;
    private readonly OfpStore _ofp;
    private readonly IFlightPhaseSource _flight;
    private readonly GsxDiagnosticsStore _gsx;
    private readonly IAirportParkingCatalog _parkings;
    private readonly RunwayLocator _runways;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<PushbackSuggestionService> _logger;
    private readonly IDepartureRunwaySource? _departureRunway;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _evaluating = new(1, 1);
    private IDisposable? _gsxSubscription;
    private string? _lastKey;
    private Task? _loop;

    /// <param name="departureRunway">The live departure runway (FMS tier from the Speech
    /// pillar); null falls back to the OFP's planned runway out.</param>
    public PushbackSuggestionService(
        PushbackChoiceStore store,
        OfpStore ofp,
        IFlightPhaseSource flight,
        GsxDiagnosticsStore gsx,
        IAirportParkingCatalog parkings,
        RunwayLocator runways,
        JsonlEventLog eventLog,
        ILogger<PushbackSuggestionService> logger,
        IDepartureRunwaySource? departureRunway = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(gsx);
        ArgumentNullException.ThrowIfNull(parkings);
        ArgumentNullException.ThrowIfNull(runways);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _ofp = ofp;
        _flight = flight;
        _gsx = gsx;
        _parkings = parkings;
        _runways = runways;
        _eventLog = eventLog;
        _logger = logger;
        _departureRunway = departureRunway;
    }

    public void Start()
    {
        _ofp.Changed += OnTrigger;
        _gsxSubscription = _gsx.Observe(_ => OnGsxTrigger());
        _loop = Task.Run(LoopAsync);
    }

    public void Dispose()
    {
        _ofp.Changed -= OnTrigger;
        _gsxSubscription?.Dispose();
        _stopping.Cancel();
        _stopping.Dispose();
        _evaluating.Dispose();
    }

    private void OnTrigger(object? sender, EventArgs e) => _ = EvaluateAsync();

    /// <summary>GSX store pushes arrive several times a second while a service runs (every
    /// seat write on the 2026-10-10 leg); each one used to re-resolve the departure runway and
    /// re-log the procedure source (issue #175). The stand or gate context cannot change that
    /// often — one evaluation per <see cref="GsxTriggerMinInterval"/> is plenty, and the 15 s
    /// tick catches anything that fell between.</summary>
    private static readonly TimeSpan GsxTriggerMinInterval = TimeSpan.FromSeconds(3);
    private long _lastGsxTriggerTicks;

    private void OnGsxTrigger()
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var last = Interlocked.Read(ref _lastGsxTriggerTicks);
        if (now - last < GsxTriggerMinInterval.Ticks)
        {
            return;
        }

        Interlocked.Exchange(ref _lastGsxTriggerTicks, now);
        _ = EvaluateAsync();
    }

    /// <summary>Pause after an iteration that threw before the loop waits for its next tick
    /// (issue #231) — long enough that a dead gateway is not hammered, short beside the tick.</summary>
    internal static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(5);

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TickInterval);
        await RunLoopAsync(timer.WaitForNextTickAsync, EvaluateAsync, FailureBackoff, _logger, _stopping.Token).ConfigureAwait(false);
    }

    /// <summary>The tick loop with its timer and its work injected (issue #231: the stored
    /// task caught only cancellation, so the first other exception — a disposed semaphore
    /// from a shutdown race, anything a future evaluation throws past its own catch —
    /// faulted it unobserved and the suggestion stopped for the rest of the session). An
    /// iteration that throws is logged at Warning and the loop goes on after
    /// <paramref name="backoff"/>; only cancellation (or the timer closing) ends it.
    /// Public so a test can drive it without a 15 s timer.</summary>
    public static async Task RunLoopAsync(
        Func<CancellationToken, ValueTask<bool>> waitForTick,
        Func<Task> iteration,
        TimeSpan backoff,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitForTick);
        ArgumentNullException.ThrowIfNull(iteration);
        ArgumentNullException.ThrowIfNull(logger);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await waitForTick(cancellationToken).ConfigureAwait(false))
                {
                    return; // the timer was disposed under the loop
                }

                await iteration().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return; // shutting down
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Pushback suggestion loop iteration failed — next try in {BackoffSeconds} s", backoff.TotalSeconds);
                try
                {
                    await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>One evaluation; public so the OFP page's "Suggest again" and tests can drive it.</summary>
    public async Task EvaluateAsync()
    {
        if (!await _evaluating.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await EvaluateCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pushback suggestion evaluation failed");
        }
        finally
        {
            _evaluating.Release();
        }
    }

    private async Task EvaluateCoreAsync()
    {
        var view = _flight.Snapshot();
        if (!view.Phase.IsAtGate() || !view.IsLive)
        {
            return;
        }

        var ofp = _ofp.Current;
        var origin = ofp?.OriginIcao?.Trim().ToUpperInvariant();
        var runwayIdent = RunwayLocator.NormalizeIdent(ofp?.PlannedRunwayOut);
        var runwaySource = runwayIdent is null ? null : "ofp";

        // The FMS knows better than the OFP once the crew has set the runway ATC gave them.
        if (_departureRunway?.Current() is { } live)
        {
            if (string.IsNullOrEmpty(origin) || string.Equals(origin, live.Airport, StringComparison.OrdinalIgnoreCase))
            {
                origin = live.Airport;
                runwayIdent = live.Runway;
                runwaySource = "fms";
            }
        }

        if (string.IsNullOrEmpty(origin))
        {
            return;
        }

        var catalogue = await _parkings.GetAsync(origin, cancellationToken: _stopping.Token).ConfigureAwait(false);
        if (catalogue is null)
        {
            return;
        }

        var choice = ResolveStand(catalogue, _gsx.Snapshot().GateContextKey, view.Data?.Position);
        if (choice is null)
        {
            return;
        }

        var stand = choice.Stand;

        // The aircraft must be AT that airport (EFRO 2026-12-13, 06:40:39Z, after the duty day:
        // the OFP and the FMS still described the leg just flown, GSX's "Terminal [1-9] | Gate 8"
        // matched EFHK's "Gate 8" by name, and EFHK's push options for runway 04R were suggested
        // about 700 km from EFHK). Which airport the aircraft is really at is not worked out
        // here: the next OFP brings it. Without a position, or a catalogue with no positions,
        // nothing can be measured and the evaluation goes on as before.
        if (view.Data?.Position is { } aircraft
            && DistanceToAirportKm(catalogue, aircraft) is { } distanceKm
            && distanceKm > OriginRadiusKm)
        {
            SkipNotAtOrigin(origin, stand.DisplayName, distanceKm);
            return;
        }

        _lastSkipped = null;

        var key = $"{origin}|{stand.Identity.DefaultDisplayName}|{runwayIdent}";
        if (key == _lastKey && _store.Snapshot().Suggestion is not null)
        {
            return;
        }

        var runway = await RunwayAsync(origin, runwayIdent).ConfigureAwait(false);

        var options = PushbackAdvisor.Options(stand, menuEntries: null);
        var suggestion = PushbackAdvisor.Suggest(options, stand.Pose?.Position, runway);
        var previous = _store.Snapshot();
        var changed = key != _lastKey || (suggestion is null) != (previous.Suggestion is null) || previous.Stand != stand.DisplayName;
        _lastKey = key;
        _store.SetSuggestion(suggestion, options, stand.DisplayName, runwayIdent);
        if (!changed)
        {
            return; // same stand, same runway, same (lack of) answer — nothing new to say
        }

        if (suggestion is not null)
        {
            _logger.LogInformation(
                "Pushback suggestion at {Icao} {Stand} for runway {Runway}: {Option} ({Confidence}) — {Reason}",
                origin, stand.DisplayName, runwayIdent ?? "?", suggestion.Option.Label, suggestion.Confidence, suggestion.Reason);
        }
        else
        {
            _logger.LogInformation(
                "No pushback suggestion at {Icao} {Stand}: runway {Runway} {RunwayKnown}, stand position {PosKnown}, {Options} option(s)",
                origin, stand.DisplayName, runwayIdent ?? "?", runway is null ? "unknown" : "known",
                stand.Pose is null ? "unknown" : "known", options.Count);
        }

        _eventLog.Record("pushback-suggestion", new
        {
            airport = origin,
            stand = stand.DisplayName,
            runway = runwayIdent,
            runwayFrom = runwaySource,
            runwayGeometrySource = runway?.Source,
            standFrom = choice.StandFrom,
            poseFrom = choice.PoseFrom,
            options = options.Select(o => new { o.Label, kind = o.Kind.ToString(), heading = o.FinalHeadingDeg, o.HeadingSource }).ToList(),
            suggestion = suggestion?.Option.Label,
            confidence = suggestion?.Confidence.ToString(),
            reason = suggestion?.Reason,
            bearingToRunway = suggestion?.BearingToRunwayDeg,
        });
    }

    /// <summary>How far the aircraft may be from the airport the suggestion is for. An airport
    /// is a few kilometres across (EFHK's stands lie within 3 km of each other); the nearest
    /// other airport with the same stand names is far outside this.</summary>
    public const double OriginRadiusKm = 10;

    /// <summary><c>reason</c> of the <c>pushback-suggestion-skipped</c> event.</summary>
    public const string SkippedNotAtOrigin = "aircraft-not-at-origin";

    private string? _lastSkipped;

    /// <summary>Kilometres from the aircraft to the airport of the catalogue: to its nearest
    /// parking with a known position (the catalogue carries no reference point). Null when no
    /// parking has a position. Public for tests.</summary>
    public static double? DistanceToAirportKm(AirportParkings catalogue, GeoPoint aircraft)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        double? best = null;
        foreach (var parking in catalogue.Parkings)
        {
            if (parking.Pose is not { } pose)
            {
                continue;
            }

            var km = GreatCircle.DistanceNm(aircraft, pose.Position) * 1.852;
            if (best is null || km < best)
            {
                best = km;
            }
        }

        return best;
    }

    /// <summary>No suggestion for an airport the aircraft is not at: a stored one goes (the
    /// pilot's own choice stays), and the log line and the event are written once per airport
    /// and stand, not on every 15 s tick.</summary>
    private void SkipNotAtOrigin(string origin, string stand, double distanceKm)
    {
        var previous = _store.Snapshot();
        if (previous.Suggestion is not null || previous.Stand is not null)
        {
            _store.SetSuggestion(null, [], null, null);
        }

        _lastKey = null;

        var skipped = $"{origin}|{stand}";
        if (skipped == _lastSkipped)
        {
            return;
        }

        _lastSkipped = skipped;
        var rounded = Math.Round(distanceKm);
        _logger.LogInformation(
            "Pushback suggestion skipped: aircraft is not at {Origin} ({Distance} km)", origin, rounded);
        _eventLog.Record("pushback-suggestion-skipped", new
        {
            origin,
            stand,
            distanceKm = rounded,
            reason = SkippedNotAtOrigin,
        });
    }

    private readonly RunwayLookupCache _runwayCache = new();

    /// <summary>Runway geometry, remembered per (airport, runway, OFP request) so neither the
    /// 15 s tick nor a GSX store push re-queries the gateway or the DFD for an answer it has —
    /// a miss included (issue #175: a null answer used to be retried on every evaluation,
    /// 1 435 gateway round-trips in one leg). A miss is asked again after
    /// <see cref="RunwayLookupCache.MissRetryAfter"/>.</summary>
    private async Task<RunwayGeometry?> RunwayAsync(string icao, string? runwayIdent)
    {
        if (runwayIdent is null)
        {
            return null;
        }

        var key = RunwayLookupCache.Key(icao, runwayIdent, _ofp.Current?.RequestId);
        var now = DateTimeOffset.UtcNow;
        if (_runwayCache.TryGet(key, now, out var cached))
        {
            return cached;
        }

        var geometry = await _runways.FindAsync(icao, runwayIdent, _stopping.Token).ConfigureAwait(false);
        _runwayCache.Store(key, geometry, DateTimeOffset.UtcNow);
        return geometry;
    }

    /// <summary><c>standFrom</c>: GSX's loaded parking name matched exactly.</summary>
    public const string StandFromGsxExact = "gsx-exact";

    /// <summary><c>standFrom</c>: GSX's loaded parking name, a stand its profile names and the
    /// scenery does not list.</summary>
    public const string StandFromGsxProfile = "gsx-profile";

    /// <summary><c>standFrom</c>: the stand nearest the aircraft.</summary>
    public const string StandFromPosition = "position";

    /// <summary><c>poseFrom</c>: the stand's own position.</summary>
    public const string PoseFromStand = "stand";

    /// <summary><c>poseFrom</c>: the nearest scenery parking's position, under GSX's name.</summary>
    public const string PoseFromNearest = "nearest";

    /// <summary>How <see cref="ParkingTokenResolver.Resolve"/> words the profile-only case
    /// (issue #156). Read here, never written: the resolver and its rule are unchanged.</summary>
    private const string ProfileOnlyCaveat = "known to the GSX profile only";

    /// <summary>The stand the suggestion is for, and where its name and its position came from.</summary>
    /// <param name="Stand">The stand; its <see cref="AirportParking.Pose"/> is the pose to use.</param>
    public sealed record StandChoice(AirportParking Stand, string StandFrom, string PoseFrom);

    /// <summary>GSX's loaded parking name first, else the nearest stand with a known position
    /// within <see cref="StandRadiusM"/> of the aircraft. Public for tests.</summary>
    public static AirportParking? FindStand(AirportParkings catalogue, string? gsxGateContextKey, GeoPoint? aircraft)
        => ResolveStand(catalogue, gsxGateContextKey, aircraft)?.Stand;

    /// <summary>
    /// <see cref="FindStand"/> with its sources. GSX's name counts when the resolver answers
    /// Exact — and when it answers Likely only because the GSX profile names a stand the
    /// scenery does not list (EGLL 545L, 2026-12-10: GSX said "Stand 545L", the resolver's
    /// issue #156 rule made that Likely, and the suggestion, the OFP hint and the log named the
    /// scenery's nearest parking, "Gate 545W", with that parking's geometry). Such a stand
    /// keeps GSX's name; without a position of its own it takes the nearest scenery parking's
    /// within <see cref="StandRadiusM"/>. Any other Likely, and Ambiguous, fall back to the
    /// position as before.
    /// </summary>
    public static StandChoice? ResolveStand(AirportParkings catalogue, string? gsxGateContextKey, GeoPoint? aircraft)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        var byName = string.IsNullOrWhiteSpace(gsxGateContextKey) ? null : ParkingTokenResolver.Resolve(catalogue, gsxGateContextKey);
        if (byName is { Confidence: ParkingMatchConfidence.Exact })
        {
            return new StandChoice(byName.Parking, StandFromGsxExact, PoseFromStand);
        }

        var nearest = Nearest(catalogue, aircraft);
        if (byName is { Confidence: ParkingMatchConfidence.Likely, Caveat: { } caveat }
            && caveat.StartsWith(ProfileOnlyCaveat, StringComparison.Ordinal))
        {
            return byName.Parking.Pose is not null || nearest?.Pose is null
                ? new StandChoice(byName.Parking, StandFromGsxProfile, PoseFromStand)
                : new StandChoice(byName.Parking with { Pose = nearest.Pose }, StandFromGsxProfile, PoseFromNearest);
        }

        return nearest is null ? null : new StandChoice(nearest, StandFromPosition, PoseFromStand);
    }

    private static AirportParking? Nearest(AirportParkings catalogue, GeoPoint? aircraft)
    {
        if (aircraft is null)
        {
            return null;
        }

        AirportParking? best = null;
        var bestM = double.MaxValue;
        foreach (var parking in catalogue.Parkings)
        {
            if (parking.Pose is not { } pose)
            {
                continue;
            }

            var distanceM = GreatCircle.DistanceNm(aircraft.Value, pose.Position) * 1852.0;
            if (distanceM < bestM)
            {
                bestM = distanceM;
                best = parking;
            }
        }

        return bestM <= StandRadiusM ? best : null;
    }
}
