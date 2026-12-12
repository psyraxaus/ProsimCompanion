using System.Text.RegularExpressions;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Speech;

namespace ProsimCompanion.Speech.Taxi;

/// <summary>
/// The First Officer's sentences about SayIntentions' taxi route (2026-12-13). Pure. Taxiway
/// names come from the one phraseology table ("A4" is "Alpha four", "WM" is "Whiskey Mike"),
/// runways from <see cref="SpokenText.RunwayOrNull"/>. A name the scenery does not have is
/// said like any other: the route is SayIntentions', not ours to correct.
/// </summary>
public static partial class TaxiRouteLine
{
    public const string NoRoute = "No taxi route from SayIntentions yet.";

    private static readonly string[] Numbers =
        ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];

    /// <summary>"via Charlie, Alpha four, Alpha, cross runway two eight, Alpha six to holding
    /// point three four". The runway being vacated is not said; null when nothing is left.</summary>
    public static string? Clause(TaxiRouteTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var parts = Parts(trace, 0);
        var target = trace.Target.Kind switch
        {
            TaxiTargetKind.HoldingPoint => $"to holding point {Runway(trace.Target.Text)}",
            TaxiTargetKind.Gate => $"to {trace.Target.Text}",
            _ => null,
        };
        return parts.Count == 0 ? target is null ? null : target
            : $"via {string.Join(", ", parts)}{(target is null ? "" : " " + target)}";
    }

    /// <summary>The departure briefing's sentence; null when there is nothing to say.</summary>
    public static string? Briefing(TaxiRouteTrace trace)
        => Clause(trace) is { } clause ? $"SayIntentions expects taxi {clause} - Ground will confirm." : null;

    /// <summary>The answer to "what's our taxi route".</summary>
    public static string OnRequest(TaxiRouteTrace? trace)
        => trace is not null && Clause(trace) is { } clause ? $"Taxi {clause}." : NoRoute;

    /// <summary>What the First Officer adds after the taxi clearance was read back: what
    /// comes after the runway ATC told us to hold short of, a runway the route crosses that
    /// ATC did not name, and the length. When the clearance said everything, the length
    /// only; null when there is no length either.</summary>
    /// <param name="atcText">The clearance as ATC said it.</param>
    /// <param name="lengthM">The route's length (SayIntentions' own path when it has one).</param>
    public static string? AfterClearance(TaxiRouteTrace trace, string? atcText, int lengthM)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var about = About(lengthM);
        var targetWord = trace.Target.Kind switch
        {
            TaxiTargetKind.HoldingPoint => "the holding point",
            TaxiTargetKind.Gate => "the gate",
            _ => null,
        };

        // The runway ATC told us to hold short of, where the route goes on after it.
        var holdShort = HoldShortRunway(atcText);
        if (holdShort is not null)
        {
            for (var i = 0; i < trace.Route.Tokens.Count; i++)
            {
                var token = trace.Route.Tokens[i];
                if (token.Kind != TaxiRouteTokenKind.Runway || !TaxiRunwayNames.SameRunway(token.Text, holdShort)
                    || Use(trace, token.Text) is not { } use)
                {
                    continue;
                }

                var after = Parts(trace, i + 1);
                if (after.Count == 0 && targetWord is null)
                {
                    break;
                }

                var first = use.Kind == TaxiRunwayUseKind.Backtrack ? "After the backtrack" : "After the crossing";
                var rest = after.Count == 0 ? $"it's {targetWord}"
                    : $"it's {string.Join(", ", after)}{(targetWord is null ? "" : " to " + targetWord)}";
                return about is null ? $"{first} {rest}." : $"{first} {rest}, {about} in all.";
            }
        }

        // A runway inside the route that the clearance did not name.
        var named = TaxiRunwayNames.InAtcLine(atcText);
        var unnamed = trace.RunwayUses
            .Where(u => !named.Any(n => TaxiRunwayNames.SameRunway(n, u.RouteDesignator)))
            .Select(u => $"{(u.Kind == TaxiRunwayUseKind.Backtrack ? "backtracks" : "crosses")} runway {Runway(u.Designator)}")
            .ToList();
        var length = about is null ? null
            : targetWord is null ? $"{Capital(about)} of taxi." : $"{Capital(about)} to {targetWord}.";
        return unnamed.Count == 0 ? length
            : $"That route {string.Join(" and ", unnamed)}.{(length is null ? "" : " " + length)}";
    }

    /// <summary>"about two kilometres", "about one and a half kilometres", "about six hundred
    /// metres"; null under 150 m (nothing worth a sentence).</summary>
    public static string? About(int lengthM)
    {
        if (lengthM < 150)
        {
            return null;
        }

        if (lengthM < 950)
        {
            return $"about {Numbers[Math.Clamp((int)Math.Round(lengthM / 100.0), 2, 9)]} hundred metres";
        }

        var halves = (int)Math.Round(lengthM / 500.0, MidpointRounding.AwayFromZero);
        var whole = halves / 2;
        var number = whole < Numbers.Length ? Numbers[whole] : whole.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return halves % 2 == 1 ? $"about {number} and a half kilometres"
            : whole == 1 ? "about one kilometre"
            : $"about {number} kilometres";
    }

    /// <summary>A taxiway name as said: a designator is spelled ("A4", "WM", "Y12"); a word
    /// ("LINK 42") is left to the voice.</summary>
    public static string Taxiway(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Designator().IsMatch(name) ? Phraseology.Spell(name, " ") : name;
    }

    private static string Runway(string designator) => SpokenText.RunwayOrNull(designator) ?? designator;

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static TaxiRunwayUse? Use(TaxiRouteTrace trace, string routeDesignator)
        => trace.RunwayUses.FirstOrDefault(u => u.RouteDesignator == routeDesignator);

    /// <summary>The route from one part on, as said: taxiway names, "cross runway two eight",
    /// "backtrack runway two eight". Not the runway vacated, not the runway of the target.</summary>
    private static List<string> Parts(TaxiRouteTrace trace, int from)
    {
        var parts = new List<string>();
        for (var i = from; i < trace.Route.Tokens.Count; i++)
        {
            var token = trace.Route.Tokens[i];
            if (token.Kind == TaxiRouteTokenKind.Taxiway)
            {
                parts.Add(Taxiway(token.Text));
            }
            else if (Use(trace, token.Text) is { } use
                && !(i == 0 && trace.VacatedRunway is not null)
                && !(i == trace.Route.Tokens.Count - 1 && trace.Target.Kind == TaxiTargetKind.HoldingPoint))
            {
                parts.Add($"{(use.Kind == TaxiRunwayUseKind.Backtrack ? "backtrack" : "cross")} runway {Runway(use.Designator)}");
            }
        }

        return parts;
    }

    private static string? HoldShortRunway(string? atcText)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return null;
        }

        var match = HoldShort().Match(atcText);
        return match.Success ? TaxiRunwayNames.InAtcLine(atcText[match.Index..]) is { Count: > 0 } named ? named[0] : null : null;
    }

    [GeneratedRegex(@"^[A-Z]{1,3}\d{0,3}[A-Z]?$", RegexOptions.CultureInvariant)]
    private static partial Regex Designator();

    [GeneratedRegex(@"\bhold(?:ing)?[\s-]+short\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HoldShort();
}
