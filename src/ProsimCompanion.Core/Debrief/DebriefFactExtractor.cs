using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ProsimCompanion.Core.Debrief;

/// <summary>Extracts <see cref="DebriefFacts"/> from a recorded session's JSONL event log.</summary>
public interface IDebriefFactExtractor
{
    DebriefFacts Extract(string sessionPath);
}

/// <summary>
/// Single-pass deterministic reader over the session JSONL (envelope fields: <c>timestamp</c>,
/// <c>type</c>, <c>payload</c>). Opens with FileShare.ReadWrite so it can read while the
/// event-log writer still holds the file; unparseable lines are skipped; it never throws —
/// any failure yields <see cref="DebriefFacts.Empty"/> with a warning.
///
/// <para>Event-name map (this codebase's actual <c>JsonlEventLog.Record</c> call sites — NOT
/// Prosim2FO's names):</para>
/// <list type="bullet">
/// <item><c>phase-changed</c> { previous, current, snapshot { iasKt, groundSpeedKt } } —
/// PascalCase phase names. Off-block = first entry into PushbackAndStart/TaxiOut; lift-off =
/// first TakeoffRoll→InitialClimb (snapshot iasKt); touchdown = first entry into
/// LandingRollout (snapshot groundSpeedKt); on-block = FIRST entry into Shutdown (a null
/// guard — Prosim2FO's last-wins bug inflated block time when Shutdown re-entered).</item>
/// <item><c>approach.gate</c> { gate, aglFt, result, criteria[{name, result}] } — one
/// <see cref="GateFact"/> each, with the first criterion whose result is "Fail".</item>
/// <item><c>checklist.voice</c> { name, phase } — a completion when phase == "end"
/// (distinct by name).</item>
/// <item><c>callout.fired</c> / <c>speech.suppressed</c> / <c>callout.degraded</c> — counts
/// (the arbiter records <c>speech.*</c> from its lifecycle events).</item>
/// <item><c>flow.advisory</c> { id, spoken } — distinct ids where spoken != false.</item>
/// <item><c>cabin.report</c> — count.</item>
/// <item><c>radio.set</c> / <c>radio.swapped</c> — radio tunes handled.</item>
/// <item><c>drill.completed</c> { id } — memory-item drills spoken (voice rehearsals are
/// indistinguishable from real detections in the current payload, so all count).</item>
/// <item><c>techlog.raised</c> / <c>techlog.rectified</c> — counts;
/// <c>techlog.carried</c> / <c>techlog.briefed</c> { open } — defects carried (max).</item>
/// <item><c>failure.detected</c> { id, title } / <c>failure.cleared</c> { id } — abnormals
/// (first title per id wins; cleared when a later cleared event names the id);
/// <c>failure.retracted</c> { id } takes the detection back — it went away before the FO had
/// begun to announce it (issue #240).</item>
/// <item><c>flight.route</c> { role, airport, runway } — origin/destination + runways
/// (emitted by the briefing service when a briefing resolves).</item>
/// <item><c>ofp.loaded</c> { origin, destination, flightNumber } / legacy
/// <c>airport-coordinates</c> { origin.icao, destination.icao } — the PLANNED route, used
/// for origin/destination only when no <c>flight.route</c> named them (issue #164: with
/// speech off no briefing ever ran, so the logbook, debrief and duty-day leg had no
/// airports). Last plan loaded before the landing wins; a plan loaded after landing is
/// the next sector's and is ignored.</item>
/// <item><c>flight-times</c> { takeoffFobKg, landingFobKg, onBlocksFobKg } — start fuel =
/// takeoff, final fuel = on blocks (landing while still taxiing in), used = the difference.
/// Issue #155 (owner's EGLL→EFHK debrief 2026-10-04: "burned 1.7 t, landing with 5.1 t"
/// on a 5 t flight): the figures used to be the FIRST and LAST <c>fuel.check</c>, which are
/// mid-cruise checks since #148 — never again; fuel.check is not a fuel source here.</item>
/// <item><c>touchdown</c> { verticalSpeedFpm, iasKt, groundSpeedKt, pitchDeg, bankDeg,
/// bounces, wentAround, outcome, accelerationYRaw* } — the touchdown recorder's one event per landing
/// (issue #146). The first that was not a go-around supplies the landing figures; the raw
/// acceleration fields are NOT read (unit unconfirmed). Absent in sessions recorded before
/// 2026-10: the facts stay null and the fold still succeeds.</item>
/// <item><c>flight-times</c> { offBlocksUtc, takeoffUtc, landingUtc, onBlocksUtc } — the
/// block/flight stamps (sim-clock UTC) on every change; first value of each kind wins.</item>
/// <item><c>log.warning</c> / <c>log.error</c> / <c>log.fatal</c> { source, component,
/// message, exceptionType, exceptionMessage, stackTop, threadId } — Warning-and-above log
/// events mirrored by the App's SessionEventLogSink (since 0.5.0). Not read here: the
/// support reducer clusters them; the debrief ignores them.</item>
/// </list>
/// </summary>
public sealed class DebriefFactExtractor : IDebriefFactExtractor
{
    private readonly ILogger<DebriefFactExtractor> _logger;

