using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Hosting;

namespace ProsimCompanion.Core.Airports.Taxi;

/// <summary>SayIntentions' taxi route as it stands: the text in parts, its points, and what
/// came with it.</summary>
/// <param name="Route">The route; null when SayIntentions has none (or cleared it).</param>
/// <param name="Path">SayIntentions' <c>taxi_path</c>, every point.</param>
/// <param name="LengthM">The length of <paramref name="Path"/>.</param>
/// <param name="Gate">SayIntentions' <c>assigned_gate</c>.</param>
/// <param name="Phase">The flight phase when this route arrived.</param>
public sealed record TaxiRouteSnapshot(
    TaxiRoute? Route,
    IReadOnlyList<GeoPoint> Path,
    int LengthM,
    string? Gate,
    FlightPhase Phase,
    DateTimeOffset AtUtc)
{
    /// <summary>SayIntentions' <c>flight_plan_departing_runway</c>, on the departure side.</summary>
    public string? DepartureRunway { get; init; }

    public static TaxiRouteSnapshot None { get; } = new(null, [], 0, null, FlightPhase.Unknown, DateTimeOffset.MinValue);

    /// <summary>True when the route arrived on the arrival side of the flight.</summary>
    public bool IsArrival => Phase is FlightPhase.Descent or FlightPhase.Approach or FlightPhase.LandingRollout or FlightPhase.TaxiIn or FlightPhase.Shutdown;
}

/// <summary>
/// The current SayIntentions taxi route for every pillar (2026-12-13). The SayIntentions
/// service writes it when the route text or the point count changes - the same moments as
/// its <c>sayintentions.taxi-route</c> event; a route SayIntentions cleared (no points)
/// clears it here. Holding it costs nothing and asks nobody. Thread-safe;
/// <see cref="Changed"/> fires on the writer's thread.
/// </summary>
public sealed class TaxiRouteStore
{
    private TaxiRouteSnapshot _current = TaxiRouteSnapshot.None;

    public event Action<TaxiRouteSnapshot>? Changed;

    public TaxiRouteSnapshot Current => Volatile.Read(ref _current);

    public void Set(TaxiRouteSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // No points = SayIntentions cleared the route (01:26:38Z on 2026-12-12, at the
        // holding point): whatever text is left, there is no route.
        var stored = snapshot.Path.Count == 0 ? snapshot with { Route = null, LengthM = 0 } : snapshot;
        Volatile.Write(ref _current, stored);
        Changed?.Invoke(stored);
    }
}

/// <summary>
/// Checks each new SayIntentions route against the scenery (2026-12-13) and records
/// <c>taxi.route-check</c> - names found and missing, what the path borrowed, its length,
/// the runway crossings and backtracks, the target. It uses the taxi network only when the
/// catalogue already HAS it: it never asks the simulator, so with every option that loads
/// the network off there is no check and no event. Features that speak a route call
/// <see cref="Trace"/> themselves.
/// </summary>
public sealed class TaxiRouteChecker : IStartupModule, IDisposable
{
    private readonly TaxiRouteStore _routes;
    private readonly ITaxiNetworkCatalog _catalog;
    private readonly IDepartureAirportSource? _departure;
    private readonly OfpStore _ofp;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<TaxiRouteChecker> _logger;

    public TaxiRouteChecker(
        TaxiRouteStore routes, ITaxiNetworkCatalog catalog, OfpStore ofp, JsonlEventLog eventLog, ILogger<TaxiRouteChecker> logger,
        IDepartureAirportSource? departure = null)
    {
        _departure = departure;
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _routes = routes;
        _catalog = catalog;
        _ofp = ofp;
        _eventLog = eventLog;
        _logger = logger;
    }

    public void Start() => _routes.Changed += OnRouteChanged;

    public void Dispose() => _routes.Changed -= OnRouteChanged;

    /// <summary>The current route laid on the network the catalogue has for its airport (the
    /// origin before the flight, the destination after it); the text-only trace when the
    /// network is not loaded; null when there is no route. Never asks the simulator.</summary>
    /// <param name="atcText">The ATC clearance, so a runway is named as ATC named it.</param>
    public TaxiRouteTrace? Trace(string? atcText = null)
    {
        var snapshot = _routes.Current;
        return snapshot.Route is null ? null : Trace(snapshot, Network(snapshot), atcText);
    }

    /// <summary>Pure: one snapshot on one network (or none).</summary>
    public static TaxiRouteTrace Trace(TaxiRouteSnapshot snapshot, AirportTaxiNetwork? network, string? atcText = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Route);
        return TaxiRouteTracer.Trace(
            network,
            snapshot.Route,
            snapshot.Path.Count > 0 ? snapshot.Path[0] : null,
            snapshot.Path.Count > 0 ? snapshot.Path[^1] : null,
            snapshot.IsArrival,
            snapshot.Gate,
            atcText);
    }

    /// <summary>The payload of <c>taxi.route-check</c>. Public for the tests.</summary>
    public static object CheckEvent(TaxiRouteTrace trace, string source)
    {
        ArgumentNullException.ThrowIfNull(trace);
        return new
        {
            route = trace.Route.Text,
            found = trace.Found.ToArray(),
            missing = trace.Missing.ToArray(),
            borrowed = trace.Borrowed.Select(b => new { name = b.Name, lengthM = b.LengthM }).ToArray(),
            lengthM = trace.LengthM,
            crossings = trace.RunwayUses.Select(u => new
            {
                runway = u.Designator,
                route = u.RouteDesignator,
                kind = u.Kind == TaxiRunwayUseKind.Backtrack ? "backtrack" : "crossing",
                onRunwayM = u.OnRunwayM,
                why = u.Why,
            }).ToArray(),
            target = trace.Target.Kind switch
            {
                TaxiTargetKind.HoldingPoint => $"holding point {trace.Target.Text}",
                TaxiTargetKind.Gate => trace.Target.Text,
                _ => null,
            },
            vacated = trace.VacatedRunway,
            holdShortPoints = trace.HoldShortPoints.Count,
            source,
        };
    }

    private AirportTaxiNetwork? Network(TaxiRouteSnapshot snapshot)
    {
        var ofp = _ofp.Current;
        return _catalog.Cached(
            snapshot.IsArrival ? ofp?.DestinationIcao
            : _departure is null ? ofp?.OriginIcao
            : _departure.CurrentIcao);
    }

    private void OnRouteChanged(TaxiRouteSnapshot snapshot)
    {
        try
        {
            if (snapshot.Route is null || Network(snapshot) is not { } network)
            {
                return;
            }

            var trace = Trace(snapshot, network);
            _logger.LogInformation(
                "Taxi route check at {Icao}: {Found} of {Names} names found, {LengthM} m traced (SayIntentions {SiLengthM} m), {Runways} runway(s) inside the route",
                network.Icao, trace.Found.Count, trace.Found.Count + trace.Missing.Count, trace.LengthM, snapshot.LengthM, trace.RunwayUses.Count);
            _eventLog.Record("taxi.route-check", CheckEvent(trace, "sayintentions"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Taxi route check failed");
        }
    }
}
