using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.Commands;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Checklists;

/// <summary>
/// The "Baro Reference" line of the Approach checklist while the First Officer's altimeter is
/// still on standard (EFRO 2026-12-13, 06:18:58Z: the Approach checklist ran at about 9,700 ft,
/// above the transition level, Approach had already given "QNH 1020", and the confirm callout
/// "Baro reference, {altimeter}, set" came out as "Baro reference, standard, set" - a "set"
/// for a value that is not the QNH). The rule is in code, not in the checklist file: the files
/// are the user's own (ADR-0007), and an edited copy would never get a changed callout. The
/// Descent checklist keeps its line - there standard is right. Pure.
/// </summary>
public static class ApproachBaroReference
{
    /// <summary>The <c>altimeter</c> value of a <c>checklist.voice.item</c> event on standard.</summary>
    public const string AltimeterStd = "std";

    /// <summary>True for the challenge "Baro Reference", in any checklist.</summary>
    public static bool IsBaroReferenceLine(ChecklistItemDefinition item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return CommandMatcher.Normalize(item.Say ?? "") == "baro reference";
    }

    /// <summary>True for that line in the Approach checklist, the one this rule changes.</summary>
    public static bool IsApproachLine(string? checklistName, ChecklistItemDefinition item)
        => IsBaroReferenceLine(item)
            && string.Equals(checklistName?.Trim(), "Approach", StringComparison.OrdinalIgnoreCase);

    /// <summary>What the First Officer says in place of the confirm callout on standard: with
    /// the destination QNH when one is known, the digits as <c>{qnh}</c> reads them.</summary>
    public static string StandardConfirm(double? destinationQnhHpa)
        => destinationQnhHpa is { } hpa && double.IsFinite(hpa) && hpa is >= 900 and <= 1100
            ? $"Baro reference standard. QNH {SpokenValueFormatting.Altimeter(std: false, hpaMode: true, hpa, inches: 0)} at transition."
            : "Baro reference standard. QNH at transition.";

    /// <summary>The <c>altimeter</c> field of the event: <c>"std"</c>, the hPa value, or null
    /// when the altimeter has not been read yet.</summary>
    public static object? AltimeterField(bool? std, double hpa)
        => std switch
        {
            null => null,
            true => AltimeterStd,
            false => (int)Math.Round(hpa),
        };
}

/// <summary>The QNH at the destination, for a line that names it before it is set.</summary>
public interface IDestinationQnh
{
    /// <summary>The QNH in hPa, or null when none is known.</summary>
    double? Hpa();
}

/// <summary>
/// The destination QNH off the Flight Status weather card that shows the OFP's destination
/// (the local card from the descent onward, the second card before) - its METAR, with the QNH
/// of an ATIS broadcast over it when one was heard. The same reading the transition reminder
/// takes; that service is not touched. A QNH that ATC gave in a clearance is not kept anywhere
/// in the app and is not read here (owner decision 2026-12-14).
/// </summary>
public sealed class HeroWeatherDestinationQnh : IDestinationQnh
{
    private readonly HeroWeatherStore _weather;
    private readonly OfpStore _ofp;

    public HeroWeatherDestinationQnh(HeroWeatherStore weather, OfpStore ofp)
    {
        ArgumentNullException.ThrowIfNull(weather);
        ArgumentNullException.ThrowIfNull(ofp);
        _weather = weather;
        _ofp = ofp;
    }

    public double? Hpa()
    {
        var destination = _ofp.Current?.DestinationIcao?.Trim();
        if (string.IsNullOrEmpty(destination))
        {
            return null;
        }

        var snapshot = _weather.Snapshot();
        foreach (var card in new[] { snapshot.Local, snapshot.Second })
        {
            if (card.Status == WxProbeStatus.Found && string.Equals(card.Icao, destination, StringComparison.OrdinalIgnoreCase))
            {
                return card.Facts.QnhHpa;
            }
        }

        return null;
    }
}
