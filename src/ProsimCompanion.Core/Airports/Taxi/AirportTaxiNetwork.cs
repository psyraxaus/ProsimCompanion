using System.Globalization;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Core.Airports.Taxi;

/// <summary>One RUNWAY row of the simulator's facility data, as plain numbers. The position is
/// the runway CENTRE, the heading degrees true, the length includes displaced thresholds.
/// Number 1-36, 37-44 = N, NE, E ... NW; designator 0 none, 1 L, 2 R, 3 C, 4 water, 5 A, 6 B.</summary>
public sealed record TaxiRunwayRow(
    double CentreLatitudeDeg,
    double CentreLongitudeDeg,
    double HeadingTrueDeg,
    double LengthM,
    double WidthM,
    int PrimaryNumber,
    int PrimaryDesignator,
    int SecondaryNumber,
    int SecondaryDesignator,
    double PrimaryDisplacedM,
    double SecondaryDisplacedM);

/// <summary>One TAXI_POINT row: type (1 normal, 5 hold short) and metres east (BIAS_X) /
/// north (BIAS_Z) of the airport reference point.</summary>
public readonly record struct TaxiPointRow(int Type, double BiasXM, double BiasZM);

/// <summary>One TAXI_PATH row. START and END are 0-based indexes into the point list (END of a
/// type 3 path is a parking index); NAME_INDEX is a 0-based index into the name list.</summary>
public readonly record struct TaxiPathRow(int Type, int RunwayNumber, int RunwayDesignator, int Start, int End, int NameIndex);

/// <summary>The facility lists of one airport as they arrived. A list that is null was
/// refused by the running simulator (or failed): the others still build a network.</summary>
public sealed record TaxiNetworkRows(
    GeoPoint? Reference,
    IReadOnlyList<TaxiRunwayRow>? Runways,
    IReadOnlyList<TaxiPointRow>? Points,
    IReadOnlyList<TaxiPathRow>? Paths,
    IReadOnlyList<string>? Names);

public enum TaxiEdgeKind
{
    Taxiway,
    Runway,
}

/// <summary>A taxi point. <see cref="Index"/> is the simulator's 0-based list index.</summary>
public sealed record TaxiNode(int Index, GeoPoint Position, bool IsHoldShort);

/// <summary>A piece of taxiway or runway between two nodes. <see cref="Name"/> is the taxiway
/// name ("" when the scenery gives none); <see cref="Runway"/> is one end's designator on a
/// runway edge ("28"), null on a taxiway.</summary>
public sealed record TaxiEdge(int A, int B, TaxiEdgeKind Kind, string Name, string? Runway, double LengthM)
{
    public int Other(int node) => node == A ? B : A;
}

/// <summary>One end of a runway: its designator, where its pavement starts and how far the
/// landing threshold is displaced from there.</summary>
public sealed record TaxiRunwayEnd(string Designator, GeoPoint Position, double DisplacedThresholdM);

/// <summary>A runway with both ends. "28" and "10" name the same runway.</summary>
public sealed record TaxiRunway(TaxiRunwayEnd Primary, TaxiRunwayEnd Secondary, double LengthM, double WidthM, double HeadingTrueDeg)
{
    /// <summary>True when the designator names either end ("RW22L", "22l" and "4R" are read).</summary>
    public bool Has(string? designator)
        => RunwayLocator.NormalizeIdent(designator) is { } id
            && (string.Equals(id, Primary.Designator, StringComparison.Ordinal) || string.Equals(id, Secondary.Designator, StringComparison.Ordinal));
}

/// <summary>
/// The taxiways and runways of one airport as the simulator's scenery has them (2026-12-13;
/// data spike of 2026-12-12 on MSFS 2024 SunRise 12.2 with EFHK, LGTS and EGLL). Pure data:
/// built once from the facility rows, never changed after.
/// <para>
/// What the simulator showed, and the SDK page does not say (keep these, they were found on
/// the rig): list items are 0-based; MSFS 2024 sceneries store nearly every taxiway as path
/// type 4 (PATH) and not type 1 (TAXI) - EFHK has 2394 PATH and 1 TAXI, LGTS 581 TAXI and no
/// PATH - so both are taxiways; RUNWAY_NUMBER / RUNWAY_DESIGNATOR hold rubbish on every type
/// but 2 (RUNWAY); a hold-short point is TAXI_POINT type 5 only; name index 0 is the empty
/// name; BIAS_X is metres east and BIAS_Z metres north of the airport reference; the primary
/// runway end lies half a LENGTH behind the centre along HEADING.
/// </para>
/// </summary>
public sealed class AirportTaxiNetwork
{
    /// <summary>TAXI_PATH types.</summary>
    public const int PathTypeTaxi = 1;
    public const int PathTypeRunway = 2;
    public const int PathTypePath = 4;
    public const int PathTypeClosed = 5;

