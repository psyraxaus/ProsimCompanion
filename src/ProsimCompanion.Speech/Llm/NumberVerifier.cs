using System.Globalization;
using System.Text.RegularExpressions;

namespace ProsimCompanion.Speech.Llm;

/// <summary>One verification result: <paramref name="Ok"/> when every significant number in
/// the narrative traces to an allowed fact value; <paramref name="Offending"/> lists the
/// tokens that don't (in narrative order, duplicates preserved); <paramref name="Allowed"/>
/// echoes the allowed set for building the strict re-ask prompt.</summary>
public sealed record NumberCheck(
    bool Ok,
    IReadOnlyList<string> Offending,
    IReadOnlyList<double> Allowed);

/// <summary>
/// The conservative number guard shared by every LLM-styled composition (briefing, debrief):
/// a "significant" token — one containing a decimal point, or 3+ digits — must match an
/// allowed fact value within a small tolerance, or the narrative is rejected. One- and
/// two-digit integers (runway numbers, flap settings, ordinals) are deliberately not checked;
/// they false-positive far more than they catch. Callers own building the allowed set from
/// their fact type — this class knows nothing about facts.
/// </summary>
public static class NumberVerifier
{
    /// <summary>Match slack for float formatting drift (e.g. "110.3" vs 110.30) — well under
    /// any aeronautically meaningful difference.</summary>
    public const double Tolerance = 0.06;

    /// <summary>Checks every significant number in <paramref name="narrative"/> against
    /// <paramref name="allowed"/>.</summary>
    public static NumberCheck Check(string narrative, IReadOnlyList<double> allowed)
    {
        ArgumentNullException.ThrowIfNull(narrative);
        ArgumentNullException.ThrowIfNull(allowed);

        var offending = new List<string>();
        foreach (Match match in Regex.Matches(SplitVSpeedDigits(narrative), @"\d+(?:\.\d+)?"))
        {
            var token = match.Value;
            var significant = token.Contains('.', StringComparison.Ordinal)
                || token.Replace(".", "", StringComparison.Ordinal).Length >= 3;
            if (!significant)
            {
                continue;
            }

            var value = double.Parse(token, CultureInfo.InvariantCulture);
            // A whole-number token also matches a fact it rounds to either way (issue #177,
            // EGLL 2026-10-31: the debrief's "touchdown 127 knots" against a 126.5 kt fact
            // failed because Math.Round(126.5) is 126 — banker's rounding — while the template
            // itself said 127). The slack stays below one unit, so 7001 never passes for 7000.
            var slack = token.Contains('.', StringComparison.Ordinal) ? Tolerance : 0.5 + Tolerance;
            if (!allowed.Any(a => Math.Abs(a - value) <= slack))
            {
                offending.Add(token);
            }
        }

        return new NumberCheck(offending.Count == 0, offending, allowed);
    }

    /// <summary>The strict check of the short-line styling path (2026-12-10, EGLL→EFHK on
    /// rc.13: "ISA minus 13" must never be reworded to "minus 10" - two digits, which
    /// <see cref="Check"/> skips by design). Every number token of <paramref name="styled"/>,
    /// any length, must be a number of <paramref name="source"/>, and every number of the
    /// source must be in the styled line as digits: a number changed, added, dropped or written
    /// as words fails. <see cref="NumberCheck.Offending"/> lists the foreign tokens, then the
    /// missing ones as "missing N". A thousands separator ("1,000") reads as one number on
    /// both sides. Not for long narratives: there a small number in words is normal.</summary>
    public static NumberCheck CheckEvery(string styled, string source)
    {
        ArgumentNullException.ThrowIfNull(styled);
        ArgumentNullException.ThrowIfNull(source);

        var allowed = EveryNumber(source).Select(t => t.Value).ToList();
        var present = EveryNumber(styled).ToList();
        var offending = present
            .Where(p => !allowed.Any(a => Math.Abs(a - p.Value) <= ExactTolerance))
            .Select(p => p.Token)
            .ToList();
        offending.AddRange(allowed
            .Where(a => !present.Any(p => Math.Abs(a - p.Value) <= ExactTolerance))
            .Select(a => "missing " + a.ToString("0.####", CultureInfo.InvariantCulture))
            .Distinct());
        return new NumberCheck(offending.Count == 0, offending, allowed);
    }

    /// <summary>Equality for <see cref="CheckEvery"/>: the same number, with room only for
    /// the parse of its own digits.</summary>
    private const double ExactTolerance = 1e-9;

    private static IEnumerable<(string Token, double Value)> EveryNumber(string text)
        => Regex.Matches(Regex.Replace(text, @"(?<=\d),(?=\d{3}(?!\d))", ""), @"\d+(?:\.\d+)?")
            .Select(m => (m.Value, double.Parse(m.Value, CultureInfo.InvariantCulture)));

    /// <summary>"V1144" / "V2154" / "VR150" → "V1 144" / "V2 154" / "VR 150" (issue #177): a
    /// V-speed designator the model glued to its figure is not a four-digit number. Only the
    /// text handed to the digit scan is rewritten.</summary>
    public static string SplitVSpeedDigits(string narrative)
    {
        ArgumentNullException.ThrowIfNull(narrative);
        return Regex.Replace(narrative, @"\b([Vv])([12Rr])(\d{2,3})\b", "$1$2 $3");
    }

    /// <summary>The allowed set rendered for a strict re-ask prompt ("140, 110.3, …"),
    /// deduplicated after formatting.</summary>
    public static string DescribeAllowed(IReadOnlyList<double> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        return string.Join(", ", allowed
            .Select(a => a.ToString("0.##", CultureInfo.InvariantCulture))
            .Distinct());
    }
}