    public DebriefFactExtractor(ILogger<DebriefFactExtractor> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public DebriefFacts Extract(string sessionPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sessionPath) || !File.Exists(sessionPath))
            {
                return DebriefFacts.Empty;
            }

            DateTimeOffset? offBlock = null, onBlock = null, liftoff = null, touchdown = null;
            double? liftoffIas = null, touchdownGs = null;
            var gates = new List<GateFact>();
            int callouts = 0, suppressed = 0, degradations = 0, cabinReports = 0;
            int defectsRaised = 0, defectsRectified = 0, defectsCarried = 0;
            int radioTunes = 0, memoryDrills = 0;
            int rejectedTakeoffs = 0; // takeoff.rejected (issue #187)
            var checklists = new List<string>();
            double? takeoffFob = null, landingFob = null, onBlocksFob = null;
            var advisories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? origin = null, destination = null, depRunway = null, arrRunway = null;
            string? plannedOrigin = null, plannedDestination = null; // ofp.loaded fallback (#164)
            var diverted = false; // issue #184
            string? plannedDestinationBeforeDiversion = null, diversionReason = null;
            double? touchdownRate = null, touchdownIas = null, touchdownPitch = null;
            int? bounces = null;
            bool touchdownSeen = false, touchdownSettled = false;
            DateTimeOffset? stampOff = null, stampTakeoff = null, stampLanding = null, stampOn = null;
            var takeoffUnknown = false; // the app started in flight (issue #167): no takeoff edge, no takeoff fuel
            DateTimeOffset? scheduledOut = null, scheduledIn = null; // issue #185
            string? delayCode = null;
            int? delayMinutes = null;
            bool? onTime = null;
            string? foName = null; // the roster FO on this leg (issue #194)
            string? scenario = null; // the scheduled non-normal that fired (issue #197)
            FuelBurnFact? fuelBurn = null; // the cruise burn against the plan (2026-12-11)

            // failure id → (title, cleared); insertion-ordered so the debrief reads them in
            // the order they happened.
            var abnormals = new Dictionary<string, (string Title, bool Cleared)>(StringComparer.OrdinalIgnoreCase);
            var abnormalOrder = new List<string>();

