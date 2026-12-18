using System.Globalization;
using ProsimCompanion.Core.Diagnostics.Ecam;

namespace ProsimCompanion.Web.Components.Diagnostics;

/// <summary>
/// The one place a <see cref="DiagState"/> becomes a CSS class, and the small text rules the
/// ECAM pages share (uptime cells, dotted action lines, the version split). No Razor file
/// carries a colour: the six hexes live in diagnostics.css under the <c>st-*</c> classes
/// this map names, so a colour change is one CSS edit and this map is testable.
/// </summary>
public static class EcamPresentation
{
    /// <summary>The 720×640 drawing area the pages are laid out for.</summary>
    public const int StageWidth = 720;
    public const int StageHeight = 640;

    /// <summary>State → the <c>st-*</c> class that sets <c>--st</c> (border and text colour).</summary>
    public static string StateClass(DiagState state) => state switch
    {
        DiagState.Normal => "st-normal",
        DiagState.Caution => "st-caution",
        DiagState.Warning => "st-warning",
        DiagState.NotApplicable => "st-na",
        _ => "st-nodata",
    };

    /// <summary>The class for a node, or NoData's when the node is missing.</summary>
    public static string NodeClass(DiagPage page, string id) => StateClass(page.NodeOrNoData(id).State);

    /// <summary>A readout's class: green when present, amber (XX) when not.</summary>
    public static string ReadoutClass(string? text) => text is null ? "st-nodata" : "st-normal";

    /// <summary>A readout's text, or the amber XX token when nothing reported it.</summary>
    public static string ReadoutText(string? text) => text ?? EcamTokens.NoData;

    /// <summary>"0.8.0-" and "RC.10" from "0.8.0-rc.10"; the whole version and "" without a dash.</summary>
    public static (string Main, string Tag) VersionParts(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return (EcamTokens.NoData, "");
        }

