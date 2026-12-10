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
    /// <summary>The elevation in feet. Null when the check is off
    /// (<c>briefing.minimaHeightCheckEnabled</c>), when no arrival airport is known, or when
    /// the lookup fails: the caller then does no height check.</summary>
    double? ForMinimaCheckFt();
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
    public static MinimaHeightCheckResult? EntryCheck(ArrivalMinima minima, double? runwayElevationFt)
    {
        ArgumentNullException.ThrowIfNull(minima);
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
    public static string? EntryWarning(ArrivalMinima minima, double? runwayElevationFt)
    {
        if (EntryCheck(minima, runwayElevationFt) is not { } result)
        {
            return null;
        }

        return result.HeightAboveRunwayFt is { } height
            ? string.Create(CultureInfo.InvariantCulture,
                $"Check the value: {minima.AltitudeFt:0} ft is {Math.Abs(height):0} ft {(height < 0 ? "below" : "above")} the runway (elevation {runwayElevationFt:0} ft).")
            : string.Create(CultureInfo.InvariantCulture,
                $"Check the value: {minima.AltitudeFt:0} ft is high for a decision height.");
    }
}
