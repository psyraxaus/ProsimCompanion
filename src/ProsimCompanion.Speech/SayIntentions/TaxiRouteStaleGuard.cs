using System.Globalization;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>Why a flight.json taxi reading is not used; <see cref="Reason"/> null = it is used.</summary>
/// <param name="Reason">One of the <see cref="TaxiRouteStaleGuard"/> reasons, or null.</param>
/// <param name="DistanceKm">The distance the reason measured, whole kilometres; null for a
/// reason that measures none.</param>
public sealed record TaxiRouteVerdict(string? Reason, double? DistanceKm)
{
    public static TaxiRouteVerdict Use { get; } = new(null, null);
}

/// <summary>
/// Tells a taxi reading left over from an earlier flight from one of this flight (EFHK
/// 2026-12-13, 04:05:56Z, 2 s after the session started, at Gate 24 with no plan filed in
/// SayIntentions: route "WM, WL, W, G, PG, RWY22L, ZG, VG, AC" to "Terminal 2 Gate 26" - the
/// EFHK ARRIVAL of an earlier flight - with a hold point at 40.50986 N, 22.97557 E, LGTS; the
/// right route "AC, VG, Z, ZT, RWY04R" came 16 s later). flight.json carries no flight id and
/// no time the app reads, so the aircraft's own position and the phase are the signal. Pure.
/// </summary>
public static class TaxiRouteStaleGuard
{
    /// <summary>How far a hold point or a route may be from the aircraft. An airport is a few
    /// kilometres across; a reading of another airport is hundreds away.</summary>
    public const double MaxDistanceKm = 20;

    /// <summary>The departure hold point is not at this airport, while the aircraft has still
    /// to depart.</summary>
    public const string ReasonHoldPointFar = "hold-point-far";

    /// <summary>Both ends of the route are away from the aircraft.</summary>
    public const string ReasonRouteFar = "route-far";

    /// <summary>A route to a gate, not to a runway, while the aircraft has not left the stand.</summary>
    public const string ReasonArrivalRouteBeforeTaxi = "arrival-route-before-taxi";

    /// <summary>
    /// The verdict for one reading. The hold point is the ORIGIN's
    /// (<c>flight_plan_origin_hold_point_*</c>): after the takeoff it is rightly far away, so
    /// it only speaks against a reading while the aircraft has still to depart (before
    /// TaxiOut, TaxiOut, and Unknown - the stale reading came at phase Unknown). Without an
    /// aircraft position only the gate rule can answer.
    /// </summary>
    public static TaxiRouteVerdict Judge(TaxiRouteReading reading, string? gate, FlightPhase phase, GeoPoint? aircraft)
    {
        ArgumentNullException.ThrowIfNull(reading);

        // No points is SayIntentions CLEARING the route, not a route of another flight: it
        // is always used, so the stored route goes (rc.19). Before this, a cleared route
        // whose text was left ("... to a gate", at the stand with a gate set), or one with a
        // hold point of another airport, was ignored and the store kept the old route. The
        // far hold point is still kept out of the hold-point event by HoldPointIsHere.
        if (IsEmpty(reading))
        {
            return TaxiRouteVerdict.Use;
        }

        var atStand = phase.IsBeforeTaxiOut() || phase == FlightPhase.Unknown;
        var departing = atStand || phase == FlightPhase.TaxiOut;

        if (aircraft is { } position)
        {
            if (departing && reading.HoldPoint is { } hold && DistanceKm(position, hold.Lat, hold.Lon) is var holdKm && holdKm > MaxDistanceKm)
            {
                return new TaxiRouteVerdict(ReasonHoldPointFar, Math.Round(holdKm));
            }

            if (reading.Path.Count > 0)
            {
                var firstKm = DistanceKm(position, reading.Path[0].Lat, reading.Path[0].Lon);
                var lastKm = DistanceKm(position, reading.Path[^1].Lat, reading.Path[^1].Lon);
                if (firstKm > MaxDistanceKm && lastKm > MaxDistanceKm)
                {
                    return new TaxiRouteVerdict(ReasonRouteFar, Math.Round(Math.Min(firstKm, lastKm)));
                }
            }
        }

        if (atStand
            && !string.IsNullOrWhiteSpace(gate)
            && TaxiRouteParser.Parse(reading.Route) is { TrailingRunway: null })
        {
            return new TaxiRouteVerdict(ReasonArrivalRouteBeforeTaxi, null);
        }

        return TaxiRouteVerdict.Use;
    }

