using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Flight;

/// <summary>The airport the aircraft departs from, and how it was chosen.</summary>
/// <param name="Icao">The airport to use; null when the plan has no origin.</param>
/// <param name="PlannedIcao">The plan's origin.</param>
/// <param name="ByPosition">True when <paramref name="Icao"/> is not the plan's origin: the
/// aircraft stands at another airport of the plan.</param>
/// <param name="PlannedDistanceKm">Aircraft to the plan's origin, km; null = not known.</param>
/// <param name="DistanceKm">Aircraft to <paramref name="Icao"/>, km; null = not known.</param>
public sealed record DepartureAirportChoice(
    string? Icao, string? PlannedIcao, bool ByPosition, double? PlannedDistanceKm, double? DistanceKm);

/// <summary>
/// "Which airport does the aircraft depart from?" (rc.19, 2026-12-15). The plan's origin -
/// except between an arrival and the next plan: the OFP still describes the leg just flown,
/// so its origin is the airport the aircraft LEFT. 2026-12-14 at Rovaniemi after the day
/// ended: the turnaround (Shutdown → Preflight) put the departure side back on the plan, and
/// the de-icing decision and the taxi network read Helsinki.
/// <para>The rule is the one commit AR uses for the pushback advice: on the ground, more than
/// <see cref="RadiusKm"/> from the plan's origin, the aircraft is not there. The airport of
/// the current position is then the nearest of the plan's other airports (destination,
/// alternate - a diversion lands there) inside the same radius. A new plan from this airport
/// has its origin here, so the rule stops by itself. Without a position, without the
/// airports' coordinates, or with no plan airport near: the plan's origin, as before.</para>
/// Pure.
/// </summary>
public static class DepartureAirportRule
{
    /// <summary>How far the aircraft may be from an airport and still be at it (as AR).</summary>
    public const double RadiusKm = 10;

    public static DepartureAirportChoice Choose(string? plannedOrigin, FlightPhase phase, FlightProgressSnapshot progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var planned = string.IsNullOrWhiteSpace(plannedOrigin) ? null : plannedOrigin.Trim().ToUpperInvariant();
        if (planned is null)
        {
            return new DepartureAirportChoice(null, null, false, null, null);
        }

        // In the air the departure airport is the one behind; the position says nothing.
        // The coordinates must be this plan's (the progress snapshot resolves per OFP).
        if (phase.IsAirborne() || progress.Position is not { } position || progress.Origin is not { } origin
            || !string.Equals(origin.Icao, planned, StringComparison.OrdinalIgnoreCase))
        {
            return new DepartureAirportChoice(planned, planned, false, null, null);
        }

        var toPlanned = Km(position, origin);
        if (toPlanned <= RadiusKm)
        {
            return new DepartureAirportChoice(planned, planned, false, toPlanned, toPlanned);
        }

        AirportLocation? here = null;
        var best = double.MaxValue;
        foreach (var candidate in new[] { progress.Destination, progress.Alternate })
        {
            if (candidate is null)
            {
                continue;
            }

            var km = Km(position, candidate);
            if (km <= RadiusKm && km < best)
            {
                here = candidate;
                best = km;
            }
        }

        return here is null
            ? new DepartureAirportChoice(planned, planned, false, toPlanned, toPlanned)
            : new DepartureAirportChoice(here.Icao.Trim().ToUpperInvariant(), planned, true, toPlanned, best);
    }

    private static double Km(GeoPoint aircraft, AirportLocation airport)
        => GreatCircle.DistanceNm(aircraft, airport.Position) * 1.852;
}

/// <summary>The departure airport for the features that work at it (de-icing, the taxi
/// network): <see cref="DepartureAirportRule"/> over the live plan, phase and position.</summary>
public interface IDepartureAirportSource
{
    /// <summary>The airport the aircraft departs from, upper case; null without a plan.</summary>
    string? CurrentIcao { get; }
}

/// <summary>Reads the stores on every call (cheap, no timer) and writes one
/// <c>departure-airport-by-position</c> event per change of the answer.</summary>
public sealed class DepartureAirportSource : IDepartureAirportSource
{
    private readonly OfpStore _ofp;
    private readonly IFlightPhaseSource _flight;
    private readonly FlightProgressStore _progress;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<DepartureAirportSource> _logger;
    private readonly object _gate = new();
    private string? _lastReported;

    public DepartureAirportSource(
        OfpStore ofp,
        IFlightPhaseSource flight,
        FlightProgressStore progress,
        JsonlEventLog eventLog,
        ILogger<DepartureAirportSource> logger)
    {
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _ofp = ofp;
        _flight = flight;
        _progress = progress;
        _eventLog = eventLog;
        _logger = logger;
    }

    public string? CurrentIcao
    {
        get
        {
            var phase = _flight.CurrentPhase;
            var choice = DepartureAirportRule.Choose(_ofp.Current?.OriginIcao, phase, _progress.Snapshot());
            Report(choice, phase);
            return choice.Icao;
        }
    }

    /// <summary>Once per answer, not per read: the readers ask every second.</summary>
    private void Report(DepartureAirportChoice choice, FlightPhase phase)
    {
        var id = choice.ByPosition ? $"{choice.PlannedIcao}|{choice.Icao}" : null;
        lock (_gate)
        {
            if (id == _lastReported)
            {
                return;
            }

            _lastReported = id;
        }

        if (id is null)
        {
            return; // back on the plan's origin (a new plan, or the aircraft is there)
        }

        var plannedKm = choice.PlannedDistanceKm is { } p ? Math.Round(p) : (double?)null;
        var hereKm = choice.DistanceKm is { } d ? Math.Round(d, 1) : (double?)null;
        _logger.LogInformation(
            "Departure airport by position: {Used} (the plan's origin {Planned} is {PlannedDistance} km away)",
            choice.Icao, choice.PlannedIcao, plannedKm);
        _eventLog.Record("departure-airport-by-position", new
        {
            planned = choice.PlannedIcao,
            used = choice.Icao,
            plannedDistanceKm = plannedKm,
            distanceKm = hereKm,
            phase = phase.ToString(),
        });
    }
}