        var dash = version.IndexOf('-', StringComparison.Ordinal);
        return dash < 0
            ? (version.ToUpperInvariant(), "")
            : (version[..(dash + 1)].ToUpperInvariant(), version[(dash + 1)..].ToUpperInvariant());
    }

    /// <summary>"02" and "14" for an uptime of 2 h 14 min (hours are not capped at 24).</summary>
    public static (string Hours, string Minutes) UptimeParts(TimeSpan uptime)
        => (((int)uptime.TotalHours).ToString("00", CultureInfo.InvariantCulture), uptime.Minutes.ToString("00", CultureInfo.InvariantCulture));

    /// <summary>HH:mm in the browser's local time is not known server-side; the STATUS page
    /// shows the server's local clock, which is the sim PC's, which is what the pilot has.</summary>
    public static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"- WOL MAGIC PKT ........ SENT 00:42": the label, a dotted leader to a fixed
    /// column, the value. Width is in characters of the mono face.</summary>
    public static string DottedAction(DiagAction action, int width = 34)
    {
        ArgumentNullException.ThrowIfNull(action);
        var label = "- " + action.Label.ToUpperInvariant() + " ";
        var value = " " + action.Value.ToUpperInvariant();
        var dots = Math.Max(2, width - label.Length - value.Length);
        return label + new string('.', dots) + value;
    }

    /// <summary>Letters in one line of a caution title in the STATUS page's left column. The
    /// column is 404 px (24 to 428, the divider is at 440); a 15 px letter is 8.7 px in the
    /// page's face and 9.6 px in the widest fallback face, so 42 letters fit in both.</summary>
    public const int CautionTitleChars = 42;

    /// <summary>Letters in one action line (13 px, 386 px from the 18 px indent: 7.3 px a
    /// letter, 8.1 px in the fallback face).</summary>
    public const int CautionActionChars = 46;

    /// <summary>Word wrap for the mono face: lines of at most <paramref name="width"/>
    /// letters, each line after the first led by <paramref name="indent"/> spaces. A word
    /// longer than a line is cut. Never an empty list.</summary>
    public static IReadOnlyList<string> Wrap(string text, int width, int indent = 2)
    {
        ArgumentNullException.ThrowIfNull(text);
        width = Math.Max(8, width);
        indent = Math.Clamp(indent, 0, width / 2);
        var lines = new List<string>();
        var current = new System.Text.StringBuilder();
        var lead = "";

        void Flush()
        {
            lines.Add(current.ToString().TrimEnd());
            current.Clear();
            lead = new string(' ', indent);
        }

        foreach (var rawWord in text.Split(' '))
        {
            var word = rawWord;
            while (true)
            {
                // Spaces of the source stay (the three between system and title) while the line has room.
                var candidate = current.Length == 0 ? lead + word : current + " " + word;
                if (candidate.Length <= width)
                {
                    current.Clear().Append(candidate);
                    break;
                }

                if (current.ToString().Trim().Length > 0)
                {
                    Flush();
                    continue;
                }

                // One word longer than a line: cut it.
                var room = width - lead.Length;
                current.Clear().Append(lead).Append(word, 0, room);
                word = word[room..];
                Flush();
            }
        }

        if (current.ToString().Trim().Length > 0 || lines.Count == 0)
        {
            lines.Add(current.ToString().TrimEnd());
        }

        return lines;
    }

    /// <summary>The STATUS page's left column as positioned lines. A long title or action
    /// wraps inside the column and the lines below move down by the wrapped line count (owner
    /// report 2026-12-19: long lines ran across the divider into the right column). The list
    /// is in the snapshot's order, warnings first, so the top items always show; when a line
    /// would start below <paramref name="maxY"/> the list is cut and ends with a "MORE" line
    /// (with the count of cautions not shown at all).</summary>
    public static CautionLayout LayoutCautions(IReadOnlyList<DiagCaution> cautions, int left, int top, int maxY)
    {
        ArgumentNullException.ThrowIfNull(cautions);
        var all = new List<(CautionLine Line, int Index, int Step)>();
        var y = top;
        for (var i = 0; i < cautions.Count; i++)
        {
            var caution = cautions[i];
            var titleClass = "grp-ttl " + CautionClass(caution);
            var title = Wrap(caution.System.ToUpperInvariant() + "   " + caution.Title.ToUpperInvariant(), CautionTitleChars);
            for (var n = 0; n < title.Count; n++)
            {
                var step = n == title.Count - 1 ? 24 : 18;
                all.Add((new CautionLine(title[n], titleClass, left, y, n == 0), i, step));
                y += step;
            }

            var actionClass = "act " + (caution.Severity == DiagState.Normal ? "c-green" : "c-cyan");
            foreach (var action in caution.Actions)
            {
                var lines = Wrap(DottedAction(action), CautionActionChars);
                for (var n = 0; n < lines.Count; n++)
                {
                    var step = n == lines.Count - 1 ? 22 : 16;
                    all.Add((new CautionLine(lines[n], actionClass, left + 18, y, false), i, step));
                    y += step;
                }
            }

            y += 14;
        }

        if (all.Count == 0 || all[^1].Line.Top <= maxY)
        {
            return new CautionLayout([.. all.Select(l => l.Line)], 0, false);
        }

        // Cut: the "MORE" line needs a place that starts at or above maxY.
        var kept = all.TakeWhile(l => l.Line.Top <= maxY).ToList();
        var cueTop = top;
        while (kept.Count > 0)
        {
            cueTop = kept[^1].Line.Top + kept[^1].Step;
            if (cueTop <= maxY)
            {
                break;
            }

            kept.RemoveAt(kept.Count - 1);
            cueTop = top;
        }

        var hidden = cautions.Count - kept.Where(l => l.Line.IsTitleStart).Select(l => l.Index).Distinct().Count();
        var cue = hidden > 0
            ? "+" + hidden.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + EcamTokens.More
            : EcamTokens.More;
        return new CautionLayout([.. kept.Select(l => l.Line), new CautionLine(cue, "grp-ttl more-cue", left, cueTop, false)], hidden, true);
    }

    /// <summary>The DIAG state class of a caution title (green notes stay green).</summary>
    public static string CautionClass(DiagCaution caution) => StateClass(caution.Severity);

    /// <summary>Upper-case with the ASCII arrow kept (the route row).</summary>
    public static string Upper(string? text) => (text ?? "").ToUpperInvariant();

    /// <summary>Gauge geometry: a 270° arc from 7 o'clock clockwise to 5 o'clock. Returns the
    /// needle tip for <paramref name="value"/> and the start angle of the red segment, all in
    /// SVG user units for a 78×66 box with centre (39, 40) and radius 30.</summary>
    public static GaugeGeometry Gauge(DiagGauge gauge)
    {
        ArgumentNullException.ThrowIfNull(gauge);
        var span = gauge.Max - gauge.Min;
        double Fraction(double v) => span <= 0 ? 0 : Math.Clamp((v - gauge.Min) / span, 0, 1);
        var warnFraction = Fraction(gauge.WarningAt);
        var valueFraction = gauge.Value is { } v ? Fraction(v) : 0;
        return new GaugeGeometry(
            ArcPath(0, 1, 30),
            warnFraction < 1 ? ArcPath(warnFraction, 1, 30) : null,
            gauge.Value is null ? null : Point(valueFraction, 24),
            gauge.Value is { } val ? val.ToString(val >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture) : EcamTokens.NoData,
            StateClass(gauge.ValueState));
    }

    private const double Cx = 39;
    private const double Cy = 40;

    private static (double X, double Y) Point(double fraction, double radius)
    {
        // 135° (7 o'clock) sweeping clockwise through 270° to 45° (5 o'clock).
        var angle = (135 + 270 * fraction) * Math.PI / 180;
        return (Math.Round(Cx + radius * Math.Cos(angle), 1), Math.Round(Cy + radius * Math.Sin(angle), 1));
    }

    private static string ArcPath(double from, double to, double radius)
    {
        var (x1, y1) = Point(from, radius);
        var (x2, y2) = Point(to, radius);
        var large = (to - from) * 270 > 180 ? 1 : 0;
        return string.Create(CultureInfo.InvariantCulture, $"M{x1} {y1} A{radius} {radius} 0 {large} 1 {x2} {y2}");
    }

    /// <summary>A memo-strip value with an optional small cyan qualifier ("02 H 14" → "02", "H 14").</summary>
    public static string Or(string? text, string fallback) => string.IsNullOrWhiteSpace(text) ? fallback : text;

    /// <summary>The nav badge: the amber count, or null when nothing is up.</summary>
    public static string? BadgeText(DiagMemo memo)
    {
        ArgumentNullException.ThrowIfNull(memo);
        return memo.CautionCount > 0 ? memo.CautionCount.ToString(CultureInfo.InvariantCulture) : null;
    }
}

