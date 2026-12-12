using System.Globalization;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Checklists;

/// <summary>How a spoken fuel figure compares with the fuel on board.</summary>
/// <param name="SaidKg">The captain's figure in kilograms.</param>
/// <param name="FuelOnBoardKg">What the aircraft has.</param>
/// <param name="Agrees">True when the two are within <see cref="FuelQuantityAnswer.ToleranceKg"/>.</param>
public sealed record FuelFigureVerdict(double SaidKg, double FuelOnBoardKg, bool Agrees);

/// <summary>
/// A fuel figure as the answer to the "Fuel Quantity" line (LGTS 2026-12-12 on rc.16, Before
/// Start, FOB 9,600 kg: "Nine thousand six hundred kilograms loaded." was refused twice - the
/// line takes "checked"). With <c>speech.checklistFuelFigure</c> on, a figure within
/// <see cref="ToleranceKg"/> of the fuel on board is the line's "checked"; a figure outside
/// it gets "I see ... on board." and the line stays open. Pure.
/// </summary>
public static partial class FuelQuantityAnswer
{
    /// <summary>How far the spoken figure may be from the fuel on board.</summary>
    public const double ToleranceKg = 300;

    private const double KgPerLb = 0.45359237;

    [GeneratedRegex(@"\d+(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Figure();

    [GeneratedRegex(@"\b(?:tonnes?|tons?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TonneWord();

    [GeneratedRegex(@"\b(?:kilos?|kilograms?|kgs?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KiloWord();

    [GeneratedRegex(@"\b(?:pounds?|lbs?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PoundWord();

    /// <summary>True for the line this answer belongs to: the challenge "Fuel Quantity"
    /// (Cockpit Preparation and Before Start in the shipped files).</summary>
    public static bool IsFuelQuantityLine(ChecklistItemDefinition item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return CommandMatcher.Normalize(item.Say ?? "") == "fuel quantity";
    }

    /// <summary>The figure in <paramref name="heard"/> as kilograms: "nine thousand six
    /// hundred kilograms loaded" → 9600, "nine point six tonnes" → 9600, "twenty one thousand
    /// pounds" → 9525. Without a unit word a figure under 100 is tonnes and any other is
    /// kilograms. False when the words hold no figure, or more than one.</summary>
    public static bool TryParseKg(string? heard, out double kg)
    {
        kg = 0;
        if (string.IsNullOrWhiteSpace(heard))
        {
            return false;
        }

        // "nine decimal six" is written as "nine point six" is; a thousands comma goes.
        var digits = SpokenNumberText.ToDigits(heard.Replace(",", "", StringComparison.Ordinal));
        var figures = Figure().Matches(digits);
        if (figures.Count != 1
            || !double.TryParse(figures[0].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || value <= 0)
        {
            return false;
        }

        if (TonneWord().IsMatch(heard))
        {
            kg = value * 1000;
        }
        else if (PoundWord().IsMatch(heard))
        {
            kg = value * KgPerLb;
        }
        else if (KiloWord().IsMatch(heard))
        {
            kg = value;
        }
        else
        {
            kg = value < 100 ? value * 1000 : value;
        }

        return true;
    }

    /// <summary>The verdict for the captain's words, or null when they hold no fuel figure or
    /// the fuel on board is not known.</summary>
    public static FuelFigureVerdict? Check(string? heard, double? fuelOnBoardKg)
    {
        if (fuelOnBoardKg is not { } fob || !double.IsFinite(fob) || fob <= 0 || !TryParseKg(heard, out var said))
        {
            return null;
        }

        return new FuelFigureVerdict(said, fob, Math.Abs(said - fob) <= ToleranceKg);
    }

    /// <summary>The FO's line for a figure that does not agree: "I see nine thousand six
    /// hundred kilograms on board." - <paramref name="spokenFuelOnBoard"/> is the checklist's
    /// own {fuelQuantity} wording.</summary>
    public static string DisagreeText(string spokenFuelOnBoard) => $"I see {spokenFuelOnBoard} on board.";
}