    /// <summary>True for a reading with no route: no points. Text may be left - the route
    /// store has the same rule (01:26:38Z on 2026-12-12, at the holding point: SayIntentions
    /// cleared the points and left the text).</summary>
    public static bool IsEmpty(TaxiRouteReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        return reading.Path.Count == 0;
    }

    /// <summary>True when the hold point may be recorded: within <see cref="MaxDistanceKm"/>
    /// of the aircraft, or no aircraft position to measure from.</summary>
    public static bool HoldPointIsHere(TaxiHoldPoint? hold, GeoPoint? aircraft)
        => hold is not null && (aircraft is not { } position || DistanceKm(position, hold.Lat, hold.Lon) <= MaxDistanceKm);

    private static double DistanceKm(GeoPoint from, double lat, double lon)
        => GreatCircle.DistanceNm(from, new GeoPoint(lat, lon)) * 1.852;
}

/// <summary>The payload of one <c>sayintentions.taxi-route-ignored</c> event.</summary>
public sealed record TaxiRouteIgnored(string Reason, string? Route, string? Gate, double? DistanceKm, int Points, string Phase);

/// <summary>What one flight.json poll gives the recorder: a changed route, a changed hold
/// point, an ignored reading - each null when there is nothing new.</summary>
public sealed record TaxiRouteIntakeResult(TaxiRouteEvent? Route, TaxiHoldPoint? HoldPoint, TaxiRouteIgnored? Ignored)
{
    public static TaxiRouteIntakeResult Nothing { get; } = new(null, null, null);

    /// <summary>Set with <see cref="Route"/> when this change took a route away: the reading
    /// has no route and the one before it had one (rc.19).</summary>
    public TaxiRouteCleared? Cleared { get; init; }
}

/// <summary>The payload of one <c>sayintentions.taxi-route-cleared</c> event: the route that
/// was held until SayIntentions sent none.</summary>
public sealed record TaxiRouteCleared(string? PreviousRoute, int PreviousPoints, string? Gate, string Phase);

/// <summary>
/// The guard in front of the change detection (2026-12-14). An ignored reading never reaches
/// <see cref="TaxiRouteTracker"/>, so it is not the "last route": the same route arriving
/// later for real is still a change. It is reported once per distinct reading, not every
/// second. Not thread-safe: the poll timer is its one caller.
/// </summary>
public sealed class TaxiRouteIntake
{
    private readonly TaxiRouteTracker _tracker = new();
    private string? _lastIgnored;
    private string? _heldRoute;
    private int _heldPoints;
    private bool _holding;

    public TaxiRouteIntakeResult Observe(
        TaxiRouteReading reading, string? gate, string? departureRunway, FlightPhase phase, GeoPoint? aircraft)
    {
        ArgumentNullException.ThrowIfNull(reading);
        var verdict = TaxiRouteStaleGuard.Judge(reading, gate, phase, aircraft);
        if (verdict.Reason is { } reason)
        {
            var hold = reading.HoldPoint;
            var signature = string.Create(
                CultureInfo.InvariantCulture,
                $"{reason}|{reading.Route}|{reading.Path.Count}|{hold?.Lat:F5}|{hold?.Lon:F5}");
            if (signature == _lastIgnored)
            {
                return TaxiRouteIntakeResult.Nothing;
            }

            _lastIgnored = signature;
            return new TaxiRouteIntakeResult(null, null, new TaxiRouteIgnored(
                reason,
                reading.Route,
                string.IsNullOrWhiteSpace(gate) ? null : gate.Trim(),
                verdict.DistanceKm,
                reading.Path.Count,
                phase.ToString()));
        }

        _lastIgnored = null;
        var route = _tracker.RouteChange(reading, gate, departureRunway, phase.ToString());
        var holdPoint = TaxiRouteStaleGuard.HoldPointIsHere(reading.HoldPoint, aircraft) ? _tracker.HoldPointChange(reading) : null;

        // A change to "no route" after a route was held is a clear.
        TaxiRouteCleared? cleared = null;
        if (route is not null)
        {
            if (TaxiRouteStaleGuard.IsEmpty(reading))
            {
                if (_holding)
                {
                    cleared = new TaxiRouteCleared(
                        _heldRoute, _heldPoints, string.IsNullOrWhiteSpace(gate) ? null : gate.Trim(), phase.ToString());
                }

                _holding = false;
                _heldRoute = null;
                _heldPoints = 0;
            }
            else
            {
                _holding = true;
                _heldRoute = reading.Route;
                _heldPoints = reading.Path.Count;
            }
        }

        return route is null && holdPoint is null
            ? TaxiRouteIntakeResult.Nothing
            : new TaxiRouteIntakeResult(route, holdPoint, null) { Cleared = cleared };
    }
}
