using System.Globalization;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Core.Airports.Taxi;

public enum TaxiRunwayUseKind
{
    /// <summary>The route goes across the runway.</summary>
    Crossing,

    /// <summary>The route goes along the runway for <see cref="TaxiRouteTracer.BacktrackM"/> or more.</summary>
    Backtrack,
}

/// <summary>A runway inside the route (not the one vacated, not the one the route ends at).</summary>
/// <param name="Designator">The designator to say: ATC's when the clearance names an end of
/// this runway, else the route's.</param>
/// <param name="RouteDesignator">The designator as SayIntentions' route has it.</param>
/// <param name="OnRunwayM">Metres of the traced path that lie on this runway.</param>
/// <param name="OnPath">False when the traced path does not touch the runway at all (no
/// network, or the scenery differs): the kind is then the default, a crossing.</param>
/// <param name="Why">Why it is a crossing or a backtrack, with the number.</param>
public sealed record TaxiRunwayUse(string Designator, string RouteDesignator, TaxiRunwayUseKind Kind, int OnRunwayM, bool OnPath, string Why);

/// <summary>A taxiway the path had to use that the route does not name.</summary>
public sealed record TaxiBorrowedSegment(string Name, int LengthM);

/// <summary>One stretch of the traced path with the same label ("A", "(unnamed)", "RWY 10/28").</summary>
public sealed record TaxiRouteLeg(string Label, int LengthM);

public enum TaxiTargetKind
{
    None,
    HoldingPoint,
    Gate,
}

/// <summary>Where the route ends: the holding point of a runway (<see cref="Text"/> is the
/// designator to say) or a gate (<see cref="Text"/> is SayIntentions' <c>assigned_gate</c>).</summary>
public sealed record TaxiTarget(TaxiTargetKind Kind, string Text)
{
    public static TaxiTarget None { get; } = new(TaxiTargetKind.None, "");
}

/// <summary>A taxi route laid on the scenery's taxi network.</summary>
/// <param name="OnNetwork">False when there was no network or no path: only what the route
/// text itself says is filled (crossings from its runway parts, the target), lengths are 0.</param>
/// <param name="Found">Route names the scenery has, in route order.</param>
/// <param name="Missing">Route names the scenery does not have (EFHK "PG" on 2026-12-12).</param>
/// <param name="UnnamedM">Metres of the path on taxiways without a name.</param>
/// <param name="VacatedRunway">On arrival, the runway the route starts on (designator to say).</param>
/// <param name="HoldShortPoints">The hold-short points the path passes, in order.</param>
public sealed record TaxiRouteTrace(
    TaxiRoute Route,
    bool OnNetwork,
    IReadOnlyList<string> Found,
    IReadOnlyList<string> Missing,
    IReadOnlyList<TaxiBorrowedSegment> Borrowed,
    int UnnamedM,
    int LengthM,
    IReadOnlyList<TaxiRunwayUse> RunwayUses,
    string? VacatedRunway,
    TaxiTarget Target,
    IReadOnlyList<GeoPoint> HoldShortPoints,
    IReadOnlyList<TaxiRouteLeg> Legs)
{
    public IEnumerable<TaxiRunwayUse> Crossings => RunwayUses.Where(u => u.Kind == TaxiRunwayUseKind.Crossing);

    public IEnumerable<TaxiRunwayUse> Backtracks => RunwayUses.Where(u => u.Kind == TaxiRunwayUseKind.Backtrack);
}

/// <summary>
/// Lays a taxi route on the taxi network (2026-12-13; a port of <c>search()</c> in
/// tools/TaxiProbe/analyze.mjs of the 2026-12-12 data spike, which traced four real clearances
/// with it). The path is the cheapest one from the start to the end that uses the named
/// taxiways in the named order: a taxiway without a name costs 3 times its length (a
/// connector), a runway 5 times, a taxiway with another name 25 times - so the search always
/// answers and says what it had to borrow. One change from the spike: a runway the route
/// itself names costs 1.5 times, so that a route that taxis ALONG a runway (a backtrack) is
/// not pushed off it. Pure: no clock, no file, never throws for bad input.
/// </summary>
public static class TaxiRouteTracer
{
    /// <summary>On a runway for less than this: a crossing. A runway is 45 to 60 m wide and a
    /// crossing at an angle with its fillets stays well under 150 m.</summary>
    public const double BacktrackM = 150;

    private const double ConnectorCost = 3;
    private const double RunwayCost = 5;
    private const double NamedRunwayCost = 1.5;
    private const double ForeignCost = 25;

