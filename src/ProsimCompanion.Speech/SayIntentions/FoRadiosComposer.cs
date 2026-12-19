using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>What kind of line the FO transmits in answer to ATC.</summary>
public enum ReadbackKind
{
    /// <summary>A plain read-back of the instruction.</summary>
    Readback,

    /// <summary>"Contacting &lt;station&gt; on &lt;freq&gt;." — followed by the tune and the check-in.</summary>
    Handoff,

    /// <summary>"Roger." — ATC told us something that needs no read-back (owner report
    /// 2026-11-01: "I'll have you descending in about 5 minutes"); "Looking out." for traffic
    /// information (2026-12-11).</summary>
    Acknowledge,
}

/// <summary>One FO transmission: the text for sayAs and the text for the FO's own voice.</summary>
public sealed record Readback(string Transmit, string Spoken, ReadbackKind Kind, string? HandoffStation = null, int? HandoffKhz = null);

/// <summary>
/// The crew's words for the procedure identifiers in a read-back (LGTS-EFHK 2026-12-12 on
/// rc.16: "Expect the INTO9B arrival" was SPOKEN as raw "INTO9B", while the check-in of the
/// same flight said "Intor niner Bravo"). For the FO's voice only - the text sent to
/// SayIntentions keeps the identifier.
/// </summary>
/// <param name="Sid">The flight's SID identifier, as flight.json has it.</param>
/// <param name="SidSpoken">Its words, as the check-in says them.</param>
/// <param name="Star">The flight's STAR identifier.</param>
/// <param name="StarSpoken">Its words.</param>
/// <param name="Resolve">Words for another procedure-shaped identifier that ATC named before
/// "arrival" / "departure" (the second argument is true for an arrival), or null.</param>
public sealed record SpokenProcedures(
    string? Sid = null,
    string? SidSpoken = null,
    string? Star = null,
    string? StarSpoken = null,
    Func<string, bool, string?>? Resolve = null)
{
    // "INTO9B", "RATEV3A", "BPK7F", "FISHA1": the shape of the prompt, with the base split off.
    [System.Diagnostics.CodeAnalysis.StringSyntax("Regex")]
    private const string Shape = @"(?<base>[A-Z]{3,5})(?<number>\d)(?<designator>[A-Z]?)";

    private static readonly Regex Token = new(@"\b" + Shape + @"\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Whole = new("^" + Shape + "$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ProcedureWord = new(@"^\s+(?<word>arrival|departure|transition|SID|STAR)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary><paramref name="text"/> with the procedure identifiers in words. The flight's
    /// own SID and STAR are replaced wherever they stand; another identifier only directly
    /// before "arrival", "departure", "transition", "SID" or "STAR" ("CAT3" and "ATR7" have
    /// the same shape and are no procedure). An identifier nobody has words for stays.</summary>
    public string Apply(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Token.Replace(text, m =>
        {
            if (Same(m.Value, Star) && !string.IsNullOrWhiteSpace(StarSpoken))
            {
                return StarSpoken;
            }

            if (Same(m.Value, Sid) && !string.IsNullOrWhiteSpace(SidSpoken))
            {
                return SidSpoken;
            }

            var after = ProcedureWord.Match(text[(m.Index + m.Length)..]);
            if (!after.Success || Resolve is null)
            {
                return m.Value;
            }

            var word = after.Groups["word"].Value;
            var arrival = word.Equals("arrival", StringComparison.OrdinalIgnoreCase) || word.Equals("STAR", StringComparison.OrdinalIgnoreCase);
            return Resolve(m.Value, arrival) is { Length: > 0 } words ? words : m.Value;
        });
    }

    /// <summary>True when ATC's token names the flight's procedure. ATC and flight.json do not
    /// always cut the base fix at the same letter ("INTO9B" / "INTOR9B"): the number and the
    /// designator must be equal and one base must start with the other.</summary>
    internal static bool Same(string token, string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        var ident = identifier.Trim().ToUpperInvariant();
        if (token.Equals(ident, StringComparison.Ordinal))
        {
            return true;
        }

        var a = Whole.Match(token);
        var b = Whole.Match(ident);
        if (!a.Success || !b.Success
            || a.Groups["number"].Value != b.Groups["number"].Value
            || a.Groups["designator"].Value != b.Groups["designator"].Value)
        {
            return false;
        }

        var (x, y) = (a.Groups["base"].Value, b.Groups["base"].Value);
        return x.StartsWith(y, StringComparison.Ordinal) || y.StartsWith(x, StringComparison.Ordinal);
    }
}

/// <summary>
/// Composes the FO's read-back of a SayIntentions ATC line (owner request 2026-10-25: the FO
/// works the radios in one voice instead of the SI copilot). Rule-based on the copilot's own
/// transcript of the 2026-10-25 EKCH→EFHK leg: the read-back is the instruction with the
/// callsign, the station's self-identification, "Identified", greetings and the winds removed,
/// "Flight-level-140" written FL140, "A1" spoken Alpha-one, "hold-short-of" un-hyphenated —
/// and a hand-off answered "Contacting Tower on 119.355." A line with nothing left to read
/// back ("Identified. Good evening") yields null. Pure and deterministic.
/// </summary>
public static partial class ReadbackComposer
{
    [GeneratedRegex(@"\bflight[- ]level[- ](\d{2,3})\b|\bFL\s?(\d{2,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FlightLevel();

    [GeneratedRegex(@",?\s*\bwinds?\b[^,.]*?(\d{3})\s+at\s+\d+(?:\s+gusting\s+\d+)?(?:\s+knots)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Winds();

    // "Winds calm" / "wind light and variable" (EGLL 2026-10-29: "Runway 27R, Winds calm, cleared
    // for takeoff" was read back winds and all — the digit form above never matched).
    [GeneratedRegex(@",?\s*\bwinds?\s+(?:calm|light and variable|variable)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindsCalm();

    // A thousands separator ("6,000") must survive the comma split below (EGLL 2026-10-29:
    // "climb altitude 6,000" went out as "Climb altitude 6, 000.").
    [GeneratedRegex(@"(\d),(\d{3})\b", RegexOptions.CultureInvariant)]
    private static partial Regex Thousands();

    // ATC talking ABOUT what it will do, or inviting us to ask, is not an instruction (EGLL→EHAM
    // 2026-11-01 00:51Z: "Expect the REDF1A arrival. I'll have you descending in about 5
    // minutes. Say the word if you want to descend sooner." was read back word for word — the
    // "5" and "descend" looked like an instruction). Such a segment is dropped; when nothing
    // else is left the FO answers "Roger".
    // "This will give you room to descend" (EHAM 2026-11-01 01:07Z) is ATC explaining itself —
    // the same family: dropped, never read back.
    // "Notify if you're ready to descend before that" (EFHK 2026-12-10 02:37Z) is the same
    // invitation with another verb; "advise ready" (no if / when) stays an instruction.
    [GeneratedRegex(@"\b(?:notify (?:if|when)|advise (?:if|when)|I\s?'?ll|I will|I'?m going to|we\s?'?ll|we will|you\s?'?ll|you will|say the word|let me know|let us know|if you (?:want|need|would|prefer|like)|in about \d+|shortly|be advised|no delay expected|I'?ll call|I'?ll get back|th(?:is|at) (?:will|should|is going to|gives|is for)|to give you|room to|for (?:spacing|sequencing|separation)|due to traffic|because)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Advisory();

    // An instruction stays an instruction whatever reason ATC gives for it (LGTS 2026-12-11
    // 06:00:01Z: "Speed 210 knots or less for sequencing." was answered "Roger" - the reason
    // matched the advisory list above). The reason at the end of a segment that carries an
    // instruction verb is dropped, and the instruction is read back without it.
    [GeneratedRegex(@"\b(?:speed|heading|climb|descend|altitude|squawk|contact|hold[- ]short|cross|line[- ]up|cleared|maintain|turn|reduce|increase)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstructionVerb();

    [GeneratedRegex(@"\s+(?:for\s+(?:spacing|sequencing|separation)|due\s+to\s+traffic|because\b.*)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReasonTail();

    // Advice is not an instruction and is not read back (LGTS 2026-12-11 05:25:30Z: "When
    // you're a little closer, grab the ATIS at MAKEDONIA for your arrival runway." went out
    // word for word - "runway" made it look like one). At the front of a segment only, so
    // "report when you're established" stays.
    [GeneratedRegex(@"^(?:when|once)\s+you\b|^(?:grab|pick\s+up|go\s+ahead\s+and)\b|\b(?:grab|get|pick\s+up|check|listen\s+to|copy)\s+the\s+(?:latest\s+|current\s+)?(?:ATIS|weather)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Advice();

    // Traffic information is answered "Looking out", never read back (LGTS 2026-12-11
    // 06:02:59Z: "Traffic, twelve o'clock, 3 miles, Airbus, 5,000." came back as "Twelve
    // o'clock, 3 miles, Airbus, 5,000").
    [GeneratedRegex(@"^traffic\b(?=.*(?:o\s?['’]?\s?clock|\bmiles?\b))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrafficInformation();

    // The reason ATC gives for a hold-short is traffic information too, and is not read back
    // (LGTS 2026-12-12 01:25:01Z: "hold-short-of runway 34, landing traffic, an ATR 1 mile
    // final" came back with the ATR). It is one comma sentence, so the rule works on the
    // segments AFTER the hold-short: "landing traffic", "traffic ...", "... mile final".
    [GeneratedRegex(@"\bhold[- ]short\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HoldShort();

    [GeneratedRegex(@"^(?:(?:there\s+is\s+|there's\s+|for\s+|due(?:\s+to)?\s+)?(?:(?:landing|arriving|departing|crossing|inbound|opposite|company)\s+)?traffic\b|.*\bmiles?\s+final\b|.*\bon\s+(?:short\s+)?final\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrafficAfterHoldShort();

    // ATC telling us where we are ("10 miles from FI16.", same flight 06:02:21Z) is not read
    // back; the instructions in the rest of the line are.
    [GeneratedRegex(@"^\d+\s+(?:nautical\s+)?miles?\s+(?:from|to|north|south|east|west|out)\b[^,]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PositionStatement();

    // "have you got information Victor?" (EHAM 2026-11-01 01:05Z, owner report): ATC's question
    // about the ATIS is answered, not ignored — "information Victor" when it is the letter we
    // hold, "negative, we have information Uniform" when ours is older, "negative, request
    // information Victor" when we hold none. The clause itself is never read back.
    [GeneratedRegex(@"\b(?:advise\s+(?:when\s+|if\s+|that\s+|once\s+)?)?(?:(?:have|do) you (?:got|have|received|copied)|confirm you have|you have|got)\s+(?:the\s+)?(?:(?:latest|current)\s+)?(?:ATIS\s+)?information\s+(?<letter>[A-Za-z][a-z\-]*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AtisQuestion();

    // ATC naming the ATIS in passing ("..., information Kilo", "information Kilo is current")
    // was read back word for word - the FO confirmed a letter the app had never received
    // (rc.19). It is read back only when it is the letter the app holds; else it goes.
    [GeneratedRegex(@"(?:,\s*)?\b(?:with\s+)?(?:ATIS\s+)?information\s+(?<letter>[A-Za-z][a-z\-]*)\b(?<tail>\s+is\s+(?:now\s+)?(?:current|the\s+latest))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AtisMention();

    // "Expect the ILS approach runway 03", "Expect the INTO9B arrival": information about
    // what comes later, not an instruction. A message that is ONLY this is not read back
    // (rc.19): the callsign alone says it was heard. An "expect ..." inside a clearance
    // ("hold ... expect approach clearance at 25", "hold short, expect departure in 2
    // minutes") stays in the read-back of that clearance, as before.
    [GeneratedRegex(@"^expect\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Expectation();

    // A separate "Expect ..." sentence beside a clearance (2026-12-18 03:53:40Z: "Continue
    // descent to FL220. Expect lower closer to destination. XILA6P arrival acknowledged" was
    // read back in full). It is read back only when it carries a time or a limit the crew
    // must use: "Expect further clearance at 25", "Expect departure in 2 minutes", a slot.
    [GeneratedRegex(@"\b(?:at|by|in|until|after|before)\s+(?:time\s+)?\d|\bminutes?\b|\b\d{2,4}\s*(?:z|zulu|utc)\b|\bfurther\s+clearance\b|\bEFC\b|\bslot\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExpectationLimit();

    // ATC confirming what the crew said is information, not an instruction: "XILA6P arrival
    // acknowledged", "Gate F38 confirmed". Only at the end of a sentence with no ATC verb
    // before it ("cleared ..., confirmed" stays).
    [GeneratedRegex(@"\b(?:acknowledged|confirmed|noted|copied)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InformationTail();

    // "New instructions: taxi to ..." (2026-12-18 04:20:37Z): what comes before the marker
    // is ATC explaining a mistake, and the marker is not part of the instruction.
    [GeneratedRegex(@"\b(?:new|revised|updated|amended|corrected)\s+(?:taxi\s+)?(?:instructions?|clearance|routing|route)\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NewInstructionsMarker();

    // ATC telling what went wrong is not an instruction: "Zulu-Juliet was a left turn, toward
    // Yankee, but you turned onto Zulu-Foxtrot", "That's not the route", "You missed the turn".
    [GeneratedRegex(@"\b(?:was|were)\s+(?:a|an|the|your|supposed|meant|to\s+be)\b|\byou\s+(?:turned|took|missed|went|passed|crossed|entered|should\s+have|were\s+supposed)\b|\bthat(?:\s?['’]s|\s+is|\s+was)\s+not\b|\bwrong\s+(?:turn|taxiway|way)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Explanation();

    // A speed limit said as a statement (2026-12-15 02:08:44Z: "You need to be below 250
    // knots" was read back word for word): read back as the instruction it is.
    [GeneratedRegex(@"^(?:you\s+(?:need|have)\s+to\s+be|you\s+(?:should|must)\s+be|I\s+need\s+you(?:\s+to\s+be)?|we\s+need\s+you(?:\s+to\s+be)?)\s+(?:at\s+(?=\d))?(?<limit>(?:(?:at\s+or\s+)?(?:below|above)|under|less\s+than|no\s+more\s+than|not\s+above)?\s*\d{2,3}\s+knots(?:\s+or\s+(?:less|below|greater|more|above))?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpeedStatement();

    // "Descend to FL220" is read back "descend flight level two two zero": no "to" before a
    // flight level (the "to two two zero" trap).
    [GeneratedRegex(@"\b(?<verb>descend|descent|climb|climbing|descending)\s+to\s+(?=FL\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ToFlightLevel();

    // Broadcasts are not addressed to us and get no read-back (EGLL 2026-10-29: the FO read
    // "All aircraft be advised, information Sierra is now current. QNH 1028" back as "QNH 1028").
    [GeneratedRegex(@"^\s*(?:attention[,\s]+)?all\s+(?:aircraft|stations)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Broadcast();

    // "You're cleared to leave the hold" (EFHK 2026-12-10 03:14Z) was read back with the
    // "You're": a pilot reads back "Cleared to leave the hold". At the front of the read-back
    // and after a comma.
    [GeneratedRegex(@"(?<lead>^|,\s+)(?:you\s?['’]re|you are)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingYouAre();

    // ATC's "your arrival" is the crew's "the arrival". "At your discretion" stays as said.
    [GeneratedRegex(@"\byour\b(?!\s+(?:discretion|own)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Your();

    // The taxi route after "via" (EFHK 2026-12-10 03:30Z: "via Y, AC, AV, AT" was read back
    // "via Yankee, AC, AV, AT" — the shared table spells single letters only, because "on ND"
    // is prose). After "via" a token of one or two capitals with up to two digits is a taxiway.
    private const string ViaTokenPattern = @"[A-Z]{1,2}\d{0,2}\b";

    [GeneratedRegex(@"(?<lead>\b(?i:via)\s+)(?<list>" + ViaTokenPattern + @"(?:(?:\s*,\s*(?:(?:and|then)\s+)?|\s+(?:and|then)\s+|\s+)" + ViaTokenPattern + @")*)", RegexOptions.CultureInvariant)]
    private static partial Regex ViaList();

    [GeneratedRegex(@"\b" + ViaTokenPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ViaToken();

    private const char ThousandsMark = '\u0001';

    [GeneratedRegex(@"\b(?:contact|monitor)\s+(?<station>[^,.;:\d]+?)\s+(?:on\s+)?(?<freq>1[1-3]\d\.\d{1,3})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Handoff();

    private static readonly string[] NoisePrefixes =
    [
        "identified", "radar contact", "good morning", "good afternoon", "good evening", "good day",
        "hello", "hej", "god kvall", "god kväll", "god morgon", "guten tag", "bonjour", "hallo",
        "have a good", "have a nice", "welcome", "roger", "thank you", "thanks", "copy", "okay", "alright",
    ];

    /// <summary>"All aircraft …" — an ATIS-style broadcast, addressed to nobody in particular.</summary>
    public static bool IsBroadcast(string atcText)
        => !string.IsNullOrWhiteSpace(atcText) && Broadcast().IsMatch(atcText.Trim());

    /// <summary>The read-back of <paramref name="atcText"/>, or null when nothing needs one.
    /// Every read-back and hand-off answer ENDS with the callsign (owner request 2026-10-29,
    /// standard RT: "Push and start approved, face South-East, Speedbird-eight-five-zero.") — a
    /// blank callsign leaves the line as it was.</summary>
    /// <param name="atcText">ATC's line as the comms history gives it (the English form).</param>
    /// <param name="callsign">Our callsign as SayIntentions writes it ("Testair-niner-seven-two").</param>
    /// <param name="station">The station's long name when known ("Kastrup Tower") — stripped
    /// from the front of the instruction, where SI ATC identifies itself on a check-in reply.</param>
    /// <param name="ourAtisLetter">The ATIS letter we hold for the airport in question (null
    /// when none): ATC's "have you got information Victor?" is answered from it.</param>
    /// <param name="procedures">The crew's words for procedure identifiers, for the spoken
    /// form only (null: the identifiers are spoken as written, as before 2026-12-12).</param>
    public static Readback? Compose(string atcText, string? callsign, string? station, string? ourAtisLetter = null, Core.Speech.RadioPhraseology style = Core.Speech.RadioPhraseology.Icao, SpokenProcedures? procedures = null)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return null;
        }

        // What the FO SAYS: the transmit text with the procedure names in words.
        string Say(string transmit)
            => RadioSpeech.Spoken(procedures is null ? transmit : procedures.Apply(transmit), style, callsign);

        var text = atcText.Trim();
        if (Broadcast().IsMatch(text))
        {
            return null; // "All aircraft be advised …" — an ATIS-style broadcast, not for us
        }

        // "Flight-level-1-hundred" / "flight level one hundred" → FL100, before anything is split.
        text = SpokenFlightLevel.Normalize(text);

        // "runway 1-9-left" → "runway 19L", before the two-digit rule reads the "1" alone (rc.20, CB).
        text = SpokenRunway.Normalize(text);

        // The ATIS question is answered, never read back: the clause goes, the answer closes
        // the transmission (EHAM 2026-11-01).
        string? atisAnswer = null;
        if (AtisQuestion().Match(text) is { Success: true } atis)
        {
            atisAnswer = AtisAnswer(atis.Groups["letter"].Value, ourAtisLetter);
            text = text.Remove(atis.Index, atis.Length);
        }

        if (Handoff().Match(text) is { Success: true } handoff
            && HandoffParser.ToKhz(handoff.Groups["freq"].Value) is { } khz)
        {
            var name = TitleCase(handoff.Groups["station"].Value.Trim());
            var transmit = WithCallsign($"Contacting {name} on {handoff.Groups["freq"].Value}.", callsign);
            return new Readback(transmit, Say(transmit), ReadbackKind.Handoff, name, khz);
        }

        // "That's not the route. ... New instructions: taxi to ...": only what follows the
        // marker is the instruction.
        var explained = false;
        if (NewInstructionsMarker().Matches(text) is { Count: > 0 } markers)
        {
            var last = markers[^1];
            explained = text[..last.Index].Any(char.IsLetter);
            text = text[(last.Index + last.Length)..];
        }

        var clauses = new List<string>();
        var softExpect = new List<string>(); // "expect ..." sentences with no time or limit
        var advisory = explained;
        var traffic = false;
        var instruction = false; // a read-back part that is not "expect ..."
        var ourLetter = ourAtisLetter is null ? null : LetterOf(ourAtisLetter);
        foreach (var raw in SplitClauses(text))
        {
            var clause = StripCallsign(raw, callsign);
            clause = StripStation(clause, station);

            // An ATIS letter in passing: only the one the app holds is read back.
            clause = AtisMention().Replace(clause, m =>
            {
                if (LetterOf(m.Groups["letter"].Value) is not { } named)
                {
                    return m.Value; // "information service", "information on ...": not a letter
                }

                if (named == ourLetter)
                {
                    return m.Value[..^m.Groups["tail"].Length]; // "is current" is ATC's to say
                }

                advisory = true;
                return "";
            });
            if (TrafficInformation().IsMatch(clause.Trim()))
            {
                traffic = true;
                continue;
            }

            if (PositionStatement().IsMatch(clause.Trim()))
            {
                advisory = true;
                continue;
            }

            clause = Winds().Replace(clause, "");
            clause = WindsCalm().Replace(clause, "");
            clause = Thousands().Replace(clause, $"$1{ThousandsMark}$2");

            // Segment by comma: greetings and "Identified" go; an unknown station's
            // self-identification ("Kastrup Tower", first, short, no digits) goes too; ATC's
            // own intentions ("I'll have you descending in about 5 minutes") go, remembered
            // for the "Roger".
            var segments = clause.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.Replace(ThousandsMark, ','))
                .Where(s => s.Length > 0 && !IsNoise(s))
                .Select(s => InstructionVerb().IsMatch(s) ? ReasonTail().Replace(s, "") : s)
                .Select(s => SpeedStatement().Replace(s, m => "Speed " + m.Groups["limit"].Value.Trim()))
                .ToList();

            // ATC telling what went wrong, and ATC confirming what we said: not read back.
            if (Explanation().IsMatch(clause)
                || (InformationTail().IsMatch(clause.Trim()) && !InstructionVerb().IsMatch(clause)))
            {
                advisory = true;
                continue;
            }

            segments = WithoutTrafficAfterHoldShort(segments);
            var kept = segments.Where(s => !Advisory().IsMatch(s) && !Advice().IsMatch(s)).ToList();
            advisory |= kept.Count < segments.Count;
            segments = kept;

            if (segments.Count > 1 && !LooksLikeInstruction(segments[0]) && segments[0].Split(' ').Length <= 3)
            {
                segments.RemoveAt(0);
            }

            if (segments.Count == 0)
            {
                continue;
            }

            var rejoined = string.Join(", ", segments);
            if (!LooksLikeInstruction(rejoined))
            {
                continue; // "Kastrup Departure" alone — a check-in reply, nothing to read back
            }

            var isExpect = Expectation().IsMatch(rejoined);
            instruction |= !isExpect;
            var normalized = Normalize(rejoined);
            if (isExpect && !ExpectationLimit().IsMatch(rejoined))
            {
                softExpect.Add(normalized);
            }

            clauses.Add(normalized);
        }

        // Beside a clearance, an "expect ..." sentence with no time or limit is information.
        if (instruction && softExpect.Count > 0)
        {
            clauses.RemoveAll(softExpect.Contains);
        }

        // Only "expect ..." was left to read back: nothing is read back. An ATIS answer or
        // "looking out" is still said; else the callsign alone.
        var expectation = clauses.Count > 0 && !instruction;
        if (expectation)
        {
            clauses.Clear();
        }

        if (clauses.Count == 0)
        {
            if (atisAnswer is not null)
            {
                var answer = WithCallsign(Capitalize(atisAnswer) + ".", callsign);
                return new Readback(answer, Say(answer), ReadbackKind.Readback);
            }

            if (traffic)
            {
                var looking = WithCallsign("Looking out.", callsign);
                return new Readback(looking, Say(looking), ReadbackKind.Acknowledge);
            }

            if (expectation && !string.IsNullOrWhiteSpace(callsign))
            {
                var heard = callsign.Trim() + ".";
                return new Readback(heard, Say(heard), ReadbackKind.Acknowledge);
            }

            if (!advisory && !expectation)
            {
                return null;
            }

            var ack = WithCallsign("Roger.", callsign);
            return new Readback(ack, Say(ack), ReadbackKind.Acknowledge);
        }

        var body = string.Join(" ", clauses);
        if (atisAnswer is not null)
        {
            body = body.TrimEnd().TrimEnd('.', ',', ';') + ", " + atisAnswer + ".";
        }

        if (traffic)
        {
            body = body.TrimEnd().TrimEnd('.', ',', ';') + ", looking out.";
        }

        var joined = WithCallsign(body, callsign);
        return new Readback(joined, Say(joined), ReadbackKind.Readback);
    }

    /// <summary>The segments of one comma sentence without the traffic information that
    /// follows a hold-short. The hold-short itself, and every segment before it, stay.</summary>
    private static List<string> WithoutTrafficAfterHoldShort(List<string> segments)
    {
        var hold = segments.FindIndex(s => HoldShort().IsMatch(s));
        if (hold < 0 || hold == segments.Count - 1)
        {
            return segments;
        }

        var kept = segments.Take(hold + 1).ToList();
        var inTraffic = false;
        foreach (var segment in segments.Skip(hold + 1))
        {
            if (TrafficAfterHoldShort().IsMatch(segment))
            {
                inTraffic = true; // "landing traffic", and its description in the next segment
                continue;
            }

            if (inTraffic && !InstructionVerb().IsMatch(segment) && !LooksLikeInstructionWord(segment))
            {
                continue; // "an ATR", "a company Airbus": still the traffic
            }

            inTraffic = false;
            kept.Add(segment);
        }

        return kept;
    }

    /// <summary>The answer to "have you got information X?" (pure, for the tests): "information
    /// X" when X is ours, "negative, we have information Y, will pick up X" when ours is
    /// another (LGTS-EFHK 2026-12-12 04:24:57Z: "negative, we have information November" was
    /// honest and left ATC without the next step; the same whether X is the next letter or
    /// not), "negative, request information X" when we hold none. The letters are NATO words
    /// as ATC says them or single letters; the answer always uses the NATO word.</summary>
    public static string AtisAnswer(string asked, string? ours)
    {
        ArgumentNullException.ThrowIfNull(asked);
        var askedLetter = LetterOf(asked);
        var oursLetter = ours is null ? null : LetterOf(ours);
        var askedWord = askedLetter is { } a ? Core.Speech.NatoPhonetics.Word(a) ?? asked : asked;
        if (oursLetter is null)
        {
            return $"negative, request information {askedWord}";
        }

        if (askedLetter == oursLetter)
        {
            return $"information {askedWord}";
        }

        return $"negative, we have information {Core.Speech.NatoPhonetics.Word(oursLetter.Value)}, will pick up {askedWord}";
    }

    private static char? LetterOf(string word)
    {
        var trimmed = word.Trim();
        if (trimmed.Length == 1 && char.IsAsciiLetter(trimmed[0]))
        {
            return char.ToUpperInvariant(trimmed[0]);
        }

        return Core.Speech.NatoPhonetics.TryParseWord(trimmed, out var letter) ? letter : null;
    }

    private static string Capitalize(string text)
        => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>"Climb FL140." + "Speedbird-eight-five-zero" → "Climb FL140, Speedbird-eight-five-zero."
    /// The callsign closes the transmission the way a crew does; a blank callsign changes nothing.</summary>
    internal static string WithCallsign(string transmit, string? callsign)
    {
        if (string.IsNullOrWhiteSpace(callsign) || string.IsNullOrWhiteSpace(transmit))
        {
            return transmit;
        }

        var body = transmit.TrimEnd().TrimEnd('.', ',', ';');
        return $"{body}, {callsign.Trim()}.";
    }

    /// <summary>Splits on sentence ends; a clause that is only a greeting or "Identified" is
    /// dropped later, so "Kastrup Departure, Identified. climb FL070" keeps only the climb.</summary>
    private static IEnumerable<string> SplitClauses(string text)
    {
        foreach (var part in text.Split(['.', ';', '!'], StringSplitOptions.RemoveEmptyEntries))
        {
            // A frequency's decimal point splits too ("119.355") — re-join digit fragments.
            yield return part.Trim();
        }
    }

    private static string StripCallsign(string clause, string? callsign)
    {
        if (string.IsNullOrWhiteSpace(callsign))
        {
            return clause;
        }

        var index = clause.IndexOf(callsign.Trim(), StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return clause;
        }

        var without = clause.Remove(index, callsign.Trim().Length);
        return without.Trim().TrimStart(',').Trim();
    }

    private static string StripStation(string clause, string? station)
    {
        if (string.IsNullOrWhiteSpace(station))
        {
            return clause;
        }

        var trimmed = clause.Trim();
        var name = station.Trim();
        if (trimmed.StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[name.Length..].TrimStart(',', ' ');
        }

        return trimmed;
    }

    private static readonly string[] InstructionWords =
    [
        "climb", "descend", "maintain", "taxi", "cross", "hold", "cleared", "contact", "monitor", "squawk", "turn",
        "reduce", "increase", "expect", "line up", "push", "runway", "heading", "speed", "direct", "proceed",
        "report", "continue", "stop", "give way", "follow", "face", "vacate", "expedite", "fly", "intercept",
        "qnh", "altimeter", "approved", "stand by", "standby", "hold short", "backtrack", "join", "leave", "resume",
    ];

    /// <summary>A digit or an ATC verb — the mark of something to read back, as opposed to a
    /// station naming itself or a pleasantry.</summary>
    private static bool LooksLikeInstruction(string text)
    {
        if (text.Any(char.IsDigit))
        {
            return true;
        }

        return LooksLikeInstructionWord(text);
    }

    /// <summary>An ATC verb, digits aside ("an ATR 1 mile final" has a digit and no verb).</summary>
    private static bool LooksLikeInstructionWord(string text)
    {
        var lower = text.ToLowerInvariant();
        return InstructionWords.Any(w => lower.Contains(w, StringComparison.Ordinal));
    }

    private static bool IsNoise(string clause)
    {
        var lower = clause.ToLowerInvariant();
        foreach (var prefix in NoisePrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                // "Good evening" alone is noise; "good evening, climb FL070" is not — the
                // instruction after the greeting survives in the remainder.
                var rest = lower[prefix.Length..].Trim(',', ' ', '.');
                if (rest.Length == 0)
                {
                    return true;
                }

                if (!rest.Any(char.IsDigit) && rest.Split(' ').Length <= 3 && !rest.Contains("runway", StringComparison.Ordinal))
                {
                    return true; // "Identified Hej" / "have a good evening"
                }
            }
        }

        return false;
    }

    /// <summary>The copilot's spellings: FL140, "hold short of", "Cross runway", "Alpha-one".</summary>
    private static string Normalize(string clause)
    {
        var text = clause;
        // A greeting or "Identified" glued to the front of the instruction ("Identified. climb"
        // splits at the dot; "Identified, climb FL070" does not).
        foreach (var prefix in NoisePrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = text[prefix.Length..].TrimStart(',', ' ');
                if (rest.Length > 0)
                {
                    text = rest;
                }

                break;
            }
        }

        text = FlightLevel().Replace(text, m =>
        {
            var digits = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return "FL" + int.Parse(digits, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        });
        text = text.Replace("hold-short-of", "hold short of", StringComparison.OrdinalIgnoreCase)
            .Replace("hold-short", "hold short", StringComparison.OrdinalIgnoreCase)
            .Replace("Cross-runway", "Cross runway", StringComparison.OrdinalIgnoreCase)
            .Replace("cross-runway", "cross runway", StringComparison.OrdinalIgnoreCase)
            .Replace("line-up", "line up", StringComparison.OrdinalIgnoreCase);
        text = ToFlightLevel().Replace(text, "${verb} ");
        text = LeadingYouAre().Replace(text, "${lead}");
        text = Your().Replace(text, "the");
        // Two-letter taxiways in the "via" list, from the same table, joined as the single
        // letters are ("Alpha-Charlie").
        text = ViaList().Replace(text, m => m.Groups["lead"].Value
            + ViaToken().Replace(m.Groups["list"].Value, t => Core.Speech.Phraseology.Spell(t.Value, "-")));
        // Taxiway letters (LKPR/EGLL 2026-10-31) come from the one phraseology table (issue #200),
        // hyphenated in SI's callsign style; the FO voice gets the same table with spaces.
        text = Core.Speech.Phraseology.Letters(text, "-");
        text = text.Trim();
        if (text.Length > 0)
        {
            text = char.ToUpperInvariant(text[0]) + text[1..];
        }

        if (!text.EndsWith('.'))
        {
            text += ".";
        }

        return text;
    }

    private static string TitleCase(string station)
        => station.Length > 1 && station.All(c => !char.IsLetter(c) || char.IsUpper(c))
            ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(station.ToLowerInvariant())
            : station;
}

/// <summary>The last level ATC cleared us to, read out of its lines — the "for FL210" half of
/// the FO's check-in. "FL140" / "5,000 feet"; null when the line clears no level.</summary>
public static partial class ClearedLevelParser
{
    // "descend altitude 3,500 feet" and "Continue descent to FL070" (EGLL 2026-10-31) clear a
    // level too — without them the tower check-in at 1,200 ft still said "for FL70".
    [GeneratedRegex(@"\b(?:climb|descend|descent|maintain|initial climb)(?:\s+and\s+maintain)?(?:\s+to)?(?:\s+altitude)?\s+(?:flight[- ]level[- ](\d{2,3})|FL\s?(\d{2,3})|(\d{1,2}[,.]?\d{3})\s*(?:feet|ft))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Level();

    /// <summary>The level as feet ("FL210" → 21000, "3,500 feet" → 3500); null for anything else.</summary>
    public static double? Feet(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return null;
        }

        var text = level.Trim();
        if (text.StartsWith("FL", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var fl))
        {
            return fl * 100.0;
        }

        var digits = new string(text.TakeWhile(c => char.IsDigit(c) || c == ',').Where(char.IsDigit).ToArray());
        return digits.Length > 0 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var feet) ? feet : null;
    }

    public static string? Parse(string? atcText)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return null;
        }

        var match = Level().Match(SpokenFlightLevel.Normalize(atcText));
        if (!match.Success)
        {
            return null;
        }

        if (match.Groups[1].Success || match.Groups[2].Success)
        {
            var digits = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            return "FL" + int.Parse(digits, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        }

        var feet = int.Parse(match.Groups[3].Value.Replace(",", "", StringComparison.Ordinal).Replace(".", "", StringComparison.Ordinal), CultureInfo.InvariantCulture);
        return feet.ToString("N0", CultureInfo.InvariantCulture) + " feet";
    }
}

/// <summary>What the FO says when it first calls a new station.</summary>
/// <param name="Greeting">"Good evening" by the sim's local clock, or null for none.</param>
/// <param name="Callsign">As SayIntentions writes it ("Testair-niner-seven-two").</param>
/// <param name="AltitudeFt">Current altitude.</param>
/// <param name="ClearedLevel">The last cleared level as <see cref="ClearedLevelParser"/> writes it, or null.</param>
/// <param name="DistanceToDepartureRunwayNm">Distance to the departure runway strip (owner
/// report 2026-11-01), null when the geometry or the position is unknown.</param>
/// <param name="GroundSpeedKt">Ground speed, to tell "at" from "approaching" the holding point.</param>
/// <param name="HoldingPointDistanceNm">Within this distance of the runway the aircraft is at
/// the holding point — the comms hand-over rule's figure.</param>
/// <param name="Approach">What the FO has read back about the approach in this arrival, as
/// <see cref="ArrivalApproach.CheckInPhrase"/> writes it ("the ILS runway 15", "vectors for
/// the ILS runway 15"); null when nothing was. In the descent and on the approach the
/// check-in then names this, not the arrival route.</param>
public sealed record CheckInContext(
    string? Greeting,
    string Callsign,
    FlightPhase Phase,
    bool OnGround,
    double AltitudeFt,
    string? ClearedLevel,
    string? Sid,
    string? Star,
    string? DepartureRunway,
    string? ArrivalRunway,
    string? Gate,
    string? SidSpoken = null,
    string? StarSpoken = null,
    double? DistanceToDepartureRunwayNm = null,
    double GroundSpeedKt = 0,
    double HoldingPointDistanceNm = 0.3,
    double? VerticalSpeedFpm = null,
    Core.Speech.RadioPhraseology Style = Core.Speech.RadioPhraseology.Icao,
    string? Approach = null);

/// <summary>
/// The check-in call after a hand-off, shaped on the SI copilot's own (2026-10-25 transcript):
/// "Good evening, climbing through 2,500 on KEMA5C." / "… climbing through FL180 for FL210 on
/// KEMA5C." / "… maintaining FL370." The arrival wording was not in that transcript; descent
/// and approach mirror the climb with the STAR and the runway. Pure.
/// </summary>
public static class CheckInComposer
{
    /// <summary>Below this ground speed the aircraft is "at" the holding point, not "approaching".</summary>
    public const double HoldingPointStoppedKt = 3;

    public static Readback? Compose(CheckInContext c)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (string.IsNullOrWhiteSpace(c.Callsign))
        {
            return null;
        }

        var head = c.Greeting is { Length: > 0 } greeting ? $"{greeting}, {c.Callsign}, " : $"{c.Callsign}, ";
        string body;
        if (c.OnGround && c.Phase is FlightPhase.TaxiIn or FlightPhase.LandingRollout or FlightPhase.Shutdown)
        {
            var runway = c.ArrivalRunway is { Length: > 0 } rwy ? $"runway {rwy} vacated, " : "";
            var stand = c.Gate is { Length: > 0 } gate ? $"request taxi to stand {RadioSpeech.Stand(gate)}." : "request taxi.";
            body = runway + stand;
        }
        else if (c.OnGround && c.Phase == FlightPhase.TaxiOut)
        {
            // EGLL 2026-11-01 (owner report): the Tower check-in at the holding point said
            // "taxiing to holding point runway 27R" and SI's tower answered with the taxi
            // clearance again. Within the hand-over rule's distance of the runway the FO
            // reports the holding point — "at" once stopped, "approaching" while rolling.
            var atHoldingPoint = c.DistanceToDepartureRunwayNm is { } nm && !double.IsNaN(nm) && nm <= c.HoldingPointDistanceNm;
            var where = atHoldingPoint ? (c.GroundSpeedKt < HoldingPointStoppedKt ? "at" : "approaching") : "taxiing to";
            body = c.DepartureRunway is { Length: > 0 } rwy
                ? $"{where} holding point runway {rwy}."
                : atHoldingPoint ? "at the holding point." : "taxiing for departure.";
        }
        else if (c.OnGround)
        {
            body = c.Gate is { Length: > 0 } gate ? $"stand {RadioSpeech.Stand(gate)}." : "on the ground.";
        }
        else
        {
            var level = LevelText(c.AltitudeFt);
            // Only a level still ahead in the direction of flight is "for …" (EGLL 2026-10-31:
            // the tower check-in at 1,200 ft said "for FL70" — the last flight-level clearance,
            // long passed, because the altitude clearance after it had not been read).
            // The vertical speed, when known, says what we are doing better than the phase
            // (EHAM 2026-11-01: "climbing through FL240 on Valk three Sierra" level at FL240 with
            // "when ready descend FL160" in hand — the phase was still Climb). Level = maintaining;
            // a real descent reads as one whatever the phase; unknown = the phase decides.
            var steady = c.VerticalSpeedFpm is { } vs && Math.Abs(vs) <= LevelFpm;
            var descending = c.Phase is FlightPhase.Descent or FlightPhase.Approach
                || (c.VerticalSpeedFpm is { } down && down < -LevelFpm);
            var climbing = !descending;
            var clearedFeet = ClearedLevelParser.Feet(c.ClearedLevel);
            var ahead = clearedFeet is null || (climbing ? clearedFeet > c.AltitudeFt : clearedFeet < c.AltitudeFt);
            var cleared = c.ClearedLevel is { Length: > 0 } cl && !string.Equals(cl, level, StringComparison.Ordinal) && ahead ? $" for {cl}" : "";
            switch (steady ? FlightPhase.Cruise : descending ? FlightPhase.Descent : c.Phase)
            {
                case FlightPhase.Cruise:
                    body = $"maintaining {level}.";
                    break;
                case FlightPhase.Descent:
                case FlightPhase.Approach:
                    // The crew's name for the procedure when known ("on Brookmans Park seven
                    // Foxtrot", 2026-10-29); the bare identifier otherwise, as the copilot said it.
                    // Once a heading or the approach clearance was read back, we are no longer
                    // on the arrival route (EFHK 2026-12-10: "on Lakut eight Mike, inbound
                    // runway 15" four minutes after the ILS clearance). The approach names its
                    // runway, so "inbound runway" goes with the route.
                    var onApproach = c.Approach is { Length: > 0 };
                    var star = onApproach
                        ? $" on {c.Approach}"
                        : (c.StarSpoken is { Length: > 0 } ? c.StarSpoken : c.Star) is { Length: > 0 } s ? $" on {s}" : "";
                    var inbound = !onApproach && c.Phase == FlightPhase.Approach && c.ArrivalRunway is { Length: > 0 } r ? $", inbound runway {r}" : "";
                    body = $"descending through {level}{cleared}{star}{inbound}.";
                    break;
                default:
                    var sid = (c.SidSpoken is { Length: > 0 } ? c.SidSpoken : c.Sid) is { Length: > 0 } d ? $" on {d}" : "";
                    body = $"climbing through {level}{cleared}{sid}.";
                    break;
            }
        }

        var transmit = head + body;
        return new Readback(transmit, RadioSpeech.Spoken(transmit, c.Style, c.Callsign), ReadbackKind.Readback);
    }

    /// <summary>Vertical speed within this of zero is "maintaining".</summary>
    public const double LevelFpm = 300;

    /// <summary>"2,500" below 10,000 ft (nearest 100), "FL180" from 10,000 ft (nearest 10).</summary>
    public static string LevelText(double altitudeFt)
    {
        if (altitudeFt >= 10_000)
        {
            var fl = (int)Math.Round(altitudeFt / 1000.0) * 10;
            return "FL" + fl.ToString(CultureInfo.InvariantCulture);
        }

        var feet = (int)Math.Round(Math.Max(0, altitudeFt) / 100.0) * 100;
        return feet.ToString("N0", CultureInfo.InvariantCulture);
    }
}

/// <summary>Turns a transmit text into TTS-safe speech: FL140 → "flight level one four zero",
/// 119.355 → "one one niner decimal three five five", 22R → "two two right", squawk and QNH
/// digit by digit, and the callsign's hyphens → spaces. Everything else is left to the voice.</summary>
public static partial class RadioSpeech
{
    [GeneratedRegex(@"\bFL(\d{2,3})\b", RegexOptions.CultureInvariant)]
    private static partial Regex Fl();

    [GeneratedRegex(@"\b(1[1-3]\d\.\d{1,3})\b", RegexOptions.CultureInvariant)]
    private static partial Regex Frequency();

    [GeneratedRegex(@"\b(\d{2})([LRC])\b", RegexOptions.CultureInvariant)]
    private static partial Regex RunwayDesignator();

    // "runway 3", "runway 03", "runway 4R", "runway 22": a designator after the word.
    [GeneratedRegex(@"\b(runway|rwy)\s+(\d{1,2})([LRC])?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedRunway();

    // A designator with its side and no "runway" before it ("via A, hold short 4R").
    [GeneratedRegex(@"\b(\d{1,2})([LRC])\b", RegexOptions.CultureInvariant)]
    private static partial Regex SidedRunway();

    /// <summary>A runway designator as ICAO says it: always two digits, each one spoken, then
    /// the side - "3" → "zero three", "4R" → "zero four right", "22" → "two two" (rc.19:
    /// "Holding point runway 3, ready for departure" and "4R" lost the leading zero).</summary>
    internal static string RunwayWords(string digits, string? side)
    {
        var spoken = Callouts.Aviation.ToDigits(digits.PadLeft(2, '0'));
        return side switch
        {
            "L" or "l" => spoken + " left",
            "R" or "r" => spoken + " right",
            "C" or "c" => spoken + " center",
            _ => spoken,
        };
    }

    [GeneratedRegex(@"\b(squawk|QNH|heading)\s+(\d{3,4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DigitGroups();

    [GeneratedRegex(@"^[A-Z]{0,2}\d{1,3}[A-Z]{0,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex CompactStand();

    // "stand 23", "Gate 17": a stand, gate or bay with a bare number of up to three digits.
    [GeneratedRegex(@"\b(stand|gate|bay)\s+(\d{1,3})\b(?![.,]\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareStand();

    /// <summary>A stand or gate designator spelled digit by digit for the radio (owner request
    /// 2026-10-29: SayIntentions' ATC voice and the FO both read "stand 311" as "three hundred
    /// and eleven"): "311" → "three-one-one", "546R" → "five-four-six-Romeo", "B16" →
    /// "Bravo-one-six" — SI's own hyphenated callsign style, which <see cref="Spoken"/> turns
    /// into spaces for the FO voice. A facility-prefixed name (SI's "Terminal 5A Gate 506",
    /// EGLL 2026-10-31) keeps its words and spells only the trailing designator — "Terminal 5A
    /// Gate five-zero-six" — so a stand number is never "five hundred and six". A plain
    /// "<word> <designator>" pair ("Stand 546R") and a blank are returned as written (pinned
    /// 2026-10-29).</summary>
    public static string Stand(string? stand)
    {
        if (string.IsNullOrWhiteSpace(stand))
        {
            return stand ?? "";
        }

        var trimmed = stand.Trim();
        var compact = trimmed.ToUpperInvariant();
        if (CompactStand().IsMatch(compact))
        {
            return Core.Speech.Phraseology.Spell(compact, "-");
        }

        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var last = words[^1].ToUpperInvariant();
        if (words.Length > 2 && CompactStand().IsMatch(last))
        {
            words[^1] = Core.Speech.Phraseology.Spell(last, "-");
            return string.Join(" ", words);
        }

        return trimmed;
    }

    // An altitude in a transmit text: "2,500", "10,000 feet", "3500 feet".
    [GeneratedRegex(@"\b(?:(\d{1,2}),(\d{3})\b|(\d{3,5})(?=\s*(?:feet|ft)\b))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Altitude();

    [GeneratedRegex(@"^(?:zero|one|two|three|four|five|six|seven|eight|nine|niner)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DigitWord();

    /// <summary>"icao" → <see cref="Core.Speech.RadioPhraseology.Icao"/>, "faa", "uk";
    /// anything else is ICAO (the <c>sayIntentions.phraseology</c> setting).</summary>
    public static Core.Speech.RadioPhraseology Style(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        "faa" => Core.Speech.RadioPhraseology.Faa,
        "uk" => Core.Speech.RadioPhraseology.Uk,
        _ => Core.Speech.RadioPhraseology.Icao,
    };

    /// <summary>The FO-voice form of a transmit text. <paramref name="style"/> is the pilot's
    /// phraseology (owner decision 2026-11-14, radio lines only): UK reads a whole-hundred
    /// flight level "flight level one hundred" (CAP 413), FAA says "point" in a frequency
    /// (AIM 4-2-8) and reads the flight number of <paramref name="callsign"/> in group form
    /// ("Speedbird eight fifty", JO 7110.65 2-4-20). Altitudes read "two thousand five
    /// hundred" / "one zero thousand" in every style — the three documents agree. Only what
    /// the FO SAYS changes; the text sent to SayIntentions is never touched.</summary>
    public static string Spoken(string transmit, Core.Speech.RadioPhraseology style = Core.Speech.RadioPhraseology.Icao, string? callsign = null)
    {
        ArgumentNullException.ThrowIfNull(transmit);

        if (style == Core.Speech.RadioPhraseology.Faa && GroupFormCallsign(callsign) is { } grouped)
        {
            transmit = transmit.Replace(callsign!.Trim(), grouped, StringComparison.OrdinalIgnoreCase);
        }

        var text = Fl().Replace(transmit, m =>
        {
            var level = m.Groups[1].Value;
            return style == Core.Speech.RadioPhraseology.Uk && level.Length == 3 && level.EndsWith("00", StringComparison.Ordinal)
                ? "flight level " + Core.Speech.NatoPhonetics.DigitWords[level[0] - '0'] + " hundred"
                : "flight level " + Callouts.Aviation.ToDigits(level);
        });
        text = Frequency().Replace(text, m =>
        {
            var spoken = Callouts.Aviation.ToDigits(m.Groups[1].Value);
            return style == Core.Speech.RadioPhraseology.Faa ? spoken.Replace("decimal", "point", StringComparison.Ordinal) : spoken;
        });
        text = Altitude().Replace(text, m =>
        {
            var digits = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[1].Value + m.Groups[2].Value;
            return Core.Speech.NumberWords.RadioAltitude(int.Parse(digits, CultureInfo.InvariantCulture));
        });
        if (style == Core.Speech.RadioPhraseology.Faa)
        {
            // FAA says a runway without the leading zero ("runway four right", AIM 4-2-8):
            // as written, as before.
            text = RunwayDesignator().Replace(text, m => Callouts.Aviation.ToDigits(m.Groups[1].Value) + " " + m.Groups[2].Value switch
            {
                "L" => "left",
                "R" => "right",
                _ => "center",
            });
        }
        else
        {
            // ICAO / UK: two digits, always (rc.19).
            text = NamedRunway().Replace(text, m => m.Groups[1].Value + " " + RunwayWords(m.Groups[2].Value, m.Groups[3].Success ? m.Groups[3].Value : null));
            text = SidedRunway().Replace(text, m => RunwayWords(m.Groups[1].Value, m.Groups[2].Value));
        }
        text = DigitGroups().Replace(text, m => m.Groups[1].Value + " " + Callouts.Aviation.ToDigits(m.Groups[2].Value));

        // A bare stand number on the radio is digits too ("Taxi to Gate 17" → "Gate one
        // seven", 2026-11-14); the cockpit's "gate twenty three" is Phraseology's and stays.
        text = BareStand().Replace(text, m => m.Groups[1].Value + " " + Callouts.Aviation.ToDigits(m.Groups[2].Value));

        // The callsign as SI writes it is already spoken digits joined by hyphens.
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            sb.Append(c == '-' && i > 0 && i + 1 < text.Length && char.IsLetter(text[i - 1]) && char.IsLetter(text[i + 1]) ? ' ' : c);
        }

        return sb.ToString();
    }

    /// <summary>SayIntentions' callsign with its trailing flight number in FAA group form:
    /// "Speedbird-eight-five-zero" → "Speedbird eight fifty". Null when the callsign has no
    /// trailing run of digit words (a letter suffix keeps it as SayIntentions wrote it).</summary>
    internal static string? GroupFormCallsign(string? callsign)
    {
        if (string.IsNullOrWhiteSpace(callsign))
        {
            return null;
        }

        var words = callsign.Trim().Split(['-', ' '], StringSplitOptions.RemoveEmptyEntries);
        var first = words.Length;
        while (first > 0 && DigitWord().IsMatch(words[first - 1]))
        {
            first--;
        }

        if (first == 0 || first == words.Length)
        {
            return null;
        }

        var digits = string.Concat(words[first..].Select(w => w.ToLowerInvariant() switch
        {
            "zero" => '0', "one" => '1', "two" => '2', "three" => '3', "four" => '4', "five" => '5',
            "six" => '6', "seven" => '7', "eight" => '8', _ => '9',
        }));
        return string.Join(" ", words[..first]) + " " + Core.Speech.NumberWords.GroupForm(digits);
    }
}
