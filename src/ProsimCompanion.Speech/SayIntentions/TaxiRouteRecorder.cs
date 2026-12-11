using System.Globalization;
using System.Text.Json;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>One point of SayIntentions' taxi path.</summary>
public sealed record TaxiPoint(double Lat, double Lon);

/// <summary>The departure hold point SayIntentions gives for the origin.</summary>
public sealed record TaxiHoldPoint(double Lat, double Lon, double? Heading);

/// <summary>The taxi fields of one flight.json read - these and nothing else.</summary>
/// <param name="Route">current_flight.taxi_route ("A, RWY28, A4, D"); null when absent or empty.</param>
/// <param name="Path">current_flight.taxi_path; empty when absent.</param>
/// <param name="HoldPoint">current_flight.flight_plan_origin_hold_point_*; null when absent.</param>
public sealed record TaxiRouteReading(string? Route, IReadOnlyList<TaxiPoint> Path, TaxiHoldPoint? HoldPoint)
{
    public static TaxiRouteReading None { get; } = new(null, [], null);
}

/// <summary>The payload of one <c>sayintentions.taxi-route</c> event.</summary>
public sealed record TaxiRouteEvent(
    string? Route,
    int Points,
    TaxiPoint? First,
    TaxiPoint? Last,
    int LengthM,
    string? Gate,
    string? Runway,
    string Phase,
    IReadOnlyList<TaxiPoint> Path);

/// <summary>
/// Reads SayIntentions' taxi route out of flight.json and decides when it is worth an event
/// (rc.16, 2026-12-12; for a later feature). <c>current_flight.taxi_route</c> is text and is
/// NOT in the SayIntentions documentation (seen after the LGTS arrival of 2026-12-11:
/// "A, RWY28, A4, D"); <c>current_flight.taxi_path</c> is an array of
/// <c>{"heading": n, "point": {"lat": n, "lon": n}}</c> on the live file (50 points about 28 m
/// apart that day) where the documentation shows <c>{"lat": n, "lon": n}</c> - both are read.
/// When SayIntentions fills the fields is unknown; that is what the event is for. Pure: no
/// file, no clock, and it never sees anything of flight.json but the fields named here.
/// </summary>
public static class TaxiRouteReader
{
    /// <summary>The most path points one event carries.</summary>
    public const int MaxEventPoints = 60;

    /// <summary>Reads the taxi fields from the <c>current_flight</c> object. Anything missing
    /// or malformed reads as absent; it never throws.</summary>
    public static TaxiRouteReading Read(JsonElement currentFlight)
    {
        if (currentFlight.ValueKind != JsonValueKind.Object)
        {
            return TaxiRouteReading.None;
        }

        string? route = null;
        if (currentFlight.TryGetProperty("taxi_route", out var routeElement)
            && routeElement.ValueKind == JsonValueKind.String
            && routeElement.GetString() is { } text
            && !string.IsNullOrWhiteSpace(text))
        {
            route = text.Trim();
        }

        var path = new List<TaxiPoint>();
        if (currentFlight.TryGetProperty("taxi_path", out var pathElement) && pathElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in pathElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var holder = entry.TryGetProperty("point", out var point) && point.ValueKind == JsonValueKind.Object ? point : entry;
                if (Number(holder, "lat") is { } lat && Number(holder, "lon") is { } lon && Plausible(lat, lon))
                {
                    path.Add(new TaxiPoint(lat, lon));
                }
            }
        }

        TaxiHoldPoint? hold = null;
        if (Number(currentFlight, "flight_plan_origin_hold_point_lat") is { } holdLat
            && Number(currentFlight, "flight_plan_origin_hold_point_lon") is { } holdLon
            && Plausible(holdLat, holdLon))
        {
            hold = new TaxiHoldPoint(holdLat, holdLon, Number(currentFlight, "flight_plan_origin_hold_point_heading"));
        }