    /// <param name="network">The airport's network; null gives the text-only trace.</param>
    /// <param name="start">The aircraft, or the first point of SayIntentions' path.</param>
    /// <param name="end">The last point of SayIntentions' path.</param>
    /// <param name="arrival">True on the arrival side: a leading runway part is the runway
    /// being vacated, and the route ends at the gate.</param>
    /// <param name="gate">SayIntentions' <c>assigned_gate</c>, for the target on arrival.</param>
    /// <param name="atcText">The ATC clearance, when there is one: a runway it names is said
    /// with ATC's designator (see <see cref="TaxiRunwayNames.SpokenDesignator"/>).</param>
    public static TaxiRouteTrace Trace(
        AirportTaxiNetwork? network,
        TaxiRoute route,
        GeoPoint? start,
        GeoPoint? end,
        bool arrival,
        string? gate = null,
        string? atcText = null)
    {
        ArgumentNullException.ThrowIfNull(route);

        var vacated = arrival ? route.LeadingRunway : null;
        var trailing = route.TrailingRunway;
        var target = !arrival && trailing is not null
            ? new TaxiTarget(TaxiTargetKind.HoldingPoint, TaxiRunwayNames.SpokenDesignator(trailing, atcText, network))
            : !string.IsNullOrWhiteSpace(gate)
                ? new TaxiTarget(TaxiTargetKind.Gate, gate.Trim())
                : TaxiTarget.None;

        // The runways inside the route: every runway part but the one vacated and the one
        // the route ends at.
        var inner = new List<string>();
        for (var i = 0; i < route.Tokens.Count; i++)
        {
            var token = route.Tokens[i];
            if (token.Kind != TaxiRouteTokenKind.Runway
                || (i == 0 && vacated is not null)
                || (i == route.Tokens.Count - 1 && target.Kind == TaxiTargetKind.HoldingPoint))
            {
                continue;
            }

            inner.Add(token.Text);
        }

        var taxiways = route.Taxiways;
        var found = network is null ? [] : taxiways.Where(network.TaxiwayNames.Contains).ToList();
        var missing = network is null ? [] : taxiways.Where(n => !network.TaxiwayNames.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
        var spokenVacated = vacated is null ? null : TaxiRunwayNames.SpokenDesignator(vacated, atcText, network);

        var path = network is not null && start is { } from && end is { } to
            ? Search(network, route, found, vacated, from, to)
            : null;
        if (network is null || path is null)
        {
            return new TaxiRouteTrace(
                route,
                OnNetwork: false,
                found,
                missing,
                Borrowed: [],
                UnnamedM: 0,
                LengthM: 0,
                [.. inner.Select(r => new TaxiRunwayUse(
                    TaxiRunwayNames.SpokenDesignator(r, atcText, network), r, TaxiRunwayUseKind.Crossing, 0, OnPath: false,
                    "no traced path: a runway inside the route is taken as a crossing"))],
                spokenVacated,
                target,
                HoldShortPoints: [],
                Legs: []);
        }

        var uses = new List<TaxiRunwayUse>();
        foreach (var designator in inner)
        {
            var runway = network.RunwayOf(designator);
            var onRunway = runway is null ? 0 : path.Steps.Where(s => s.Edge.Kind == TaxiEdgeKind.Runway && ReferenceEquals(network.RunwayOf(s.Edge.Runway), runway)).Sum(s => s.Edge.LengthM);
            var touches = runway is not null && path.Nodes.Any(n => network.EdgesAt(n).Any(e => e.Kind == TaxiEdgeKind.Runway && ReferenceEquals(network.RunwayOf(e.Runway), runway)));
            var metres = (int)Math.Round(onRunway);
            var name = runway is null ? designator : $"{runway.Primary.Designator}/{runway.Secondary.Designator}";
            var kind = onRunway >= BacktrackM ? TaxiRunwayUseKind.Backtrack : TaxiRunwayUseKind.Crossing;
            var why = !touches
                ? string.Create(CultureInfo.InvariantCulture, $"the traced path does not touch runway {name}: taken as a crossing")
                : kind == TaxiRunwayUseKind.Backtrack
                    ? string.Create(CultureInfo.InvariantCulture, $"{metres} m along runway {name}, {BacktrackM:0} m or more")
                    : string.Create(CultureInfo.InvariantCulture, $"{metres} m on runway {name}, under {BacktrackM:0} m");
            uses.Add(new TaxiRunwayUse(TaxiRunwayNames.SpokenDesignator(designator, atcText, network), designator, kind, metres, touches, why));
        }

        var legs = new List<(string Label, double LengthM)>();
        foreach (var step in path.Steps)
        {
            var label = step.Edge.Kind == TaxiEdgeKind.Runway
                ? network.RunwayOf(step.Edge.Runway) is { } r ? $"RWY {r.Primary.Designator}/{r.Secondary.Designator}" : "RWY"
                : step.Edge.Name.Length > 0 ? step.Edge.Name : "(unnamed)";
            if (legs.Count > 0 && legs[^1].Label == label)
            {
                legs[^1] = (label, legs[^1].LengthM + step.Edge.LengthM);
            }
            else
            {
                legs.Add((label, step.Edge.LengthM));
            }
        }

        var borrowed = path.Steps
            .Where(s => s.Tag == StepTag.Foreign)
            .GroupBy(s => s.Edge.Name, StringComparer.Ordinal)
            .Select(g => new TaxiBorrowedSegment(g.Key, (int)Math.Round(g.Sum(s => s.Edge.LengthM))))
            .ToList();

        return new TaxiRouteTrace(
            route,
            OnNetwork: true,
            found,
            missing,
            borrowed,
            UnnamedM: (int)Math.Round(path.Steps.Where(s => s.Tag == StepTag.Connector).Sum(s => s.Edge.LengthM)),
            LengthM: (int)Math.Round(path.Steps.Sum(s => s.Edge.LengthM)),
            uses,
            spokenVacated,
            target,
            [.. path.Nodes.Where(n => network.Nodes[n].IsHoldShort).Select(n => network.Nodes[n].Position)],
            [.. legs.Select(l => new TaxiRouteLeg(l.Label, (int)Math.Round(l.LengthM)))]);
    }

    private enum StepTag
    {
        Named,
        Connector,
        Runway,
        Foreign,
    }

    private sealed record Step(TaxiEdge Edge, int To, StepTag Tag);

    private sealed record TracedPath(IReadOnlyList<int> Nodes, IReadOnlyList<Step> Steps);

    private static TracedPath? Search(AirportTaxiNetwork network, TaxiRoute route, List<string> sequence, string? vacated, GeoPoint start, GeoPoint end)
    {
        // The start: on the runway being vacated when the route begins there, else the
        // nearest taxiway point. The end: the nearest taxiway point.
        var vacatedRunway = vacated is null ? null : network.RunwayOf(vacated);
        var startNode = vacatedRunway is not null
            ? Nearest(network, start, e => e.Kind == TaxiEdgeKind.Runway && ReferenceEquals(network.RunwayOf(e.Runway), vacatedRunway))
            : -1;
        if (startNode < 0)
        {
            startNode = Nearest(network, start, e => e.Kind == TaxiEdgeKind.Taxiway);
        }

        var endNode = Nearest(network, end, e => e.Kind == TaxiEdgeKind.Taxiway);
        if (startNode < 0 || endNode < 0)
        {
            return null;
        }

        var namedRunways = route.Tokens
            .Where(t => t.Kind == TaxiRouteTokenKind.Runway)
            .Select(t => network.RunwayOf(t.Text))
            .Where(r => r is not null)
            .ToHashSet();

        // A state is (node, how many route names are used up). Index -1 = none yet.
        var last = sequence.Count - 1;
        var width = sequence.Count + 1;
        int State(int node, int index) => (node * width) + index + 1;

        var best = new Dictionary<int, double>();
        var previous = new Dictionary<int, (int From, Step Step)>();
        var open = new PriorityQueue<(int Node, int Index), double>();
        var first = State(startNode, -1);
        best[first] = 0;
        open.Enqueue((startNode, -1), 0);
        var goal = -1;
        while (open.TryDequeue(out var current, out var cost))
        {
            var state = State(current.Node, current.Index);
            if (cost > best[state])
            {
                continue;
            }

            if (current.Node == endNode && current.Index == last)
            {
                goal = state;
                break;
            }

            foreach (var edge in network.EdgesAt(current.Node))
            {
                var to = edge.Other(current.Node);
                if (edge.Kind == TaxiEdgeKind.Runway)
                {
                    Relax(current.Index, namedRunways.Contains(network.RunwayOf(edge.Runway)) ? NamedRunwayCost : RunwayCost, StepTag.Runway);
                }
                else if (edge.Name.Length == 0)
                {
                    Relax(current.Index, ConnectorCost, StepTag.Connector);
                }
                else
                {
                    var onRoute = false;
                    if (current.Index >= 0 && edge.Name == sequence[current.Index])
                    {
                        Relax(current.Index, 1, StepTag.Named);
                        onRoute = true;
                    }

                    if (current.Index < last && edge.Name == sequence[current.Index + 1])
                    {
                        Relax(current.Index + 1, 1, StepTag.Named);
                        onRoute = true;
                    }

                    if (!onRoute)
                    {
                        Relax(current.Index, ForeignCost, StepTag.Foreign);
                    }
                }

                void Relax(int index, double factor, StepTag tag)
                {
                    var next = State(to, index);
                    var nextCost = cost + (edge.LengthM * factor);
                    if (nextCost < best.GetValueOrDefault(next, double.PositiveInfinity))
                    {
                        best[next] = nextCost;
                        previous[next] = (state, new Step(edge, to, tag));
                        open.Enqueue((to, index), nextCost);
                    }
                }
            }
        }

        if (goal < 0)
        {
            return null;
        }

        var steps = new List<Step>();
        for (var state = goal; previous.TryGetValue(state, out var link); state = link.From)
        {
            steps.Add(link.Step);
        }

        steps.Reverse();
        return new TracedPath([startNode, .. steps.Select(s => s.To)], steps);
    }

    private static int Nearest(AirportTaxiNetwork network, GeoPoint point, Func<TaxiEdge, bool> has)
    {
        var nearest = -1;
        var distance = double.PositiveInfinity;
        foreach (var node in network.Nodes)
        {
            if (!network.EdgesAt(node.Index).Any(has))
            {
                continue;
            }

            var d = TaxiGeo.DistanceM(point, node.Position);
            if (d < distance)
            {
                distance = d;
                nearest = node.Index;
            }
        }

        return nearest;
    }
}