    /// <summary>TAXI_POINT type of a hold-short point (HOLD_SHORT_NO_DRAW).</summary>
    public const int PointTypeHoldShort = 5;

    private static readonly string[] Designators = ["", "L", "R", "C", "W", "A", "B"];
    private static readonly string[] Compass = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];

    private readonly IReadOnlyList<TaxiEdge>[] _adjacent;

    private AirportTaxiNetwork(
        string icao,
        IReadOnlyList<TaxiNode> nodes,
        IReadOnlyList<TaxiEdge> edges,
        IReadOnlyList<TaxiRunway> runways,
        int pathRows,
        int nameRows)
    {
        Icao = icao;
        Nodes = nodes;
        Edges = edges;
        Runways = runways;
        PathRows = pathRows;
        NameRows = nameRows;

        var adjacent = new List<TaxiEdge>[nodes.Count];
        for (var i = 0; i < adjacent.Length; i++)
        {
            adjacent[i] = [];
        }

        foreach (var edge in edges)
        {
            adjacent[edge.A].Add(edge);
            adjacent[edge.B].Add(edge);
        }

        _adjacent = adjacent;
        TaxiwayNames = edges
            .Where(e => e.Kind == TaxiEdgeKind.Taxiway && e.Name.Length > 0)
            .Select(e => e.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    public string Icao { get; }

    /// <summary>Every taxi point; the position in the list is the simulator's index.</summary>
    public IReadOnlyList<TaxiNode> Nodes { get; }

    /// <summary>Taxiway and runway edges only: parking lead-ins, vehicle roads, painted lines
    /// and closed paths are left out.</summary>
    public IReadOnlyList<TaxiEdge> Edges { get; }

    public IReadOnlyList<TaxiRunway> Runways { get; }

    /// <summary>The names the scenery gives its taxiways, upper case.</summary>
    public IReadOnlySet<string> TaxiwayNames { get; }

    /// <summary>TAXI_PATH rows received, of every type (for the load event).</summary>
    public int PathRows { get; }

    /// <summary>TAXI_NAME rows received, the empty name included (for the load event).</summary>
    public int NameRows { get; }

    public int HoldShortCount => Nodes.Count(n => n.IsHoldShort);

    /// <summary>The edges that meet at a node.</summary>
    public IReadOnlyList<TaxiEdge> EdgesAt(int node) => node >= 0 && node < _adjacent.Length ? _adjacent[node] : [];

    /// <summary>The runway an end designator belongs to, or null.</summary>
    public TaxiRunway? RunwayOf(string? designator) => Runways.FirstOrDefault(r => r.Has(designator));

    /// <summary>Builds the network from the rows. Never throws: a missing list leaves its
    /// part empty, a path with an index outside the point list is skipped.</summary>
    public static AirportTaxiNetwork Build(string icao, TaxiNetworkRows rows)
    {
        ArgumentNullException.ThrowIfNull(icao);
        ArgumentNullException.ThrowIfNull(rows);

        var nodes = new List<TaxiNode>();
        if (rows.Reference is { } reference && rows.Points is { } points)
        {
            for (var i = 0; i < points.Count; i++)
            {
                var point = points[i];
                nodes.Add(new TaxiNode(i, TaxiGeo.Offset(reference, point.BiasXM, point.BiasZM), point.Type == PointTypeHoldShort));
            }
        }

        var names = rows.Names ?? [];
        var edges = new List<TaxiEdge>();
        foreach (var path in rows.Paths ?? [])
        {
            // Type 1 (TAXI) and type 4 (PATH) are both taxiways; type 3 (PARKING) ends at a
            // parking index, not a point; closed paths, vehicle roads and painted lines are
            // not for aircraft.
            var kind = path.Type switch
            {
                PathTypeTaxi or PathTypePath => TaxiEdgeKind.Taxiway,
                PathTypeRunway => TaxiEdgeKind.Runway,
                _ => (TaxiEdgeKind?)null,
            };
            if (kind is null || path.Start == path.End
                || path.Start < 0 || path.Start >= nodes.Count
                || path.End < 0 || path.End >= nodes.Count)
            {
                continue;
            }

            var name = path.NameIndex >= 0 && path.NameIndex < names.Count ? NormalizeName(names[path.NameIndex]) : "";
            var runway = kind == TaxiEdgeKind.Runway && RunwayDesignator(path.RunwayNumber, path.RunwayDesignator) is { Length: > 0 } designator
                ? designator
                : null;
            edges.Add(new TaxiEdge(
                path.Start,
                path.End,
                kind.Value,
                kind == TaxiEdgeKind.Runway ? "" : name,
                runway,
                TaxiGeo.DistanceM(nodes[path.Start].Position, nodes[path.End].Position)));
        }

        var runways = new List<TaxiRunway>();
        foreach (var row in rows.Runways ?? [])
        {
            if (GeoPoint.FromRaw(row.CentreLatitudeDeg, row.CentreLongitudeDeg) is not { } centre || row.LengthM <= 0)
            {
                continue;
            }

            // The primary end is the one the HEADING leaves from: half a length BEHIND the
            // centre (correct on all seven runways of the 2026-12-12 spike).
            var half = row.LengthM / 2.0;
            var heading = row.HeadingTrueDeg * Math.PI / 180.0;
            var primary = TaxiGeo.Offset(centre, -Math.Sin(heading) * half, -Math.Cos(heading) * half);
            var secondary = TaxiGeo.Offset(centre, Math.Sin(heading) * half, Math.Cos(heading) * half);
            runways.Add(new TaxiRunway(
                new TaxiRunwayEnd(RunwayDesignator(row.PrimaryNumber, row.PrimaryDesignator), primary, Math.Max(0, row.PrimaryDisplacedM)),
                new TaxiRunwayEnd(RunwayDesignator(row.SecondaryNumber, row.SecondaryDesignator), secondary, Math.Max(0, row.SecondaryDisplacedM)),
                row.LengthM,
                row.WidthM,
                row.HeadingTrueDeg));
        }

        return new AirportTaxiNetwork(
            icao.Trim().ToUpperInvariant(),
            nodes,
            edges,
            runways,
            rows.Paths?.Count ?? 0,
            rows.Names?.Count ?? 0);
    }

    /// <summary>"04L" from number 4 and designator 1; "" for a number that is no runway.</summary>
    public static string RunwayDesignator(int number, int designator)
    {
        var text = number switch
        {
            >= 1 and <= 36 => number.ToString("00", CultureInfo.InvariantCulture),
            >= 37 and <= 44 => Compass[number - 37],
            _ => "",
        };
        return text.Length == 0 ? "" : text + (designator is >= 0 and < 7 ? Designators[designator] : "");
    }

    /// <summary>A taxiway name as it is compared: trimmed, upper case, single spaces.</summary>
    public static string NormalizeName(string? name)
        => string.Join(' ', (name ?? "").Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Flat-earth geometry, good inside one airport.</summary>
public static class TaxiGeo
{
    private const double EarthRadiusM = 6_371_000;
    private const double MetresPerDegreeLat = 111_320.0;

    /// <summary>Metres east / north of a reference point. The same rule as the parking
    /// reader's <c>AirportFacilityService.Offset</c> (BIAS_X east, BIAS_Z north, the sign
    /// convention checked against GSX stand positions); it is here too because Core cannot
    /// see the Sim project.</summary>
    public static GeoPoint Offset(GeoPoint origin, double eastM, double northM)
    {
        var lat = origin.LatitudeDeg + (northM / MetresPerDegreeLat);
        var metresPerDegreeLon = MetresPerDegreeLat * Math.Cos(origin.LatitudeDeg * Math.PI / 180.0);
        var lon = metresPerDegreeLon < 1 ? origin.LongitudeDeg : origin.LongitudeDeg + (eastM / metresPerDegreeLon);
        return new GeoPoint(lat, lon);
    }

    public static double DistanceM(GeoPoint a, GeoPoint b)
    {
        var x = Radians(b.LongitudeDeg - a.LongitudeDeg) * Math.Cos(Radians((a.LatitudeDeg + b.LatitudeDeg) / 2));
        var y = Radians(b.LatitudeDeg - a.LatitudeDeg);
        return Math.Sqrt((x * x) + (y * y)) * EarthRadiusM;
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180.0;
}