/// <summary>One positioned line of the STATUS page's caution column.</summary>
/// <param name="Text">The line as printed (a wrapped line starts with its indent).</param>
/// <param name="CssClass">The classes beside <c>abs</c>.</param>
/// <param name="Left">Stage x, px.</param>
/// <param name="Top">Stage y, px.</param>
/// <param name="IsTitleStart">True for the first line of a caution's title.</param>
public sealed record CautionLine(string Text, string CssClass, int Left, int Top, bool IsTitleStart);

/// <summary>The caution column laid out (<see cref="EcamPresentation.LayoutCautions"/>).</summary>
/// <param name="Lines">The lines to draw; the last one is the "MORE" line when <paramref name="Clipped"/>.</param>
/// <param name="HiddenCautions">Cautions with no line on the page.</param>
/// <param name="Clipped">True when something was cut.</param>
public sealed record CautionLayout(IReadOnlyList<CautionLine> Lines, int HiddenCautions, bool Clipped);

/// <summary>Drawing data for one <c>EcamGauge</c>.</summary>
/// <param name="ArcPath">The full green arc.</param>
/// <param name="WarningArcPath">The red segment from the warning threshold, or null when the
/// threshold sits at or beyond the maximum.</param>
/// <param name="Needle">The needle tip, or null for no value (the needle is not drawn).</param>
/// <param name="ValueText">The value as printed under the needle, or XX.</param>
/// <param name="ValueClass">The <c>st-*</c> class of the value text.</param>
public sealed record GaugeGeometry(string ArcPath, string? WarningArcPath, (double X, double Y)? Needle, string ValueText, string ValueClass);
