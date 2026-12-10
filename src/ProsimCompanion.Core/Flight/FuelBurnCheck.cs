using System.Globalization;

namespace ProsimCompanion.Core.Flight;

/// <summary>One cruise stretch between two stamped fuel-log fixes: what was burned against
/// what the plan burns between the same two fixes.</summary>
/// <param name="Minutes">Flight time between the two stamps.</param>
/// <param name="MeasuredKgh">Fuel on board at the first fix minus at the second, per hour flown.</param>
/// <param name="PlannedKgh">The plan's fuel between the same fixes, per planned hour.</param>
/// <param name="DeviationPercent">Measured against planned: −20 = burning a fifth less.</param>
/// <param name="Outside">Further from the plan than the tolerance.</param>
public sealed record FuelBurnWindow(
    int FromIndex,
    string FromFix,
    int ToIndex,
    string ToFix,
    double Minutes,
    double MeasuredKgh,
    double PlannedKgh,
    double DeviationPercent,
    bool Outside);

/// <summary>
/// The pure burn check (2026-12-09, ProSim 1.76b7 beta: about 400 kg/h in the cruise against
/// about 2,200 planned for 92 minutes; the FO's fuel checks said "4.1 tonnes above plan" each
/// time and the debrief called the burn as expected). The fuel check compares AMOUNTS at one
/// place; this compares RATES between two stamped fixes of the fuel log, so a burn far from
/// the plan shows after one stretch of cruise instead of as a growing surplus nobody reads.
/// </summary>
public static class FuelBurnCheckCore
{
    /// <summary>The least flight time between the two fixes of a window: shorter stretches
    /// are noise (a stamp is up to a poll late, the fuel figure moves in steps).</summary>
    public static readonly TimeSpan MinimumWindow = TimeSpan.FromMinutes(20);

    /// <summary>The next window that can be judged, or null while there is none: from the
    /// first stamped row at or after <paramref name="fromIndex"/> that was stamped at or
    /// after <paramref name="notBeforeUtc"/> (the cruise began), to the first stamped row at
    /// least <see cref="MinimumWindow"/> later. Rows without a planned fuel or a planned time
    /// are passed over (a fix the OFP gave no figures for cannot be compared).</summary>
    public static FuelBurnWindow? NextWindow(FuelLogSnapshot log, int fromIndex, DateTimeOffset notBeforeUtc, double tolerancePercent)
    {
        ArgumentNullException.ThrowIfNull(log);

        FuelLogRow? from = null;
        foreach (var row in log.Rows)
        {
            if (row.Index < fromIndex || !row.Passed || row.ActualTimeUtc is not { } at || at < notBeforeUtc
                || row.PlannedFobKg is null || row.PlannedTimeFromTakeoff is null)
            {
                continue;
            }

            if (from is null)
            {
                from = row;
                continue;
            }

            var flown = at - from.ActualTimeUtc!.Value;
            if (flown < MinimumWindow)
            {
                continue;
            }

            var plannedHours = (row.PlannedTimeFromTakeoff.Value - from.PlannedTimeFromTakeoff!.Value).TotalHours;
            var plannedBurn = from.PlannedFobKg!.Value - row.PlannedFobKg.Value;
            if (plannedHours <= 0 || plannedBurn <= 0)
            {
                continue; // a plan that burns nothing between the two cannot be compared
            }

            var measured = (from.ActualFobKg!.Value - row.ActualFobKg!.Value) / flown.TotalHours;
            var planned = plannedBurn / plannedHours;
            var deviation = (measured - planned) / planned * 100.0;
            return new FuelBurnWindow(
                from.Index, from.Ident, row.Index, row.Ident,
                Math.Round(flown.TotalMinutes, 1),
                Math.Round(measured), Math.Round(planned), Math.Round(deviation, 1),
                Math.Abs(deviation) > Math.Max(0, tolerancePercent));
        }

        return null;
    }

    /// <summary>The FO's one advisory, figures to the nearest hundred, in digits (the styled
    /// line is checked number by number against them).</summary>
    public static string AdvisoryText(FuelBurnWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var measured = Hundreds(window.MeasuredKgh);
        var planned = Hundreds(window.PlannedKgh);
        var direction = window.DeviationPercent < 0 ? "low" : "high";
        return $"Fuel flow looks {direction}: we are burning about {measured} kilos an hour against {planned} planned. Worth a look at the fuel page.";
    }

    private static string Hundreds(double kgPerHour)
        => (Math.Round(Math.Max(0, kgPerHour) / 100.0) * 100.0).ToString("N0", CultureInfo.InvariantCulture);
}
