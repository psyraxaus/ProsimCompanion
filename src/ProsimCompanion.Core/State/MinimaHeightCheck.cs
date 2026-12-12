using System.Globalization;

namespace ProsimCompanion.Core.State;

/// <summary>The outcome of <see cref="MinimaHeightCheck.Check"/>.</summary>
/// <param name="InRange">False when the value is not plausible for this runway.</param>
/// <param name="HeightAboveRunwayFt">The DA/MDA minus the runway elevation; null for a decision
/// height and when the elevation is not known.</param>
public sealed record MinimaHeightCheckResult(bool InRange, double? HeightAboveRunwayFt);

/// <summary>The arrival runway's elevation for the minima height check - one lookup for the
/// briefing, the Approach checklist, the web entry and the <c>minima.set</c> command. Core's
/// seam over the nav data, which lives in the speech project.</summary>
public interface IArrivalRunwayElevation
{
    /// <summary>The elevation in feet for the plausibility band (200 to 1,500 ft above the
    /// runway). Null when the check is off (<c>briefing.minimaHeightCheckEnabled</c>), when no
    /// arrival airport is known, or when the lookup fails: the caller then does no band check.</summary>
    double? ForMinimaCheckFt();

    /// <summary>The elevation in feet whenever the nav data has it, whatever the option says:
    /// for the rule that needs no switch (<see cref="MinimaHeightCheck.BelowRunway"/>). Null
    /// when no arrival airport is known or the lookup fails.</summary>
    double? ElevationFt();
}

/// <summary>
/// Is a captured minimum plausible for the runway? Pure. 2026-12-10, EFHK ILS 15 on rc.13: the
/// chart DA is 363 ft (DH 200), the FO captured 263 ft, read it back, heard "confirmed", and
/// "minimums" came about 100 ft above the runway (elevation 163 ft). Nothing compared the
/// value with the runway. A decision altitude or MDA is out of range when it is less than
/// <see cref="MinHeightFt"/> or more than <see cref="MaxHeightFt"/> above the runway; a
/// decision height when it is more than <see cref="MaxDecisionHeightFt"/>. Out of range is a
/// second question or a warning, never a refusal: a CAT II/III crew may mean a low value.
/// </summary>
public static class MinimaHeightCheck
{
    public const double MinHeightFt = 200;
    public const double MaxHeightFt = 1500;
    public const double MaxDecisionHeightFt = 1000;

    /// <summary>How the capture event names a value confirmed after the second question.</summary>
    public const string ConfirmedAfterCheck = "confirmed after height check";

    /// <summary>How the capture event names a bare figure taken as a decision height after
    /// the kind question.</summary>
    public const string KindConfirmed = "kind confirmed";

    /// <summary>The rule with no switch (LGTS-EFHK 2026-12-12 on rc.16: a CAT II decision
    /// height of 105 ft, said as "One zero five feet.", was stored as a decision ALTITUDE 29 ft
    /// below runway 04L at 134 ft; "one hundred above" came at 60 ft radio altitude and
    /// "minimums" never). A decision altitude or MDA at or below the runway elevation can
    /// never be right. False for a decision height and when the elevation is not known.</summary>
    public static bool BelowRunway(ArrivalMinima minima, double? runwayElevationFt)
    {
        ArgumentNullException.ThrowIfNull(minima);
        return minima.Kind != ArrivalMinimumKind.DecisionHeight
            && runwayElevationFt is { } elevation
            && minima.AltitudeFt <= elevation;
    }

    public static MinimaHeightCheckResult Check(ArrivalMinima minima, double? runwayElevationFt)
    {
        ArgumentNullException.ThrowIfNull(minima);
        if (minima.Kind == ArrivalMinimumKind.DecisionHeight)
        {
            return new MinimaHeightCheckResult(minima.AltitudeFt <= MaxDecisionHeightFt, null);
        }

        if (runwayElevationFt is not { } elevation)
        {
            return new MinimaHeightCheckResult(true, null);
        }

        var height = Math.Round(minima.AltitudeFt - elevation);
        return new MinimaHeightCheckResult(height is >= MinHeightFt and <= MaxHeightFt, height);
    }

    /// <summary>The check for a value that was typed, not spoken (the web entry, the
    /// <c>minima.set</c> command): the value is stored whatever the answer, so the result is
    /// only for a warning. Null when there is nothing to warn about - which includes "the
    /// elevation is not known" (the check is off, or no arrival runway).</summary>
    /// <param name="runwayElevationFt">The elevation for the plausibility band
    /// (<see cref="IArrivalRunwayElevation.ForMinimaCheckFt"/>: null with the option off).</param>
    /// <param name="knownElevationFt">The elevation whenever it is known
    /// (<see cref="IArrivalRunwayElevation.ElevationFt"/>): a DA/MDA at or below it warns with
    /// the option off too (2026-12-12).</param>
    public static MinimaHeightCheckResult? EntryCheck(ArrivalMinima minima, double? runwayElevationFt, double? knownElevationFt = null)
    {
        ArgumentNullException.ThrowIfNull(minima);
        if (BelowRunway(minima, knownElevationFt))
        {
            return new MinimaHeightCheckResult(false, Math.Round(minima.AltitudeFt - knownElevationFt!.Value));
        }

        if (runwayElevationFt is null)
        {
            return null;
        }

        var result = Check(minima, runwayElevationFt);
        return result.InRange ? null : result;
    }

    /// <summary>The warning of <see cref="EntryCheck"/> in plain English, for a command result
    /// ("Check the value: 263 ft is 100 ft above the runway (elevation 163 ft)."). Null when
    /// there is none.</summary>
    public static string? EntryWarning(ArrivalMinima minima, double? runwayElevationFt, double? knownElevationFt = null)
    {
        if (EntryCheck(minima, runwayElevationFt, knownElevationFt) is not { } result)
        {
            return null;
        }

        return result.HeightAboveRunwayFt is { } height
            ? string.Create(CultureInfo.InvariantCulture,
                $"Check the value: {minima.AltitudeFt:0} ft is {Math.Abs(height):0} ft {(height < 0 ? "below" : "above")} the runway (elevation {knownElevationFt ?? runwayElevationFt:0} ft).")
            : string.Create(CultureInfo.InvariantCulture,
                $"Check the value: {minima.AltitudeFt:0} ft is high for a decision height.");
    }
}
