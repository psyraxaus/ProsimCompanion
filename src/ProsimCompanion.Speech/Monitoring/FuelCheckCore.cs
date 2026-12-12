using System.Globalization;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Monitoring;

/// <summary>Everything one fuel check reads.</summary>
/// <param name="FuelOnBoardKg">Live total fuel; null when ProSim has not pushed it.</param>
/// <param name="FuelFlowKgPerHour">Both engines' fuel flow; 0 when unknown.</param>
/// <param name="Position">Aircraft position; null = no position (the navlog cannot be used).</param>
/// <param name="Navlog">The OFP navlog (may be empty).</param>
/// <param name="PlannedLandingKg">OFP planned landing fuel; 0 when unknown.</param>
/// <param name="EtaUtc">Estimated arrival (the flight-progress store's), for the fallback.</param>
/// <param name="Airborne">False on the ground before the flight (issue #148, 2026-10-10: a
/// "fuel check" at the gate during refuelling answered "Passing HK911, FOB 6.8 t, 2.1 t below
/// plan" — the navlog arithmetic from the stand). Default true keeps every in-flight caller.</param>
/// <param name="PlannedBlockKg">OFP block (ramp) fuel; 0 when unknown. Only the ground answer reads it.</param>
public sealed record FuelCheckInputs(
    double? FuelOnBoardKg,
    double FuelFlowKgPerHour,
    GeoPoint? Position,
    IReadOnlyList<OfpFix> Navlog,
    double PlannedLandingKg,
    DateTimeOffset NowUtc,
    DateTimeOffset? EtaUtc,
    bool Airborne = true,
    double PlannedBlockKg = 0);

/// <summary>One fuel check, ready to speak and to log.</summary>
public sealed record FuelCheckResult(
    string Text,
    SpeechPriority Priority,
    string Method,
    string? Fix,
    double FuelOnBoardKg,
    double? PlannedFuelOnBoardKg,
    double? DifferenceKg,
    double? EstimatedLandingKg,
    double? PlannedLandingKg,
    bool Shortfall);

/// <summary>
/// The pure fuel check (issue #148). With a navlog and a position: find the last fix passed,
/// interpolate the planned fuel on board to where the aircraft is on the leg, and compare the
/// live figure with it; the estimated landing fuel is then the planned landing fuel plus that
/// difference (the plan's burn from here is the plan's business). Without either: live fuel
/// minus fuel flow times the time to the ETA, against the planned landing fuel. Nothing to
/// compare against at all = null, and the caller says so.
/// </summary>
public static class FuelCheckCore
{
    /// <summary>How far off the direct leg the aircraft may be and still count as on it.</summary>
    public const double CorridorNm = NavlogProgress.CorridorNm;

    public static FuelCheckResult? Compute(FuelCheckInputs inputs, FuelCheckOptions options)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(options);

        if (inputs.FuelOnBoardKg is not { } fob || fob <= 0)
        {
            return null;
        }

        var plannedLanding = inputs.PlannedLandingKg > 0 ? inputs.PlannedLandingKg : (double?)null;

        if (!inputs.Airborne)
        {
            // On the ground the navlog has not started: the only honest figures are what is
            // in the tanks and what the plan asks for at the ramp.
            var plannedBlock = inputs.PlannedBlockKg > 0 ? inputs.PlannedBlockKg : (double?)null;
            var groundText = plannedBlock is { } block
                ? $"Not airborne yet — fuel on board {TonnesWithUnit(fob)}, plan {TonnesWithUnit(block)}."
                : $"Not airborne yet — fuel on board {TonnesWithUnit(fob)}.";
            return new FuelCheckResult(
                groundText, SpeechPriority.Normal, "ground", null,
                fob, plannedBlock, plannedBlock is { } b ? fob - b : null, null, plannedLanding, Shortfall: false);
        }

        if (inputs.Position is { } position && LastFixPassed(inputs.Navlog, position) is { } passed
            && PlannedFuelAt(inputs.Navlog, passed.Index, passed.Fraction) is { } plannedHere)
        {
            var difference = fob - plannedHere;
            var estimated = plannedLanding is { } landing ? landing + difference : (double?)null;
            var shortfall = -difference >= options.ShortfallMarginKg;
            var fix = inputs.Navlog[passed.Index].Ident;
            var where = passed.Fraction <= 0.1 ? $"Passing {Spoken(fix)}" : $"Past {Spoken(fix)}";
            var text = $"Fuel check. {where}, fuel on board {TonnesWithUnit(fob)}, {Difference(difference, options)}."
                + Landing(estimated, plannedLanding);
            return new FuelCheckResult(
                text, shortfall ? SpeechPriority.High : SpeechPriority.Normal, "navlog", fix,
                fob, plannedHere, difference, estimated, plannedLanding, shortfall);
        }

