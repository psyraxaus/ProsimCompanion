using System.Text.RegularExpressions;

namespace ProsimCompanion.Core.Airports.Taxi;

public enum TaxiRouteTokenKind
{
    Taxiway,
    Runway,
}

/// <summary>One part of a taxi route: a taxiway name ("A4") or a runway designator ("28",
/// "22L" - without the "RWY").</summary>
public sealed record TaxiRouteToken(TaxiRouteTokenKind Kind, string Text);

/// <summary>SayIntentions' <c>taxi_route</c> text in parts.</summary>
/// <param name="Text">The text as SayIntentions wrote it, trimmed.</param>
public sealed record TaxiRoute(string Text, IReadOnlyList<TaxiRouteToken> Tokens)
{
    /// <summary>The taxiway names in route order.</summary>
    public IReadOnlyList<string> Taxiways => [.. Tokens.Where(t => t.Kind == TaxiRouteTokenKind.Taxiway).Select(t => t.Text)];

    /// <summary>The runway the route starts on, when its first part is a runway. On arrival
    /// this is the runway being vacated ("RWY04L, WM, WL ..." during the landing rollout).</summary>
    public string? LeadingRunway => Tokens.Count > 1 && Tokens[0].Kind == TaxiRouteTokenKind.Runway ? Tokens[0].Text : null;

    /// <summary>The runway the route ends at, when its last part is a runway: the holding
    /// point of the departure runway ("... A6, RWY34").</summary>
    public string? TrailingRunway => Tokens.Count > 0 && Tokens[^1].Kind == TaxiRouteTokenKind.Runway ? Tokens[^1].Text : null;
}

/// <summary>
/// Reads SayIntentions' <c>current_flight.taxi_route</c> (2026-12-13), a field that is not in
/// the SayIntentions documentation: taxiway names and runway parts, comma separated - on
/// 2026-12-12 "C, A4, A, RWY28, A6, RWY34" (LGTS, departure) and
/// "RWY04L, WM, WL, W, G, PG, RWY22L, ZG, VG, AC" (EFHK, in the landing rollout). Pure.
/// </summary>
public static partial class TaxiRouteParser
{
    /// <summary>The route in parts, or null for no text or a text with no part in it.</summary>
    public static TaxiRoute? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var tokens = new List<TaxiRouteToken>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = AirportTaxiNetwork.NormalizeName(part);
            if (name.Length == 0)
            {
                continue;
            }

            var runway = RunwayPart().Match(name);
            tokens.Add(runway.Success && RunwayLocator.NormalizeIdent(runway.Groups["id"].Value) is { } designator
                ? new TaxiRouteToken(TaxiRouteTokenKind.Runway, designator)
                : new TaxiRouteToken(TaxiRouteTokenKind.Taxiway, name));
        }

        return tokens.Count == 0 ? null : new TaxiRoute(text.Trim(), tokens);
    }

    [GeneratedRegex(@"^RWY ?(?<id>\d{1,2}[LRC]?)$", RegexOptions.CultureInvariant)]
    private static partial Regex RunwayPart();
}

/// <summary>Runway designators as names: both ends of one runway, and the runways an ATC line
/// names. Pure.</summary>
public static partial class TaxiRunwayNames
{
    private static readonly Dictionary<string, char> DigitWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = '0', ["one"] = '1', ["two"] = '2', ["three"] = '3', ["tree"] = '3', ["four"] = '4', ["five"] = '5',
        ["fife"] = '5', ["six"] = '6', ["seven"] = '7', ["eight"] = '8', ["nine"] = '9', ["niner"] = '9',
    };

    /// <summary>The other end of a runway: "22L" for "04R", "28" for "10", "09C" for "27C".
    /// Null when the text is no runway designator.</summary>
    public static string? Reciprocal(string? designator)
    {
        if (RunwayLocator.NormalizeIdent(designator) is not { Length: >= 2 } id
            || !int.TryParse(id.AsSpan(0, 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            || number is < 1 or > 36)
        {
            return null;
        }

        var side = id.Length > 2 ? id[2] : '\0';
        if (id.Length > 3 || (side != '\0' && side is not ('L' or 'R' or 'C')))
        {
            return null;
        }

        var other = ((number + 17) % 36) + 1;
        var otherSide = side switch
        {
            'L' => "R",
            'R' => "L",
            'C' => "C",
            _ => "",
        };
        return other.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + otherSide;
    }

    /// <summary>True when the two designators name the same runway: the same end, or the two
    /// ends (SayIntentions wrote "RWY22L" on 2026-12-12 where Helsinki Ground said "hold short
    /// of runway 04R"). The network decides when it has the runway; else the arithmetic.</summary>
    public static bool SameRunway(string? a, string? b, AirportTaxiNetwork? network = null)
    {
        if (RunwayLocator.NormalizeIdent(a) is not { } first || RunwayLocator.NormalizeIdent(b) is not { } second)
        {
            return false;
        }

        if (string.Equals(first, second, StringComparison.Ordinal))
        {
            return true;
        }

        if (network?.RunwayOf(first) is { } runway)
        {
            return runway.Has(second);
        }

        return string.Equals(Reciprocal(first), second, StringComparison.Ordinal);
    }

    /// <summary>The designator to SAY for a runway of the route: ATC's, when the ATC line
    /// names an end of the same runway; else the route's own.</summary>
    public static string SpokenDesignator(string routeDesignator, string? atcText, AirportTaxiNetwork? network = null)
    {
        ArgumentNullException.ThrowIfNull(routeDesignator);
        foreach (var named in InAtcLine(atcText))
        {
            if (SameRunway(routeDesignator, named, network))
            {
                return named;
            }
        }

        return RunwayLocator.NormalizeIdent(routeDesignator) ?? routeDesignator;
    }

    /// <summary>The runways an ATC line names, in order, as designators: "hold-short-of
    /// runway 04R" gives "04R", "cross-runway zero-four-right" "04R", "cross runway two eight"
    /// "28".</summary>
    public static IReadOnlyList<string> InAtcLine(string? atcText)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return [];
        }

        var found = new List<string>();
        foreach (Match match in RunwayMention().Matches(atcText))
        {
            var digits = string.Concat(DigitPart().Matches(match.Groups["number"].Value)
                .Select(d => d.Value.Length == 1 && char.IsDigit(d.Value[0]) ? d.Value[0] : DigitWords.GetValueOrDefault(d.Value, '?')));
            var side = match.Groups["side"].Value.ToUpperInvariant() switch
            {
                "L" or "LEFT" => "L",
                "R" or "RIGHT" => "R",
                "C" or "CENTER" or "CENTRE" => "C",
                _ => "",
            };
            if (digits.Length is 1 or 2 && !digits.Contains('?', StringComparison.Ordinal)
                && RunwayLocator.NormalizeIdent(digits + side) is { } designator
                && Reciprocal(designator) is not null)
            {
                found.Add(designator);
            }
        }

        return found;
    }

    [GeneratedRegex(
        @"\brunway[\s-]+(?<number>(?:(?:zero|one|two|three|tree|four|five|fife|six|seven|eight|niner|nine|\d)[\s-]?){1,2})[\s-]?(?<side>left|right|cent(?:er|re)|[LRC])?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunwayMention();

    [GeneratedRegex(@"zero|one|two|three|tree|four|five|fife|six|seven|eight|niner|nine|\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DigitPart();
}
