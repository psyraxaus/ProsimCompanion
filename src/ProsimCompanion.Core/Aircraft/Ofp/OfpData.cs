namespace ProsimCompanion.Core.Aircraft.Ofp;

/// <summary>Where the current OFP came from — drives the INIT page's source chip. The
/// predecessor's MCDU/MANUAL sources have no importer here yet (SimBrief is the only one), but
/// the enum keeps the chip semantics ready for them.</summary>
public enum OfpSource
{
    Simbrief,
    Mcdu,
    Manual,
}

/// <summary>
/// Typed SimBrief OFP snapshot — the fields the loadsheet pipeline, FMS sync and EFB pages
/// consume. All weights/fuel are kilograms (lbs OFPs are converted at parse time); estimates
/// that SimBrief omitted are 0. Held by <see cref="OfpStore"/> after each successful fetch.
/// </summary>
public sealed record OfpData
{
    /// <summary>SimBrief <c>params.request_id</c> — the flight-plan identity. A different id
    /// means a genuinely new OFP (used as the new-plan sentinel, predecessor rule).</summary>
    public string RequestId { get; init; } = "";

    /// <summary>The loadsheet "Ident": the leading 4 characters of the request id (what
    /// ProSim's own loadsheet generator prints).</summary>
    public string Ident { get; init; } = "";

    public string Callsign { get; init; } = "";

    /// <summary>Airline flight number with the ICAO airline prefix (SimBrief
    /// <c>general.icao_airline</c> + <c>general.flight_number</c>, predecessor format);
    /// empty when the OFP has no flight number.</summary>
    public string FlightNumber { get; init; } = "";

    /// <summary>The operator's ICAO code as SimBrief ships it (<c>general.icao_airline</c>,
    /// e.g. "KLM"); empty when the OFP has none. Keys the pilot's airline logo on the pop-out
    /// Flight Monitor board (2026-09-23).</summary>
    public string AirlineIcao { get; init; } = "";

    public string OriginIcao { get; init; } = "";
    public string OriginIata { get; init; } = "";

    /// <summary>SimBrief <c>origin.name</c> as shipped (capitals, e.g. "LONDON HEATHROW");
    /// the Flight Status weather cards title-case it. Empty when absent.</summary>
    public string OriginName { get; init; } = "";

    public string DestinationIcao { get; init; } = "";
    public string DestinationIata { get; init; } = "";

    /// <summary>SimBrief <c>destination.name</c> as shipped; empty when absent.</summary>
    public string DestinationName { get; init; } = "";

    /// <summary>Empty when the OFP has no alternate. The SimBrief <c>alternate</c> node is
    /// polymorphic (object / array / empty string); the first alternate wins.</summary>
    public string AlternateIcao { get; init; } = "";

    /// <summary>The first alternate's SimBrief name; empty without an alternate.</summary>
    public string AlternateName { get; init; } = "";

    public string AircraftReg { get; init; } = "";
    public string AircraftIcaoType { get; init; } = "";

    /// <summary>Planned departure runway (SimBrief <c>origin.plan_rwy</c>), e.g. "34L".</summary>
    public string PlannedRunwayOut { get; init; } = "";

    /// <summary>Planned arrival runway (SimBrief <c>destination.plan_rwy</c>).</summary>
    public string PlannedRunwayIn { get; init; } = "";

    /// <summary>Initial cruise altitude as a flight level (SimBrief <c>general.initial_altitude</c>
    /// feet / 100, predecessor conversion); 0 when absent.</summary>
    public int CruiseFlightLevel { get; init; }

    /// <summary>Cost index (SimBrief <c>general.costindex</c>); empty when absent.</summary>
    public string CostIndex { get; init; } = "";

    /// <summary>Route string (SimBrief <c>general.route</c>) — the INIT page's CPNY RTE.</summary>
    public string Route { get; init; } = "";

    /// <summary>The passengers the app boards: the OFP figure after the optional no-show
    /// randomization (and the capacity substitute).</summary>
    public int PaxCount { get; init; }

    /// <summary>The passenger figure as SimBrief planned it (<c>weights.pax_count</c>), before
    /// any randomization — what GSX's own copy of the plan holds, so the GSX plan check
    /// compares against this one (2026-12-09). 0 = not known (an OFP built without it).</summary>
    public int OfpPaxCount { get; init; }