        // Fallback: burn to the ETA at the present flow.
        double? estimate = null;
        if (inputs.EtaUtc is { } eta && inputs.FuelFlowKgPerHour > 0 && eta > inputs.NowUtc)
        {
            estimate = Math.Max(0, fob - (inputs.FuelFlowKgPerHour * (eta - inputs.NowUtc).TotalHours));
        }

        if (estimate is null && plannedLanding is null)
        {
            return null;
        }

        var fallbackDifference = estimate is { } e && plannedLanding is { } p ? e - p : (double?)null;
        var fallbackShort = fallbackDifference is { } d && -d >= options.ShortfallMarginKg;
        var fallbackText = $"Fuel check. Fuel on board {TonnesWithUnit(fob)}." + Landing(estimate, plannedLanding);
        return new FuelCheckResult(
            fallbackText, fallbackShort ? SpeechPriority.High : SpeechPriority.Normal, "fallback", null,
            fob, null, fallbackDifference, estimate, plannedLanding, fallbackShort);
    }

    /// <summary>Moved to <see cref="NavlogProgress"/> for the Fuel Log page (#154); kept here so
    /// the fuel check reads exactly as before.</summary>
    public static (int Index, double Fraction)? LastFixPassed(IReadOnlyList<OfpFix> navlog, GeoPoint position)
        => NavlogProgress.LastFixPassed(navlog, position);

    /// <summary>See <see cref="NavlogProgress.PlannedFuelAt"/>.</summary>
    public static double? PlannedFuelAt(IReadOnlyList<OfpFix> navlog, int index, double fraction)
        => NavlogProgress.PlannedFuelAt(navlog, index, fraction);

    /// <summary>"300 kilos below plan" / "1.2 tonnes above plan" / "1 tonne above plan" / "on plan".</summary>
    public static string Difference(double differenceKg, FuelCheckOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var magnitude = Math.Abs(differenceKg);
        if (magnitude < options.OnPlanWithinKg)
        {
            return "on plan";
        }

        var side = differenceKg < 0 ? "below" : "above";
        var hundreds = Math.Round(magnitude / 100) * 100;

        // 960 kg rounds to "1000 kilos": that is one tonne too.
        return hundreds >= 1000
            ? $"{TonnesWithUnit(magnitude)} {side} plan"
            : $"{hundreds:0} kilos {side} plan";
    }

    private static string Landing(double? estimated, double? planned)
        => (estimated, planned) switch
        {
            ({ } e, { } p) => $" Estimated landing fuel {TonnesWithUnit(e)}, planned {Tonnes(p)}.",
            ({ } e, null) => $" Estimated landing fuel {TonnesWithUnit(e)}.",
            (null, { } p) => $" Planned landing fuel {TonnesWithUnit(p)}.",
            _ => "",
        };

    /// <summary>Tonnes to one decimal, a whole tonne without ".0" (EFHK 2026-12-12 03:17:01Z:
    /// "1.0 tonnes above plan" - the voice said "one point zero tonnes"): "1", "2", "2.5".
    /// Rounded as <c>FoFactSheet</c> rounds its tonnes (half away from zero on the decimal
    /// value), so a fuel figure the FO says here and in an answer is the same number.</summary>
    private static string Tonnes(double kg)
    {
        var tonnes = RoundedTonnes(kg);
        return tonnes.ToString(tonnes == decimal.Truncate(tonnes) ? "0" : "0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>"1 tonne", "2 tonnes", "2.5 tonnes", "0.9 tonnes".</summary>
    private static string TonnesWithUnit(double kg)
        => RoundedTonnes(kg) == 1m ? "1 tonne" : Tonnes(kg) + " tonnes";

    private static decimal RoundedTonnes(double kg) => Math.Round((decimal)kg / 1000m, 1, MidpointRounding.AwayFromZero);

    /// <summary>Waypoint names are words ("MOGOP"); TOC / TOD are the plan's own markers.</summary>
    private static string Spoken(string ident) => ident.ToUpperInvariant() switch
    {
        "TOC" => "top of climb",
        "TOD" => "top of descent",
        _ => Core.Speech.NatoPhonetics.SpeakIdentifier(ident),
    };
}
