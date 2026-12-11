using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Gate;

/// <summary>A gate reference as it appears in gate.select payloads/candidates.</summary>
public sealed record GsxGateRef(string? UiName, string? Gate, int? Number, string? BglName)
{
    /// <summary>The token to resend on the disambiguation retry (bglName preferred).</summary>
    public string? ResendToken => BglName ?? UiName ?? Gate;

    public static GsxGateRef Parse(JsonObject node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return new GsxGateRef(
            GsxFrame.ReadString(node["uiName"]),
            GsxFrame.ReadString(node["gate"]),
            GsxFrame.ReadInt(node["number"]),
            GsxFrame.ReadString(node["bglName"]));
    }
}

/// <summary>Which rule of <see cref="GsxGateResolver.MatchReadback"/> confirmed a gate request.</summary>
public enum GsxReadbackRule
{
    Token,
    Number,
    NumberAndSuffix,
    GsxName,
}

/// <summary>The arrival gate GSX accepted (gate.select ok, or the pick in its own position
/// menu) and that still stands. <see cref="GsxName"/> is GSX's own name for it from the
/// gate.select payload ("Gate C 29"), when it sent one.</summary>
public sealed record GsxAssignedGate(string Requested, string? GsxName, int? Number);

/// <summary>Read-only view of the standing arrival-gate assignment — the seam the question
/// catalogue asks before it takes GSX's parking-change menu for an unknown parking.</summary>
public interface IGsxAssignedGateSource
{
    /// <summary>Null when no assignment stands (idle, armed, failed, cancelled).</summary>
    GsxAssignedGate? AssignedGate { get; }

    /// <summary>
    /// GSX anchored itself on a stand with the SAME NUMBER as the requested gate and another
    /// suffix ("Change Facility [… Gate 36B with Safedock©]" for our W36 — EFHK 2026-10-11,
    /// issue #156, where the request itself had failed <c>not_found</c>): the request adopts
    /// it as its assignment, so no parking conflict is raised for a stand GSX chose for us.
    /// False when no request stands, the facility is another stand, or the gate is already
    /// confirmed by the readback.
    /// </summary>
    bool TryAdoptFacility(string facility);

    /// <summary>
    /// GSX names a stand while an arrival request stands without an assignment (LGTS
    /// 2026-12-11: the pilot picked Gate 10B in GSX at 05:41Z; the app kept its own request,
    /// sent it three more times after landing and the FO reported a parking problem at the
    /// right stand). The same stand as the request = the request is fulfilled. Another stand
    /// = the pilot's own pick: it wins, the request is cancelled and never sent again.
    /// False when no unfulfilled arrival request stands or the text names no stand - then
    /// the caller's own rules apply.
    /// </summary>
    /// <param name="gsxStand">GSX's text: the "Change Facility [...]" facility or the gate session.</param>
    bool TryYieldTo(string gsxStand) => false;
}