            // ReadWrite share: the app's event-log writer still has the file open for append.
            using var stream = new FileStream(sessionPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue; // a torn/partial trailing line is expected while the writer is live
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeEl))
                    {
                        continue;
                    }

                    var type = typeEl.GetString();
                    var payload = root.TryGetProperty("payload", out var p) ? p : default;
                    DateTimeOffset? ts = root.TryGetProperty("timestamp", out var tsEl)
                        && tsEl.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(tsEl.GetString(), out var parsed)
                            ? parsed
                            : null;

                    switch (type)
                    {
                        case "phase-changed":
                        {
                            var to = Str(payload, "current");
                            var from = Str(payload, "previous");
                            if (ts is { } tv)
                            {
                                if (offBlock is null && (Is(to, "PushbackAndStart") || Is(to, "TaxiOut")))
                                {
                                    offBlock = tv;
                                }

                                if (liftoff is null && Is(from, "TakeoffRoll") && Is(to, "InitialClimb"))
                                {
                                    liftoff = tv;
                                    liftoffIas = Snap(payload, "iasKt");
                                }

                                if (touchdown is null && Is(to, "LandingRollout"))
                                {
                                    touchdown = tv;
                                    touchdownGs = Snap(payload, "groundSpeedKt");
                                }

                                if (onBlock is null && Is(to, "Shutdown"))
                                {
                                    onBlock = tv; // first-wins: re-entering Shutdown must not stretch block time
                                }
                            }

                            break;
                        }

                        case "approach.gate":
                        {
                            var name = Str(payload, "gate") ?? "?";
                            var agl = Num(payload, "aglFt") ?? 0;
                            var result = Str(payload, "result") ?? "?";
                            gates.Add(new GateFact(name, agl, result, FirstFailingCriterion(payload)));
                            break;
                        }

                        case "checklist.voice":
                        {
                            if (Is(Str(payload, "phase"), "end"))
                            {
                                var name = Str(payload, "name");
                                if (!string.IsNullOrWhiteSpace(name)
                                    && !checklists.Contains(name, StringComparer.OrdinalIgnoreCase))
                                {
                                    checklists.Add(name);
                                }
                            }

                            break;
                        }

                        case "callout.fired":
                            callouts++;
                            break;

                        case "speech.suppressed":
                            suppressed++;
                            break;

                        case "callout.degraded":
                            degradations++;
                            break;

                        case "flow.advisory":
                        {
                            var spoken = !(payload.ValueKind == JsonValueKind.Object
                                && payload.TryGetProperty("spoken", out var sp)
                                && sp.ValueKind == JsonValueKind.False);
                            var id = Str(payload, "id");
                            if (spoken && !string.IsNullOrWhiteSpace(id))
                            {
                                advisories.Add(id);
                            }

                            break;
                        }

                        case "cabin.report":
                            cabinReports++;
                            break;

                        case "radio.set":
                        case "radio.swapped":
                            radioTunes++;
                            break;

                        case "drill.completed":
                            memoryDrills++;
                            break;

                        case "techlog.raised":
                            defectsRaised++;
                            break;

                        case "techlog.rectified":
                            defectsRectified++;
                            break;

                        case "techlog.carried":
                        case "techlog.briefed":
                        {
                            if (Num(payload, "open") is { } open)
                            {
                                defectsCarried = Math.Max(defectsCarried, (int)open);
                            }

                            break;
                        }

                        case "failure.detected":
                        {
                            var id = Str(payload, "id");
                            if (!string.IsNullOrWhiteSpace(id) && !abnormals.ContainsKey(id))
                            {
                                abnormals[id] = (Str(payload, "title") ?? id, false);
                                abnormalOrder.Add(id);
                            }

                            break;
                        }

                        case "failure.cleared":
                        {
                            var id = Str(payload, "id");
                            if (!string.IsNullOrWhiteSpace(id) && abnormals.TryGetValue(id, out var known))
                            {
                                abnormals[id] = (known.Title, true);
                            }

                            break;
                        }

                        case "failure.retracted":
                        {
                            // Issue #240: the failure went away before the FO had begun to
                            // announce it — nothing was handled, so it is not a fact of the
                            // flight ("5 abnormals handled" on 2026-11-14 for five start-up
                            // detections). A later, real detection of the same id counts again.
                            var id = Str(payload, "id");
                            if (!string.IsNullOrWhiteSpace(id) && abnormals.Remove(id))
                            {
                                abnormalOrder.RemoveAll(known => string.Equals(known, id, StringComparison.OrdinalIgnoreCase));
                            }

                            break;
                        }

                        case "flight.diverted":
                        {
                            // Issue #184: the aircraft follows the new destination; the plan's
                            // one stays as the planned destination for the logbook and the day.
                            var to = Str(payload, "to");
                            var from = Str(payload, "from");
                            if (!string.IsNullOrWhiteSpace(to))
                            {
                                diverted = true;
                                plannedDestinationBeforeDiversion ??= string.IsNullOrWhiteSpace(from) ? destination ?? plannedDestination : from;
                                destination = to;
                                arrRunway = null;
                                diversionReason = Str(payload, "reason");
                            }

                            break;
                        }

                        case "flight.diversionCancelled":
                        {
                            if (diverted)
                            {
                                diverted = false;
                                destination = plannedDestinationBeforeDiversion ?? destination;
                                plannedDestinationBeforeDiversion = null;
                                diversionReason = null;
                            }

                            break;
                        }

                        case "flight.punctuality":
                        {
                            // Issue #185: the movement service's verdict at the OUT edge.
                            // A record of before rc.22 can have a delay of a day (the flight
                            // plan had another date than the simulator: 1431 minutes on
                            // 2026-12-22). That is no delay to speak of: the record is not used.
                            if (Num(payload, "delayMinutes") is { } recorded
                                && Math.Abs(recorded) > Aircraft.Acars.MovementMessageComposer.SameDayLimit.TotalMinutes)
                            {
                                break;
                            }

                            delayMinutes = Num(payload, "delayMinutes") is { } judged ? (int)Math.Round(judged) : delayMinutes;
                            onTime = payload.TryGetProperty("onTime", out var onTimeValue)
                                && onTimeValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                                ? onTimeValue.GetBoolean()
                                : onTime;
                            break;
                        }

                        case "flight.delayCode":
                        {
                            delayCode = Str(payload, "code") ?? delayCode;
                            delayMinutes = Num(payload, "delayMinutes") is { } coded ? (int)Math.Round(coded) : delayMinutes;
                            break;
                        }

                        case "scenario.fired":
                        {
                            scenario = Str(payload, "title") ?? scenario;
                            break;
                        }

                        case "persona.foOnDuty":
                        case "persona.rosterDraw":
                        case "persona.gateIntro":
                        {
                            // Issue #194: the roster FO on this leg; the last stamp wins (a
                            // mid-day re-draw changes who flew the rest of the leg).
                            foName = Str(payload, "name") ?? foName;
                            break;
                        }

                        case "flight.route":
                        {
                            var airport = Str(payload, "airport");
                            var runway = Str(payload, "runway");
                            if (Is(Str(payload, "role"), "arrival"))
                            {
                                if (!string.IsNullOrWhiteSpace(airport))
                                {
                                    destination = airport;
                                }

                                if (!string.IsNullOrWhiteSpace(runway))
                                {
                                    arrRunway = runway;
                                }
                            }
                            else
                            {
                                if (!string.IsNullOrWhiteSpace(airport))
                                {
                                    origin = airport;
                                }

                                if (!string.IsNullOrWhiteSpace(runway))
                                {
                                    depRunway = runway;
                                }
                            }

                            break;
                        }

                        case "takeoff.rejected":
                        {
                            rejectedTakeoffs++;
                            break;
                        }

                        case "ofp.loaded":
                        case "airport-coordinates":
                        {
                            // The planned route (#164). Only plans loaded before the landing
                            // count: one loaded after it is the next sector's (Mario's
                            // EDDM→LHDC session saw LHDC→EDDM arrive during the turnaround).
                            if (touchdown is not null || stampLanding is not null || touchdownSettled)
                            {
                                break;
                            }

                            var plannedFrom = Str(payload, "origin") ?? Nested(payload, "origin", "icao");
                            var plannedTo = Str(payload, "destination") ?? Nested(payload, "destination", "icao");
                            // Issue #185: the schedule for the punctuality figures.
                            scheduledOut = Time(payload, "scheduledOutUtc") ?? scheduledOut;
                            scheduledIn = Time(payload, "scheduledInUtc") ?? scheduledIn;
                            if (!string.IsNullOrWhiteSpace(plannedFrom))
                            {
                                plannedOrigin = plannedFrom;
                            }

                            if (!string.IsNullOrWhiteSpace(plannedTo))
                            {
                                plannedDestination = plannedTo;
                            }

                            break;
                        }

                        case "touchdown":
                        {
                            // The landing that stuck: the first touchdown that was not a
                            // go-around (first-wins, like the phase stamps above, so a
                            // second leg in the same session never overwrites the first).
                            // A session whose only touchdowns were go-arounds keeps the first.
                            var wentAround = Flag(payload, "wentAround");
                            if (!touchdownSettled && (!touchdownSeen || !wentAround))
                            {
                                touchdownRate = Num(payload, "verticalSpeedFpm");
                                touchdownIas = Num(payload, "iasKt");
                                touchdownPitch = Num(payload, "pitchDeg");
                                bounces = Num(payload, "bounces") is { } b ? (int)b : null;
                            }

                            touchdownSeen = true;
                            touchdownSettled |= !wentAround;
                            break;
                        }

                        case "fuel.burn-check":
                        {
                            if (Num(payload, "measuredKgh") is { } measured && Num(payload, "plannedKgh") is { } planned
                                && Num(payload, "deviationPercent") is { } deviation)
                            {
                                var outside = string.Equals(Str(payload, "outcome"), "outside", StringComparison.Ordinal);
                                // The worst stretch outside the tolerance stays; without one, the last stretch.
                                if (fuelBurn is not { Outside: true }
                                    || (outside && Math.Abs(deviation) > Math.Abs(fuelBurn.DeviationPercent)))
                                {
                                    fuelBurn = new FuelBurnFact(outside, measured, planned, deviation);
                                }
                            }

                            break;
                        }

                        case "flight-times":
                        {
                            stampOff ??= Time(payload, "offBlocksUtc");
                            stampTakeoff ??= Time(payload, "takeoffUtc");
                            stampLanding ??= Time(payload, "landingUtc");
                            stampOn ??= Time(payload, "onBlocksUtc");
                            takeoffFob ??= Num(payload, "takeoffFobKg");
                            landingFob ??= Num(payload, "landingFobKg");
                            onBlocksFob ??= Num(payload, "onBlocksFobKg");
                            takeoffUnknown |= Flag(payload, "takeoffUnknown");
                            break;
                        }
                    }
                }
            }

            // The phase edges first (they are this session's own observation); the flight-times
            // stamps as the fallback — a session that began in flight after an app restart has
            // no push/taxi edge, but the restored stamps carry the leg's off-blocks and takeoff
            // (issue #223, EHAM→EGLL 2026-11-01: leg two read no block, the day summary said
            // 77 minutes for a 131-minute day).
            //
            // Never one end from each: the edges are on the session's clock (real UTC) and the
            // stamps on the sim's clock, which the pilot may set to any hour. EGLL→LOWW
            // 2026-11-14, sim clock 1 h 16 min ahead, app restarted in flight: off-blocks from
            // the stamp (06:02Z sim) and on-blocks from the Shutdown edge (07:04Z real) read
            // "62 minutes block" for a 137-minute leg, and 39 minutes of flight for 114.
            var blockMin = Minutes(offBlock, onBlock) ?? Minutes(stampOff, stampOn);
            var flightMin = Minutes(liftoff, touchdown) ?? Minutes(stampTakeoff, stampLanding);
            double? startFob = takeoffFob;
            double? finalFob = onBlocksFob ?? landingFob;
            double? used = startFob is { } s0 && finalFob is { } f0 && s0 >= f0 ? s0 - f0 : null;

            return new DebriefFacts(
                blockMin, flightMin, liftoffIas, touchdownGs, gates,
                callouts, suppressed, checklists.Count, checklists,
                startFob, finalFob, used, advisories.ToList(), degradations,
                abnormalOrder.Select(id => new AbnormalFact(abnormals[id].Title, abnormals[id].Cleared)).ToList(),
                origin ?? plannedOrigin, destination ?? plannedDestination, depRunway, arrRunway, cabinReports,
                defectsRaised, defectsRectified, defectsCarried, radioTunes, memoryDrills,
                touchdownRate, touchdownIas, touchdownPitch, bounces,
                stampOff, stampTakeoff, stampLanding, stampOn,
                // A restored stamp (same session file) outranks the flag: the takeoff IS known.
                takeoffUnknown && stampTakeoff is null,
                diverted, diverted ? plannedDestinationBeforeDiversion : null, diverted ? diversionReason : null,
                scheduledOut, scheduledIn, delayCode,
                // The delay from the stamps when the movement service did not judge it.
                delayMinutes ?? Aircraft.Acars.MovementMessageComposer.DelayMinutes(scheduledOut, stampOff),
                onTime,
                rejectedTakeoffs,
                foName,
                scenario,
                fuelBurn);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Debrief fact extraction failed for {Path}", sessionPath);
            return DebriefFacts.Empty;
        }
    }

    private static bool Is(string? value, string expected)
        => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonElement payload, string field)
        => payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(field, out var v)
            && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

    /// <summary>A string one object deep: <c>payload.outer.field</c> (the legacy
    /// <c>airport-coordinates</c> shape, origin { icao }).</summary>
    private static string? Nested(JsonElement payload, string outer, string field)
        => payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(outer, out var o)
            && o.ValueKind == JsonValueKind.Object
                ? Str(o, field)
                : null;

    /// <summary>Whole minutes between two instants of the SAME clock; null when either is
    /// missing or the pair does not run forward.</summary>
    private static int? Minutes(DateTimeOffset? from, DateTimeOffset? to)
        => from is { } f && to is { } t && t > f ? (int)Math.Round((t - f).TotalMinutes) : null;

    private static double? Num(JsonElement payload, string field)
        => payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(field, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var d)
                ? d
                : null;

    private static bool Flag(JsonElement payload, string field)
        => payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(field, out var v)
            && v.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? Time(JsonElement payload, string field)
        => Str(payload, field) is { } text
            && DateTimeOffset.TryParse(
                text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    private static double? Snap(JsonElement payload, string field)
        => payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("snapshot", out var s)
            && s.ValueKind == JsonValueKind.Object
            && s.TryGetProperty(field, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var d)
                ? d
                : null;

    private static string? FirstFailingCriterion(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("criteria", out var criteria)
            || criteria.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var criterion in criteria.EnumerateArray())
        {
            if (criterion.ValueKind == JsonValueKind.Object
                && criterion.TryGetProperty("result", out var result)
                && Is(result.GetString(), "fail"))
            {
                return criterion.TryGetProperty("name", out var name) ? name.GetString() : null;
            }
        }

        return null;
    }
}