    /// <summary>The figure to compare with another reader of the same SimBrief plan:
    /// <see cref="OfpPaxCount"/>, else <see cref="PaxCount"/>.</summary>
    public int PlannedPaxCount => OfpPaxCount > 0 ? OfpPaxCount : PaxCount;
    public double CargoKg { get; init; }

    /// <summary>Block (ramp) fuel, rounded UP to the next 100 kg (fuel-order increments).</summary>
    public double FuelPlanRampKg { get; init; }
    public double FuelPlanLandingKg { get; init; }
    public double FuelTaxiKg { get; init; }

    /// <summary>Minimum takeoff fuel (SimBrief <c>fuel.min_takeoff</c>), kg; 0 when absent.</summary>
    public double FuelMinTakeoffKg { get; init; }

    /// <summary>Extra fuel above minimum (SimBrief <c>fuel.extra</c>), kg; 0 when absent.</summary>
    public double FuelExtraKg { get; init; }

    // ---- The rest of the SimBrief fuel breakdown (issue #183) — each 0 when absent ----

    /// <summary>Trip fuel (SimBrief <c>fuel.enroute_burn</c>), kg.</summary>
    public double FuelTripKg { get; init; }

    /// <summary>Contingency fuel (SimBrief <c>fuel.contingency</c>), kg.</summary>
    public double FuelContingencyKg { get; init; }

    /// <summary>Fuel to the alternate (SimBrief <c>fuel.alternate_burn</c>), kg.</summary>
    public double FuelAlternateKg { get; init; }

    /// <summary>Final reserve (SimBrief <c>fuel.reserve</c>), kg.</summary>
    public double FuelFinalReserveKg { get; init; }

    /// <summary>Planned holding fuel (SimBrief <c>fuel.holding</c> when the plan carries one —
    /// most do not; see docs/integrations/simbrief.md), kg.</summary>
    public double FuelHoldingKg { get; init; }

    /// <summary>Discretionary (captain's) extra (SimBrief <c>fuel.extra_optional</c> when the
    /// plan splits its extra; else 0 — <see cref="FuelExtraKg"/> then carries the whole extra), kg.</summary>
    public double FuelDiscretionaryKg { get; init; }

    /// <summary>Operating empty weight (SimBrief <c>weights.oew</c>), kg; 0 when absent.</summary>
    public double OewKg { get; init; }

    public double EstZfwKg { get; init; }
    public double EstTowKg { get; init; }
    public double EstLdwKg { get; init; }
    public double MaxZfwKg { get; init; }
    public double MaxTowKg { get; init; }
    public double MaxLdwKg { get; init; }

    /// <summary>Scheduled off-block time (SimBrief <c>times.sched_out</c>), null if absent.</summary>
    public DateTimeOffset? ScheduledOutUtc { get; init; }

    /// <summary>Scheduled on-block time (SimBrief <c>times.sched_in</c>, the STA), null if
    /// absent (issue #185: the movement message's schedule and the logbook's punctuality).</summary>
    public DateTimeOffset? ScheduledInUtc { get; init; }

    public DateTimeOffset FetchedAtUtc { get; init; }

    /// <summary>Average flight time (SimBrief <c>times.est_time_enroute</c> seconds), null if
    /// absent — future per-service minimum-duration constraints read this.</summary>
    public TimeSpan? EstimatedEnroute { get; init; }

    /// <summary>How this OFP entered the system (INIT source chip).</summary>
    public OfpSource Source { get; init; } = OfpSource.Simbrief;

    /// <summary>The SimBrief navlog (issue #148): every fix in route order with its planned
    /// fuel on board and time from takeoff, for the cruise fuel check. Empty when the OFP had
    /// none (or came from another source).</summary>
    public IReadOnlyList<OfpFix> Navlog { get; init; } = [];

    /// <summary>The departure and destination NOTAMs SimBrief's JSON carries (issue #189):
    /// <c>origin.notam</c>, <c>destination.notam</c> and the FIR records for those two stations,
    /// each id once. Empty on a plan without them (the shipped test fixture has none).</summary>
    public IReadOnlyList<OfpNotam> Notams { get; init; } = [];
}