/// <summary>
/// Pure gate-selection logic: normalization, disambiguation candidate picking, the SetGate_*
/// readback letter map, and nearest-name suggestions. See docs/integrations/gsx-remote-api.md §6.
/// </summary>
public static class GsxGateResolver
{
    /// <summary>Strip non-alphanumerics, uppercase — the comparison form for all gate tokens.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }
        return builder.ToString();
    }

    /// <summary>
    /// Picks the single unambiguous candidate for a disambiguation retry: exact normalized match
    /// on uiName or gate first; else a unique normalized suffix match on gate (falling back to
    /// uiName). Null when no unique candidate exists (fail with the candidate list).
    /// </summary>
    public static GsxGateRef? PickUniqueCandidate(IReadOnlyList<GsxGateRef> candidates, string requestedGate)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var requested = Normalize(requestedGate);
        if (requested.Length == 0)
        {
            return null;
        }

        var exact = candidates
            .Where(c => Normalize(c.UiName) == requested || Normalize(c.Gate) == requested)
            .ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }
        if (exact.Count > 1)
        {
            return null;
        }

        var suffix = candidates
            .Where(c =>
            {
                var token = Normalize(c.Gate);
                if (token.Length == 0)
                {
                    token = Normalize(c.UiName);
                }
                return token.Length > 0 && token.EndsWith(requested, StringComparison.Ordinal);
            })
            .ToList();
        return suffix.Count == 1 ? suffix[0] : null;
    }

    /// <summary>
    /// Formats the SetGate_* readback LVARs into a display gate, or null when unassigned.
    /// Name is the SDK parking enum (GSX manual 4.1.2 p.109): 1 = PARKING, 2..9 = N / NE / E /
    /// SE / S / SW / W / NW PARKING, 10 = GATE, 11 = DOCK, 12..37 = GATE_A..Z (the manual
    /// prints "18 = GATE_H"; H is 19 by the sequence). GATE_A..Z read "{Letter}{n}" ("C29"),
    /// the others "{Name} {n}" ("Gate 7", "N Parking 12", "Dock 3"). Suffix follows the same
    /// enum: 12..37 append the letter ("546R"), 0 = none. −1 on ANY of the three is GSX's
    /// "no gate selected yet" default, and Name 0 (NONE) names nothing: both give null.
    /// </summary>
    public static string? FormatReadback(int name, int number, int suffix)
    {
        if (name <= 0 || number < 0 || suffix < 0)
        {
            return null;
        }

        var suffixText = suffix is >= 12 and <= 37 ? ((char)('A' + (suffix - 12))).ToString() : "";
        if (name is >= 12 and <= 37)
        {
            var letter = (char)('A' + (name - 12));
            return string.Create(CultureInfo.InvariantCulture, $"{letter}{number}{suffixText}");
        }

        var label = name switch
        {
            1 => "Parking",
            2 => "N Parking",
            3 => "NE Parking",
            4 => "E Parking",
            5 => "SE Parking",
            6 => "S Parking",
            7 => "SW Parking",
            8 => "W Parking",
            9 => "NW Parking",
            10 => "Gate",
            11 => "Dock",
            _ => null,
        };
        return label is null ? null : string.Create(CultureInfo.InvariantCulture, $"{label} {number}{suffixText}");
    }

    /// <summary>
    /// Whether the SetGate_* readback confirms the gate request, and by which rule; null when
    /// it does not. Four rules, no more:
    /// <list type="bullet">
    /// <item><see cref="GsxReadbackRule.Token"/> — the normalized readback equals the normalized
    /// requested token ("D5" / "D5").</item>
    /// <item><see cref="GsxReadbackRule.Number"/> — the request was a plain number and the
    /// readback's number equals it. When the readback carries a GATE LETTER and GSX's own name
    /// for the accepted gate is known, the readback must ALSO be the tail of that name (the
    /// GsxName rule): a request "29" that GSX accepted as "Gate C 29" is not confirmed by a
    /// readback "D29" (review 2026-12-08). A readback without a letter ("Parking 546", "Gate
    /// 43", "Dock 3") has no letter that can be wrong, and GSX's word for the facility need
    /// not be the enum's ("Stand 546") — there, and with no name known, the number decides. LKPR 2026-10-04: <c>gate.select {"gate":29}</c> was
    /// accepted as "Gate C 29" and the readback "C29" never equalled the requested "29".</item>
    /// <item><see cref="GsxReadbackRule.NumberAndSuffix"/> — the readback carries a suffix letter
    /// and the request is exactly its number plus that letter ("546R" for PARKING 546 suffix R,
    /// which reads "Parking 546R" while GSX calls the stand "Stand 546R"). Owner decision
    /// 2026-12-08; no rig recording of a suffixed stand yet.</item>
    /// <item><see cref="GsxReadbackRule.GsxName"/> — GSX's own name for the gate it accepted
    /// (the gate.select payload's uiName) ends with the readback ("Gate C 29" / "C29").</item>
    /// </list>
    /// </summary>
    public static GsxReadbackRule? MatchReadback(string? requested, string? assignedGsxName, int name, int number, int suffix)
    {
        var readback = Normalize(FormatReadback(name, number, suffix));
        if (readback.Length == 0)
        {
            return null;
        }

        var token = Normalize(requested);
        if (token.Length > 0 && readback == token)
        {
            return GsxReadbackRule.Token;
        }

        var gsxName = Normalize(assignedGsxName);
        var tailOfGsxName = gsxName.Length > 0 && gsxName.EndsWith(readback, StringComparison.Ordinal);

        if (token.Length > 0
            && token.All(char.IsAsciiDigit)
            && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var requestedNumber)
            && requestedNumber == number
            && (name is < 12 or > 37 || gsxName.Length == 0 || tailOfGsxName))
        {
            return GsxReadbackRule.Number;
        }

        if (suffix is >= 12 and <= 37
            && token == string.Create(CultureInfo.InvariantCulture, $"{number}{(char)('A' + (suffix - 12))}"))
        {
            return GsxReadbackRule.NumberAndSuffix;
        }

        return tailOfGsxName ? GsxReadbackRule.GsxName : null;
    }

    /// <summary>
    /// Resolves a user token ("D5") to GSX's own parking display name ("Gate D5" at EHAM —
    /// facility prefix included, whitespace TRIMMED; see <see cref="TrimToken"/> for the
    /// 2026-08-16 trim evidence). gate.select matches against those names, so a bare token
    /// fails not_found even when the gate exists (issue #36). Returns the canonical name on a
    /// normalized-exact match, or on a UNIQUE normalized-suffix match; null otherwise
    /// (unknown gate, or ambiguous — e.g. " Gate D5" vs "Stand D5" both ending in D5).
    /// </summary>
    public static string? ResolveCanonical(IReadOnlyList<GsxParking> parkings, string requestedGate)
    {
        ArgumentNullException.ThrowIfNull(parkings);
        var requested = Normalize(requestedGate);
        if (requested.Length == 0)
        {
            return null;
        }

        var names = parkings
            .Select(p => p.UiGateName ?? p.UiName ?? p.BglName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var exact = names.Where(n => Normalize(n) == requested).ToList();
        if (exact.Count == 1)
        {
            return TrimToken(exact[0]);
        }
        if (exact.Count > 1)
        {
            return null;
        }

        var suffix = names
            .Where(n => Normalize(n).EndsWith(requested, StringComparison.Ordinal))
            .ToList();
        return suffix.Count == 1 ? TrimToken(suffix[0]) : null;
    }

    /// <summary>
    /// gate.select tokens are TRIMMED before sending. 2026-08-15 flight evidence (issue #75):
    /// the mirrored parking name carried a leading space (" Gate D57") and gate.select refused
    /// exactly that name with not_found — GSX trims its own side of the comparison, so the
    /// issue-#36 "send the display name verbatim" rule over-corrected. Inner spacing stays
    /// untouched ("Gate D57" ≠ "GateD57").
    /// </summary>
    public static string TrimToken(string name) => name.Trim();

    /// <summary>Facility-word prefixes GSX prepends to bare stand numbers in its parking
    /// display names ("Stand 313" for the requested "313"). Normalized form, longest first so
    /// PARKING never half-matches.</summary>
    private static readonly string[] KnownFacilityPrefixes =
        ["PARKING", "STAND", "RAMP", "DOCK", "GATE"];

    /// <summary>
    /// Whether a not_found <c>nearest</c> suggestion is safe to substitute for the requested
    /// gate (issue #75): the two must be equal after normalization (whitespace/case only —
    /// " Gate D57" vs "Gate D57"), or the nearest must reduce to the requested token once a
    /// single known facility prefix is stripped ("Stand 313" for "313"). Anything looser
    /// ("31" vs "Stand 313", "D5" vs "Gate D57") is rejected — a nearest-name substitution
    /// that guesses sends the pilot's aircraft services to the wrong stand.
    /// </summary>
    public static bool IsUnambiguousNearestMatch(string requestedGate, string nearestName)
    {
        var requested = Normalize(requestedGate);
        var nearest = Normalize(nearestName);
        if (requested.Length == 0 || nearest.Length == 0)
        {
            return false;
        }

        if (requested == nearest || StripFacilityPrefix(nearest) == requested)
        {
            return true;
        }

        // Decorated stand names (issue #75, EGLL "Stand 547 with Safedock©"): compare the
        // DESIGNATOR — the first word after an optional facility word — so the decoration
        // never blocks the match, while the word boundary keeps "Stand 313" from ever
        // answering a requested "31" (normalization alone erases that boundary).
        var designator = LeadingDesignator(nearestName);
        return designator is not null
            && (designator == requested || designator == StripFacilityPrefix(requested));
    }

    /// <summary>Normalized first word of a display name after an optional facility word:
    /// "Stand 547 with Safedock©" → "547", " Gate D57" → "D57". Null for empty input.</summary>
    private static string? LeadingDesignator(string rawName)
    {
        var words = rawName
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(word => word.Length > 0)
            .ToList();
        if (words.Count == 0)
        {
            return null;
        }

        var start = words.Count > 1 && KnownFacilityPrefixes.Contains(words[0]) ? 1 : 0;
        return words[start];
    }

    /// <summary>
    /// Whether the facility GSX names in its "Change Facility [...]" menu entry is the gate an
    /// arrival request assigned (issue #157, LKPR 2026-10-04: gate.select 29 answered
    /// "Gate C 29", the menu then read "Change Facility [Gate C 29]" with the mirror's parking
    /// still empty, and the FO warned of an unknown parking at the gate GSX had prepared).
    /// With GSX's own name for the gate the two texts are compared as whole words: the name
    /// inside the facility ("Stand 547" in "Terminal 5B (531-548) Stand 547 with Safedock©"),
    /// or the facility as the tail of the name ("Gate C 29" for "Pier C | Gate C 29"). Without
    /// it the typed token decides: it must be a run of whole facility words that follows a
    /// facility word or ends the text ("C29" in "Gate C 29"; never "2" in "Gate C 29").
    /// </summary>
    public static bool FacilityNamesGate(string? facility, string? requestedGate, string? gsxName)
    {
        var facilityWords = Words(facility);
        if (facilityWords.Count == 0)
        {
            return false;
        }

        var nameWords = Words(gsxName);
        if (nameWords.Count > 0)
        {
            return IndexOfRun(facilityWords, nameWords) >= 0
                || (facilityWords.Count <= nameWords.Count
                    && facilityWords.Any(word => word.Any(char.IsDigit))
                    && nameWords.Skip(nameWords.Count - facilityWords.Count).SequenceEqual(facilityWords, StringComparer.Ordinal));
        }

        var requested = Normalize(requestedGate);
        if (requested.Length == 0)
        {
            return false;
        }

        var bare = StripFacilityPrefix(requested);
        for (var start = 0; start < facilityWords.Count; start++)
        {
            var afterFacilityWord = start > 0 && KnownFacilityPrefixes.Contains(facilityWords[start - 1]);
            var run = new StringBuilder();
            for (var end = start; end < facilityWords.Count && run.Length < requested.Length; end++)
            {
                run.Append(facilityWords[end]);
                var text = run.ToString();
                var endsTheText = end == facilityWords.Count - 1;
                if ((text == bare && (afterFacilityWord || endsTheText))
                    || (text == requested && (start == 0 || afterFacilityWord || endsTheText)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The alphanumeric words of a display name, uppercased: "Pier C | Gate C 29" →
    /// PIER, C, GATE, C, 29. Word boundaries are what keep "Gate 2" out of "Gate 29".</summary>
    private static List<string> Words(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            return words;
        }

        var word = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(char.ToUpperInvariant(c));
            }
            else if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (word.Length > 0)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    private static int IndexOfRun(List<string> words, List<string> run)
    {
        for (var start = 0; start + run.Count <= words.Count; start++)
        {
            if (words.Skip(start).Take(run.Count).SequenceEqual(run, StringComparer.Ordinal))
            {
                return start;
            }
        }

        return -1;
    }

    private static string StripFacilityPrefix(string normalized)
    {
        foreach (var prefix in KnownFacilityPrefixes)
        {
            if (normalized.Length > prefix.Length && normalized.StartsWith(prefix, StringComparison.Ordinal))
            {
                return normalized[prefix.Length..];
            }
        }
        return normalized;
    }

    /// <summary>
    /// Resolves the CURRENT gate-context key (the parking uiName GSX pushes, e.g.
    /// "D-Pier =&lt; Medium | Gate D27") to the token <c>gate.select</c> accepts — the parking's
    /// display gate name. Used to re-anchor GSX's remembered facility to the stand the aircraft
    /// actually occupies at departure prep (issue #44: GSX kept the previous session's gate and
    /// silently dropped every service trigger). Null when the mirror doesn't know the parking.
    /// </summary>
    public static string? ResolveAnchorToken(IReadOnlyList<GsxParking> parkings, string gateContextKey)
        => AnchorTokenLadder(parkings, gateContextKey).FirstOrDefault();

    /// <summary>
    /// Every identity a <c>gate.select</c> re-anchor may try, in order (issue #75): which
    /// field GSX matches on is still empirically open — the display gate name worked at some
    /// stands but was refused not_found at EGLL Stand 313 (2026-08-22) while GSX's own menus
    /// carried the full "facility|gate" key. The caller walks the ladder until GSX accepts:
    /// display gate name → full uiName key → bglName → the bare designator ("313"). Whichever
    /// rung succeeds is logged, so the field teaches us the real answer.
    /// </summary>
    public static IReadOnlyList<string> AnchorTokenLadder(IReadOnlyList<GsxParking> parkings, string gateContextKey)
    {
        ArgumentNullException.ThrowIfNull(parkings);
        var key = Normalize(gateContextKey);
        if (key.Length == 0)
        {
            return [];
        }

        var parking = parkings.FirstOrDefault(p =>
            Normalize(p.UiName) == key || Normalize(p.UiGateName) == key || Normalize(p.BglName) == key);
        if (parking is null)
        {
            return [];
        }

        // Trimmed (issue #75): the untrimmed " Gate D57" anchor token was refused not_found.
        List<string?> candidates =
        [
            parking.UiGateName,
            parking.UiName,
            parking.BglName,
            BareDesignator(parking.UiGateName),
        ];
        return [.. candidates
            .Where(token => !string.IsNullOrWhiteSpace(token))
            .Select(token => TrimToken(token!))
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>"Stand 313" → "313": the display name minus a single leading facility word —
    /// the docs' "as typed in GSX's gate search, no prefix" reading of the token contract.
    /// Null when there is no facility word to strip (nothing new to try).</summary>
    private static string? BareDesignator(string? uiGateName)
    {
        if (string.IsNullOrWhiteSpace(uiGateName))
        {
            return null;
        }

        var words = uiGateName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= 2 && KnownFacilityPrefixes.Contains(Normalize(words[0]))
            ? string.Join(' ', words[1..])
            : null;
    }

    /// <summary>
    /// The parking NUMBER to retry with after a not_found (2026-09-21): the Remote API accepts
    /// an integer parking number as a fourth identity, and it is the only one never sent in
    /// six weeks of refusals. Only a UNIQUE parking whose display/BGL name equals or ends with
    /// the requested token (normalized) qualifies — a guessed number sends the services to the
    /// wrong stand. Null when none, several, or the parking carries no number.
    /// </summary>
    public static int? NumberFallback(IReadOnlyList<GsxParking> parkings, string requestedGate)
    {
        ArgumentNullException.ThrowIfNull(parkings);
        var requested = Normalize(requestedGate);
        if (requested.Length == 0)
        {
            return null;
        }

        var matches = parkings
            .Where(p => p.Number is not null)
            .Where(p => new[] { p.UiGateName, p.UiName, p.BglName }
                .Select(Normalize)
                .Any(name => name.Length > 0 && (name == requested || name.EndsWith(requested, StringComparison.Ordinal))))
            .Select(p => p.Number!.Value)
            .Distinct()
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>Nearest-name suggestions for a not_found failure: exact → suffix → contains,
    /// max 3, drawn from the mirrored parkings.</summary>
    /// <summary>The first <paramref name="count"/> distinct parking names, for the refusal
    /// diagnostics (issue #156) — enough to see the scenery's naming shape.</summary>
    public static IReadOnlyList<string> SampleNames(IReadOnlyList<GsxParking> parkings, int count)
    {
        ArgumentNullException.ThrowIfNull(parkings);
        return parkings
            .Select(p => p.UiGateName ?? p.UiName ?? p.BglName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, count))
            .ToList();
    }

    public static IReadOnlyList<string> NearestNames(IReadOnlyList<GsxParking> parkings, string requestedGate)
    {
        ArgumentNullException.ThrowIfNull(parkings);
        var requested = Normalize(requestedGate);
        if (requested.Length == 0)
        {
            return [];
        }

        var names = parkings
            .Select(p => p.UiGateName ?? p.UiName ?? p.BglName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> ranked =
        [
            .. names.Where(n => Normalize(n) == requested),
            .. names.Where(n => Normalize(n).EndsWith(requested, StringComparison.Ordinal) && Normalize(n) != requested),
            .. names.Where(n => Normalize(n).Contains(requested, StringComparison.Ordinal)
                && !Normalize(n).EndsWith(requested, StringComparison.Ordinal)
                && Normalize(n) != requested),
        ];

        // Suffix variants (issue #156, EFHK 2026-10-11): "W36" was refused with nearest []
        // while the mirror held " Gate 36A" and " Gate 36B" — the GATE letter the pilot typed
        // is not in GSX's display name and the suffix is. Compare the NUMBER as a whole word.
        if (ParkingToken.Parse(requestedGate) is { } token)
        {
            var number = new Regex($@"(?<![0-9]){token.Number}(?![0-9])");
            ranked.AddRange(names.Where(n => !ranked.Contains(n, StringComparer.Ordinal) && number.IsMatch(Normalize(n))));
        }

        return [.. ranked.Take(3)];
    }

    /// <summary>The scenery-name pieces of a gate.select candidate: its bglName ("Gate W 36A")
    /// first, then the gate name, then the tail of the full name; GSX's own <c>number</c>
    /// when no text parses.</summary>
    public static SceneryNameParts? CandidateParts(GsxGateRef candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var gateName = candidate.UiName is { } ui && ui.Contains('|') ? ui[(ui.LastIndexOf('|') + 1)..] : candidate.UiName;
        var parts = ParkingIdentity.TryParseSceneryName(candidate.BglName)
            ?? ParkingIdentity.TryParseSceneryName(candidate.Gate)
            ?? ParkingIdentity.TryParseSceneryName(gateName);
        if (parts is null && candidate.Number is { } number)
        {
            parts = new SceneryNameParts(null, number, "");
        }

        return parts;
    }

    /// <summary>
    /// The <c>ambiguous</c> candidates when EVERY one of them is the requested gate plus a
    /// trailing letter — EFHK 2026-10-11: <c>gate.select {"gate":36}</c> for W36 answered
    /// " Gate 36A" / " Gate 36B" (bglName "Gate W 36A"/"Gate W 36B"), the scenery splits the
    /// stand the profile calls "Gate 36". Null when any candidate has another number, no
    /// suffix, or a different GATE letter — then the old unique-candidate rule applies.
    /// </summary>
    public static IReadOnlyList<GsxGateRef>? SuffixVariants(IReadOnlyList<GsxGateRef> candidates, string requestedGate)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0 || ParkingToken.Parse(requestedGate) is not { } requested)
        {
            return null;
        }

        var variants = new List<GsxGateRef>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var parts = CandidateParts(candidate);
            if (parts is null || parts.Number != requested.Number || parts.Suffix.Length == 0)
            {
                return null;
            }

            if (parts.GateLetter is { } letter && requested.Letter is { } wanted && letter != wanted)
            {
                return null;
            }

            variants.Add(candidate);
        }

        return variants;
    }

    /// <summary>The variant whose suffix the pilot (or ATC) typed — "36A" picks " Gate 36A".
    /// Null without a suffix in the request or without exactly one match.</summary>
    public static GsxGateRef? PickBySuffix(IReadOnlyList<GsxGateRef> variants, string requestedGate)
    {
        ArgumentNullException.ThrowIfNull(variants);
        if (ParkingToken.Parse(requestedGate) is not { Suffix.Length: > 0 } requested)
        {
            return null;
        }

        var hits = variants
            .Where(v => string.Equals(CandidateParts(v)?.Suffix, requested.Suffix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>"36A" for a candidate — what the pilot says and the buttons print; the resend
    /// token when the name does not parse.</summary>
    public static string CandidateLabel(GsxGateRef candidate)
        => CandidateParts(candidate)?.Designator ?? TrimToken(candidate.ResendToken ?? "?");

    private static readonly Regex StandWord = new(@"^(?<letter>[A-Z])?(?<number>\d{1,4})(?<suffix>[A-Z]{0,2})$", RegexOptions.Compiled);

    /// <summary>
    /// The stand a GSX text names - a parking name ("Gate 10B", "Terminal/Main Apron | Gate
    /// 10B"), the "Change Facility [...]" text ("Terminal 5B (531-548) Stand 547 with
    /// Safedock©") or the gate session ("Terminal/Main Apron|Gate 10B"): the designator word
    /// after the LAST facility word (Gate, Stand, Parking, Ramp, Dock), a lone gate letter
    /// between them allowed ("Gate W 36A"). Whole words, so a "(531-548)" range or the "5B"
    /// of a terminal is never the stand. A bare name ("10B", "W40") is read as it is. Null
    /// when the text names no stand.
    /// </summary>
    public static ParkingToken? StandIn(string? text)
    {
        var words = Words(text);
        for (var i = words.Count - 1; i >= 1; i--)
        {
            var match = StandWord.Match(words[i]);
            if (!match.Success)
            {
                continue;
            }

            char? letter = match.Groups["letter"].Success ? match.Groups["letter"].Value[0] : null;
            string? facilityWord = null;
            if (KnownFacilityPrefixes.Contains(words[i - 1]))
            {
                facilityWord = words[i - 1];
            }
            else if (letter is null && words[i - 1].Length == 1 && char.IsLetter(words[i - 1][0]) && i >= 2 && KnownFacilityPrefixes.Contains(words[i - 2]))
            {
                facilityWord = words[i - 2];
                letter = words[i - 1][0];
            }

            if (facilityWord is not null)
            {
                return new ParkingToken(letter, int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture), match.Groups["suffix"].Value, facilityWord);
            }
        }

        return words.Count <= 2 ? ParkingToken.Parse(text) : null;
    }

    /// <summary>Same stand: the number and the suffix letters agree ("10B" is not "10" and not
    /// "10A"), and the gate letters agree when both texts carry one (GSX's display template
    /// may drop it - EFHK W40 is "Gate 40").</summary>
    public static bool SameStand(ParkingToken? a, ParkingToken? b)
        => a is not null && b is not null
            && a.Number == b.Number
            && string.Equals(a.Suffix, b.Suffix, StringComparison.OrdinalIgnoreCase)
            && (a.Letter is null || b.Letter is null || a.Letter == b.Letter);

    /// <summary>Whether a GSX text (see <see cref="StandIn"/>) names the stand of a gate
    /// request, whatever facility either side puts in front.</summary>
    public static bool NamesSameStand(string? gsxText, string? requestedGate)
        => SameStand(StandIn(gsxText), ParkingToken.Parse(requestedGate));

    /// <summary>
    /// The stands of GSX's own parking list that carry the designator of a gate request
    /// (LGTS 2026-12-11: "TERMINAL 2 GATE 10B" was refused not_found three times while this
    /// list held "Gate 10", "Gate 10A" and "Gate 10B" - the catalogue of profile and scenery
    /// did not know a 10B at all). One name = the stand, sent as GSX spells it. Several = the
    /// designator exists at more than one facility; none is sent as a guess.
    /// </summary>
    /// <returns>The <c>gate.select</c> names, trimmed, one per stand; empty when no stand
    /// carries the designator or the request has none.</returns>
    public static IReadOnlyList<string> StandsWithDesignator(IReadOnlyList<GsxParking> parkings, string? requestedGate)
    {
        ArgumentNullException.ThrowIfNull(parkings);
        if (ParkingToken.Parse(requestedGate) is not { } requested)
        {
            return [];
        }

        var stands = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parking in parkings)
        {
            var name = parking.UiGateName ?? parking.UiName ?? parking.BglName;
            if (string.IsNullOrWhiteSpace(name) || !SameStand(StandIn(name), requested))
            {
                continue;
            }

            // One entry per stand: the full name tells two facilities apart.
            stands.TryAdd(Normalize(parking.UiName ?? name), TrimToken(name));
        }

        return [.. stands.Values];
    }

    private static readonly Regex DesignatorWord = new(@"^(?<letter>[A-Z])?(?<number>\d{1,4})(?<suffix>[A-Z]{1,2})$", RegexOptions.Compiled);

    /// <summary>
    /// The stand GSX names in a facility text when it is the requested gate's NUMBER with
    /// ANOTHER suffix — "Apron 1W (Gates W34-W48)   Gate 36B with Safedock©" for "W36" →
    /// "Gate 36B" (issue #156: GSX anchored on 36B after refusing W36, and the FO called it an
    /// unrecognised parking). The designator must follow a facility word ("Gate 36B") or a
    /// lone GATE letter after one ("Gate W 36B"), so the "(Gates W34-W48)" range never
    /// matches; a facility that names the gate itself is <see cref="FacilityNamesGate"/>'s
    /// business and answers null here. Null otherwise.
    /// </summary>
    public static string? SuffixVariantIn(string? facility, string? requestedGate)
    {
        if (ParkingToken.Parse(requestedGate) is not { } requested)
        {
            return null;
        }

        var words = Words(facility);
        for (var i = 1; i < words.Count; i++)
        {
            var match = DesignatorWord.Match(words[i]);
            if (!match.Success || !int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || number != requested.Number)
            {
                continue;
            }

            var suffix = match.Groups["suffix"].Value;
            if (suffix.Equals(requested.Suffix, StringComparison.Ordinal))
            {
                continue;
            }

            if (match.Groups["letter"].Success && requested.Letter is { } wanted && match.Groups["letter"].Value[0] != wanted)
            {
                continue;
            }

            var previous = words[i - 1];
            string? facilityWord = null;
            if (KnownFacilityPrefixes.Contains(previous))
            {
                facilityWord = previous;
            }
            else if (previous.Length == 1 && i >= 2 && KnownFacilityPrefixes.Contains(words[i - 2])
                && (requested.Letter is null || previous[0] == requested.Letter))
            {
                facilityWord = words[i - 2];
            }

            if (facilityWord is null)
            {
                continue;
            }

            return $"{facilityWord[0]}{facilityWord[1..].ToLowerInvariant()} {number}{suffix}";
        }

        return null;
    }
}
