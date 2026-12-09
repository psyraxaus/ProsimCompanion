using ProsimCompanion.Core.Aircraft.Ofp;

namespace ProsimCompanion.Core.State;

/// <summary>
/// The SimBrief plan GSX itself has loaded, as it reports it under <c>handlerData.simbrief</c>
/// (GSX manual 4.1.2 p.275-276 §8.13; the fields are the handler proxy's, listed for
/// <c>getSimbrief()</c> on p.210: <c>callsign</c>, <c>icao_airline</c>, <c>flight_number</c>,
/// <c>originICAO</c>, <c>destinationICAO</c>, <c>passengers</c>). Every field is optional. Not
/// the top-level <c>simBrief</c> summary (p.273 §8.6) and not the lowercase <c>simbrief</c>
/// reload status (§8.4) — three different objects.
/// </summary>
public sealed record GsxPlanSummary(
    string? Callsign,
    string? AirlineIcao,
    string? FlightNumber,
    string? OriginIcao,
    string? DestinationIcao,
    int? Passengers)
{
    /// <summary>True when GSX sent the object with nothing in it the check could use.</summary>
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Callsign)
        && string.IsNullOrWhiteSpace(AirlineIcao)
        && string.IsNullOrWhiteSpace(FlightNumber)
        && string.IsNullOrWhiteSpace(OriginIcao)
        && string.IsNullOrWhiteSpace(DestinationIcao)
        && Passengers is null;

    /// <summary>The flight as GSX would call it: the callsign, else airline + flight number
    /// (the manual's own fallback, p.210), else null.</summary>
    public string? FlightIdent =>
        !string.IsNullOrWhiteSpace(Callsign) ? Callsign.Trim()
        : GsxPlanCheck.AirlineFlight(AirlineIcao, FlightNumber);
}

/// <summary>What comparing GSX's plan with ours gave.</summary>
public enum GsxPlanCheckResult
{
    /// <summary>One side is missing, or the two have no field in common to compare.</summary>
    Unknown,

    /// <summary>Everything that could be compared agrees.</summary>
    Match,

    /// <summary>At least one compared field differs — see <see cref="GsxPlanCheckOutcome.Fields"/>.</summary>
    Mismatch,
}

/// <summary>The result with the fields that differ (<see cref="GsxPlanCheck.FieldOrigin"/> …),
/// in a fixed order; empty unless the result is Mismatch.</summary>
public sealed record GsxPlanCheckOutcome(GsxPlanCheckResult Result, IReadOnlyList<string> Fields)
{
    public static GsxPlanCheckOutcome Unknown { get; } = new(GsxPlanCheckResult.Unknown, []);

    public static GsxPlanCheckOutcome Match { get; } = new(GsxPlanCheckResult.Match, []);
}

/// <summary>What the GSX status card shows about GSX's plan: the plan (null = GSX reports
/// none), the comparison with ours, and whether a mismatch is to be shown as a warning
/// (<c>gsx.warnOnPlanMismatch</c>).</summary>
public sealed record GsxPlanCheckView(GsxPlanSummary? Gsx, GsxPlanCheckResult Result, IReadOnlyList<string> Fields, bool WarnOnMismatch);

/// <summary>
/// Is the flight plan GSX holds the one we hold? (2026-12-08, GSX feature F02.) GSX keeps its
/// own copy of the SimBrief plan; when it is still the previous leg's — issue #174's
/// knock-on — its VDGS, its in-flight airport list and its passenger numbers are wrong and
/// nothing said so. Pure, so the rule is testable without GSX.
/// </summary>
public static class GsxPlanCheck
{
    public const string FieldOrigin = "origin";
    public const string FieldDestination = "destination";
    public const string FieldFlight = "flight";
    public const string FieldPassengers = "passengers";

    /// <summary>
    /// Compares only what both sides state:
    /// origin and destination by ICAO, case-insensitive; the flight by callsign, OR by airline
    /// ICAO + flight number (GSX's callsign itself falls back to those two, p.210) — one
    /// agreeing pair is enough; passengers when both are known (our 0 = not known) — ours is
    /// the figure SimBrief planned (<see cref="OfpData.PlannedPaxCount"/>), not the one we
    /// board after the no-show randomization: GSX reads the same SimBrief plan, so a
    /// randomized 121 against its 124 was a false mismatch (LPPT, 2026-12-09). A field
    /// one side does not state is skipped, never a mismatch. Nothing to compare at all, or a
    /// missing side, is <see cref="GsxPlanCheckResult.Unknown"/>.
    /// </summary>
    public static GsxPlanCheckOutcome Compare(GsxPlanSummary? gsx, OfpData? ofp)
    {
        if (gsx is null || ofp is null)
        {
            return GsxPlanCheckOutcome.Unknown;
        }

        var compared = 0;
        var differing = new List<string>();

        void Icao(string? theirs, string ours, string field)
        {
            if (string.IsNullOrWhiteSpace(theirs) || string.IsNullOrWhiteSpace(ours))
            {
                return;
            }

            compared++;
            if (!Same(theirs, ours))
            {
                differing.Add(field);
            }
        }

        Icao(gsx.OriginIcao, ofp.OriginIcao, FieldOrigin);
        Icao(gsx.DestinationIcao, ofp.DestinationIcao, FieldDestination);

        var callsignComparable = !string.IsNullOrWhiteSpace(gsx.Callsign) && !string.IsNullOrWhiteSpace(ofp.Callsign);
        var theirNumber = AirlineFlight(gsx.AirlineIcao, gsx.FlightNumber);
        var ourNumber = AirlineFlight(ofp.AirlineIcao, ofp.FlightNumber);
        var numberComparable = theirNumber is not null && ourNumber is not null;
        if (callsignComparable || numberComparable)
        {
            compared++;
            var agree = (callsignComparable && Same(gsx.Callsign, ofp.Callsign))
                || (numberComparable && Same(theirNumber, ourNumber));
            if (!agree)
            {
                differing.Add(FieldFlight);
            }
        }

        if (gsx.Passengers is { } theirPax && ofp.PlannedPaxCount > 0)
        {
            compared++;
            if (theirPax != ofp.PlannedPaxCount)
            {
                differing.Add(FieldPassengers);
            }
        }

        return compared == 0 ? GsxPlanCheckOutcome.Unknown
            : differing.Count == 0 ? GsxPlanCheckOutcome.Match
            : new GsxPlanCheckOutcome(GsxPlanCheckResult.Mismatch, differing);
    }

    /// <summary>Airline ICAO + flight number as one token ("AAL123"), or null when either part
    /// is missing. GSX gives the bare number ("123", p.210); our OFP's FlightNumber already
    /// carries the airline prefix ("AAL123") — a number that starts with its airline is taken
    /// as it is, so both spellings give the same token.</summary>
    internal static string? AirlineFlight(string? airlineIcao, string? flightNumber)
    {
        if (string.IsNullOrWhiteSpace(airlineIcao) || string.IsNullOrWhiteSpace(flightNumber))
        {
            return null;
        }

        var airline = airlineIcao.Trim();
        var number = flightNumber.Trim();
        return number.StartsWith(airline, StringComparison.OrdinalIgnoreCase) ? number : airline + number;
    }

    private static bool Same(string? a, string? b)
        => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