        return new TaxiRouteReading(route, path, hold);
    }

    /// <summary>The event for a reading: counts, ends, length and at most
    /// <see cref="MaxEventPoints"/> points (evenly thinned, first and last kept), 5 decimals.</summary>
    public static TaxiRouteEvent ToEvent(TaxiRouteReading reading, string? gate, string? departureRunway, string phase)
    {
        ArgumentNullException.ThrowIfNull(reading);
        var path = reading.Path;
        double length = 0;
        for (var i = 1; i < path.Count; i++)
        {
            length += DistanceM(path[i - 1], path[i]);
        }

        return new TaxiRouteEvent(
            reading.Route,
            path.Count,
            path.Count > 0 ? Rounded(path[0]) : null,
            path.Count > 0 ? Rounded(path[^1]) : null,
            (int)Math.Round(length),
            string.IsNullOrWhiteSpace(gate) ? null : gate.Trim(),
            string.IsNullOrWhiteSpace(departureRunway) ? null : departureRunway.Trim(),
            phase,
            Thin(path));
    }

    private static List<TaxiPoint> Thin(IReadOnlyList<TaxiPoint> path)
    {
        if (path.Count <= MaxEventPoints)
        {
            return [.. path.Select(Rounded)];
        }

        var thinned = new List<TaxiPoint>(MaxEventPoints);
        for (var i = 0; i < MaxEventPoints; i++)
        {
            var index = (int)Math.Round(i * (path.Count - 1) / (double)(MaxEventPoints - 1));
            thinned.Add(Rounded(path[index]));
        }

        return thinned;
    }

    private static TaxiPoint Rounded(TaxiPoint p) => new(Math.Round(p.Lat, 5), Math.Round(p.Lon, 5));

    private static bool Plausible(double lat, double lon)
        => double.IsFinite(lat) && double.IsFinite(lon) && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && !(lat == 0 && lon == 0);

    private static double? Number(JsonElement holder, string name)
    {
        if (holder.ValueKind != JsonValueKind.Object || !holder.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var number) => number,
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    private static double DistanceM(TaxiPoint a, TaxiPoint b)
    {
        const double EarthRadiusM = 6_371_000;
        var lat1 = a.Lat * Math.PI / 180;
        var lat2 = b.Lat * Math.PI / 180;
        var dLat = lat2 - lat1;
        var dLon = (b.Lon - a.Lon) * Math.PI / 180;
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusM * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}

/// <summary>
/// Change detection for the 1 Hz flight.json poll: an event only when the route text or the
/// number of path points changes - never every second - and an empty or cleared route once
/// (route null). The hold point likewise, once per change, only when present. Not thread-safe:
/// the poll timer is its one caller.
/// </summary>
public sealed class TaxiRouteTracker
{
    private bool _seen;
    private string? _route;
    private int _points;
    private TaxiHoldPoint? _hold;

    /// <summary>The event to record for this reading, or null when nothing changed.</summary>
    public TaxiRouteEvent? RouteChange(TaxiRouteReading reading, string? gate, string? departureRunway, string phase)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (_seen && string.Equals(_route, reading.Route, StringComparison.Ordinal) && _points == reading.Path.Count)
        {
            return null;
        }

        _seen = true;
        _route = reading.Route;
        _points = reading.Path.Count;
        return TaxiRouteReader.ToEvent(reading, gate, departureRunway, phase);
    }

    /// <summary>The hold point to record, or null when it is absent or unchanged.</summary>
    public TaxiHoldPoint? HoldPointChange(TaxiRouteReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (reading.HoldPoint is not { } hold)
        {
            return null;
        }

        var rounded = new TaxiHoldPoint(Math.Round(hold.Lat, 5), Math.Round(hold.Lon, 5), hold.Heading is { } h ? Math.Round(h, 1) : null);
        if (rounded == _hold)
        {
            return null;
        }

        _hold = rounded;
        return rounded;
    }
}