/// <summary>One navlog fix.</summary>
/// <param name="Ident">The fix name as SimBrief prints it ("MOGOP", "TOC").</param>
/// <param name="Position">The fix position.</param>
/// <param name="PlannedFuelOnBoardKg">Planned fuel on board PASSING the fix (SimBrief
/// <c>fuel_plan_onboard</c>, converted to kg); null when the OFP had none.</param>
/// <param name="TimeFromTakeoff">Planned elapsed time at the fix (<c>time_total</c>); null when absent.</param>
/// <param name="AltitudeFt">Planned altitude at the fix; null when absent.</param>
/// <param name="IsProcedure">Part of the SID or STAR (<c>is_sid_star</c>).</param>
/// <param name="Name">The fix's name as SimBrief prints it ("BROOKMANS PARK" for BPK, "TOP OF
/// CLIMB" for TOC; a 5-letter waypoint repeats its ident) — the spoken SID/STAR name source
/// (owner request 2026-10-29). Null when the OFP had none.</param>
public sealed record OfpFix(
    string Ident,
    Flight.GeoPoint Position,
    double? PlannedFuelOnBoardKg,
    TimeSpan? TimeFromTakeoff,
    double? AltitudeFt,
    bool IsProcedure,
    string? Name = null);

/// <summary>
/// Holds the most recently fetched OFP for every consumer (loadsheets, FMS sync, web pages).
/// Thread-safe; <see cref="Changed"/> fires on the setter's thread — UI consumers marshal.
/// </summary>
public sealed class OfpStore
{
    private readonly object _lock = new();
    private OfpData? _planned;
    private (string Icao, string? Name)? _diversion;

    public event EventHandler? Changed;

    /// <summary>The OFP as every consumer should read it: the plan, or — with a diversion
    /// declared (issue #184) — the plan overlaid with the new destination.</summary>
    public OfpData? Current
    {
        get
        {
            lock (_lock)
            {
                return _planned is { } planned && _diversion is { } diversion
                    ? planned.WithDiversion(diversion.Icao, diversion.Name)
                    : _planned;
            }
        }
    }

    /// <summary>The OFP as fetched, diversion or not.</summary>
    public OfpData? Planned
    {
        get
        {
            lock (_lock)
            {
                return _planned;
            }
        }
    }

    /// <summary>True while a diversion overlays the plan.</summary>
    public bool IsDiverted
    {
        get
        {
            lock (_lock)
            {
                return _diversion is not null;
            }
        }
    }

    /// <summary>A new plan. A standing diversion is dropped: a fresh OFP is a new leg.</summary>
    public void Set(OfpData ofp)
    {
        ArgumentNullException.ThrowIfNull(ofp);
        lock (_lock)
        {
            _planned = ofp;
            _diversion = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _planned = null;
            _diversion = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Overlays the plan with a diversion destination (issue #184); every consumer
    /// sees it through <see cref="Current"/> and the <see cref="Changed"/> edge.</summary>
    public void ApplyDiversion(string icao, string? name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icao);
        lock (_lock)
        {
            _diversion = (icao.Trim().ToUpperInvariant(), name);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Back to the plan as fetched.</summary>
    public void ClearDiversion()
    {
        lock (_lock)
        {
            if (_diversion is null)
            {
                return;
            }

            _diversion = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Diversion overlay rules (issue #184), pure so the table test owns them.</summary>
public static class OfpDiversion
{
    /// <summary>The plan with the destination replaced. The navlog, the planned arrival runway,
    /// the planned landing fuel and the alternate belong to the OLD destination and are dropped —
    /// the fuel check then falls back to burn × time to the new ETA, the weather cards show the
    /// new destination alone, and the briefing's OFP tier has no runway to offer until the FMS
    /// has one. Everything about the aircraft, the load and the origin is kept.</summary>
    public static OfpData WithDiversion(this OfpData planned, string icao, string? name)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentException.ThrowIfNullOrWhiteSpace(icao);
        return planned with
        {
            DestinationIcao = icao.Trim().ToUpperInvariant(),
            DestinationIata = "",
            DestinationName = name ?? "",
            PlannedRunwayIn = "",
            AlternateIcao = "",
            AlternateName = "",
            FuelPlanLandingKg = 0,
            Navlog = [],
        };
    }
}
