using System.Globalization;
using ProsimCompanion.Core.Debrief;

namespace ProsimCompanion.Core.Day;

/// <summary>Result of applying a completed leg's extracted facts: the filled leg, plus the
/// planned/actual pair when the destination deviated from a planned rotation (null/null
/// otherwise).</summary>
public sealed record LegFactsOutcome(DayLeg Leg, string? DeviationPlanned, string? DeviationActual);

/// <summary>
/// The pure day-mode state machine: every transition of the duty day
/// (<c>OnLeg → Turnaround → OnLeg → … → Ended</c>) as plain methods over <see cref="DayState"/>,
/// with the clock passed in and no I/O, timers, locking or speech — the companion service in
/// the Speech pillar owns those. This is the "extract a ProcessTick-style core" convention:
/// the whole multi-leg flow is testable by calling methods in sequence.
/// </summary>
public sealed class CompanyDayEngine
{
    /// <summary>The tracked day; null before the first start (or when no state was persisted).</summary>
    public DayState? Day { get; private set; }

    /// <summary>Adopts previously persisted state (an open day resumes across restarts).</summary>
    public void Resume(DayState? day) => Day = day;

    /// <summary>
    /// Drops the phantom leg an older build left behind (issue #212, audit row A3): before
    /// ADR-0019 the next leg started on the arrival's Preflight edge and took its route from
    /// the plan just FLOWN, so the day's last landing grew a never-flown leg that duplicated the
    /// previous one (EGLL 2026-11-01: `currentLegIndex 3`, leg 3 EHAM→EGLL after leg 2
    /// EHAM→EGLL). The signature is exact: the day is open and on a leg, the current leg never
    /// moved (no off-blocks, no session) and its route equals the completed leg before it.
    /// That leg is removed and the day put back in its turnaround; the next plan starts the
    /// real next leg. A genuine repeat of the same route (a there-and-back to the same field)
    /// is only at risk when it has not pushed back yet — it is re-created by the plan that
    /// began it. Returns the dropped index, or null when nothing matched.
    /// </summary>
    public int? DropPhantomLeg()
    {
        if (Day is not { IsOpen: true, State: DayPhase.OnLeg } day
            || day.Current is not { ActualOffUtc: null, SessionId: null } current
            || day.Legs.FirstOrDefault(l => l.Index == current.Index - 1) is not { ActualOnUtc: not null } previous
            || string.IsNullOrEmpty(current.From)
            || string.IsNullOrEmpty(current.To)
            || !string.Equals(current.From, previous.From, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(current.To, previous.To, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        day.Legs.Remove(current);
        day.CurrentLegIndex = previous.Index;
        day.State = DayPhase.Turnaround;
        return current.Index;
    }

    /// <summary>Starts a new day. False when a day is already open. With a rotation the day is
    /// <see cref="DayMode.Planned"/> and its legs are pre-filled; otherwise a single
    /// progressive leg is opened.</summary>
    public bool StartDay(RotationFile? rotation, int postFlightAllowanceMinutes, DateTimeOffset nowUtc)
    {
        if (Day is { IsOpen: true })
        {
            return false;
        }

        var nowIso = Iso(nowUtc);
        var day = new DayState
        {
            DayId = !string.IsNullOrWhiteSpace(rotation?.DayId)
                ? rotation!.DayId!
                : "day-" + nowUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
            StartedUtc = nowIso,
            State = DayPhase.OnLeg,
            Mode = rotation is not null ? DayMode.Planned : DayMode.Progressive,
            ReportTimeUtc = rotation?.ReportTimeUtc,
            PostFlightAllowanceMin = Math.Max(0, postFlightAllowanceMinutes),
            CurrentLegIndex = 1,
        };
        day.DutyStartUtc = day.ReportTimeUtc ?? nowIso;

        if (rotation is not null)
        {
            for (var i = 0; i < rotation.Legs.Count; i++)
            {
                var planned = rotation.Legs[i];
                day.Legs.Add(new DayLeg
                {
                    Index = i + 1,
                    From = planned.From,
                    To = planned.To,
                    FlightNo = planned.FlightNo,
                    ScheduledOffUtc = planned.ScheduledOffUtc,
                    ScheduledOnUtc = planned.ScheduledOnUtc,
                });
            }
        }

        if (day.Legs.Count == 0)
        {
            day.Legs.Add(new DayLeg { Index = 1 });
        }

        Day = day;
        return true;
    }

    /// <summary>Stamps the current leg's actual off-blocks on the first
    /// PushbackAndStart/TaxiOut edge. False when there is nothing to stamp (no open day, or
    /// already stamped).</summary>
    public bool StampOffBlocks(DateTimeOffset nowUtc)
    {
        if (Day is not { IsOpen: true } day || day.Current is not { ActualOffUtc: null } leg)
        {
            return false;
        }

        leg.ActualOffUtc = Iso(nowUtc);
        return true;
    }

    /// <summary>Shutdown while on a leg: stamps actual on-blocks and the leg's session id,
    /// then enters the turnaround. Returns the completed leg's index, or null when not on a
    /// leg. The leg's facts (block, route, approach…) are filled later by
    /// <see cref="ApplyLegFacts"/>, once the session-finalization step has the session log.</summary>
    public int? CompleteLeg(string? sessionId, DateTimeOffset nowUtc)
    {
        if (Day is not { IsOpen: true, State: DayPhase.OnLeg } day)
        {
            return null;
        }

        if (day.Current is { } leg)
        {
            leg.ActualOnUtc = Iso(nowUtc);
            leg.SessionId = sessionId;
        }

        day.State = DayPhase.Turnaround;
        day.IdleSinceUtc = Iso(nowUtc); // on-blocks starts the backstop; deboarding restarts it
        return day.CurrentLegIndex;
    }

    /// <summary>Deboarding complete in a turnaround (ADR-0019 §8, issue #217): the idle
    /// backstop counts from here, not from on-blocks. False when the day is not in a turnaround
    /// (a deboarding edge replayed on a leg, or no day).</summary>
    public bool MarkDeboarded(DateTimeOffset nowUtc)
    {
        if (Day is not { IsOpen: true, State: DayPhase.Turnaround } day)
        {
            return false;
        }

        day.IdleSinceUtc = Iso(nowUtc);
        return true;
    }

    /// <summary>Records the FO's end-of-duty offer (issue #217) so it is never made twice in a
    /// day. False when no day is open or it was already offered.</summary>
    public bool MarkEndOfDutyOffered(DateTimeOffset nowUtc)
    {
        if (Day is not { IsOpen: true } day || day.EndOfDutyOfferedUtc is not null)
        {
            return false;
        }

        day.EndOfDutyOfferedUtc = Iso(nowUtc);
        return true;
    }

    /// <summary>A different OFP loaded while in a turnaround (ADR-0019 §1/§5 — the leg begins on
    /// its plan, never on the Preflight edge): advances to the next leg (appending one when the
    /// rotation ran out, chaining From = previous To) and returns it; null when the day is not
    /// in a turnaround. The caller rotates the event-log session BEFORE calling this.</summary>
    public DayLeg? StartNextLeg()
    {
        if (Day is not { IsOpen: true, State: DayPhase.Turnaround } day)
        {
            return null;
        }

        var next = day.CurrentLegIndex + 1;
        day.CurrentLegIndex = next;
        if (day.Legs.All(l => l.Index != next))
        {
            day.Legs.Add(new DayLeg
            {
                Index = next,
                From = day.Legs.FirstOrDefault(l => l.Index == next - 1)?.To,
            });
        }

        day.State = DayPhase.OnLeg;
        day.IdleSinceUtc = null; // the next leg began: the backstop clock stops
        return day.Current;
    }

    /// <summary>
    /// Seeds the OPEN leg's route from the loaded OFP (issue #164). Before this, a progressive
    /// leg had no From/To until the Order-40 finalization step filled them at shutdown — the
    /// Duty Day page showed "---- → ----" for the whole flight (owner, EFHK→EGCC 2026-10-10)
    /// and, for a pilot with speech off, forever (Mario, EDDM→LHDC: no briefing → no
    /// <c>flight.route</c> → no airports, ever). Rules: only the current leg, only while it is
    /// open (no actual on-blocks) and the day is on a leg; a progressive leg follows the OFP
    /// (a wrong-then-right OFP ends right); a planned leg keeps its plan and only fills gaps
    /// (so a destination deviation stays detectable). Reality still wins at shutdown via
    /// <see cref="ApplyLegFacts"/>. Returns the leg when anything changed, else null.
    /// </summary>
    public DayLeg? SeedRouteFromOfp(string? origin, string? destination, string? flightNo)
    {
        if (Day is not { IsOpen: true, State: DayPhase.OnLeg } day
            || day.Current is not { ActualOnUtc: null } leg)
        {
            return null;
        }

        var changed = false;
        var planned = day.Mode == DayMode.Planned;
        changed |= Apply(origin, leg.From, planned, v => leg.From = v);
        changed |= Apply(destination, leg.To, planned, v => leg.To = v);
        changed |= Apply(flightNo, leg.FlightNo, planned, v => leg.FlightNo = v);
        return changed ? leg : null;

        static bool Apply(string? value, string? current, bool fillGapsOnly, Action<string> set)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var next = value.Trim().ToUpperInvariant();
            if (fillGapsOnly && !string.IsNullOrEmpty(current))
            {
                return false;
            }

            if (string.Equals(current, next, StringComparison.Ordinal))
            {
                return false;
            }

            set(next);
            return true;
        }
    }

    /// <summary>
    /// Fills a completed leg's facts from its session log extraction, keyed by session id so a
    /// late or replayed finalization can never write into the wrong leg. Route follows reality
    /// (extracted origin/destination win); in planned mode a destination mismatch records the
    /// deviation once and then follows reality too. Stabilized uses the ONE logbook-aligned
    /// rule: any unstable gate → false, else any stable gate → true, none judged → null.
    /// </summary>
    public LegFactsOutcome? ApplyLegFacts(string sessionId, DebriefFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var leg = Day?.Legs.FirstOrDefault(
            l => string.Equals(l.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        if (leg is null)
        {
            return null;
        }

        leg.BlockMinutes = facts.BlockMinutes;
        leg.FlightMinutes = facts.FlightMinutes;
        leg.FuelUsedKg = facts.FuelUsedKg ?? leg.FuelUsedKg; // the day's debrief totals it (#222)
        leg.Landed = facts.TouchdownGroundSpeedKt is not null || facts.FlightMinutes is not null;
        leg.Abnormals = facts.Abnormals.Count;
        leg.MemoryDrills = facts.MemoryDrills;
        leg.DefectsRaised = facts.DefectsRaised;
        leg.DefectsRectified = facts.DefectsRectified;
        leg.Stabilized = OverallStabilized(facts);
        if (!string.IsNullOrWhiteSpace(facts.FoName))
        {
            leg.FoName = facts.FoName; // the roster FO on the leg (issue #194)
        }

        if (!string.IsNullOrWhiteSpace(facts.Origin))
        {
            leg.From = facts.Origin;
        }

        string? deviationPlanned = null;
        string? deviationActual = null;
        if (!string.IsNullOrWhiteSpace(facts.Destination))
        {
            var actual = facts.Destination!;
            if (Day!.Mode == DayMode.Planned
                && !string.IsNullOrEmpty(leg.To)
                && leg.Deviation is null
                && !string.Equals(leg.To, actual, StringComparison.OrdinalIgnoreCase))
            {
                deviationPlanned = leg.To;
                deviationActual = actual;
                leg.Deviation = $"planned {leg.To}, flew {actual}";
            }

            leg.To = actual; // follow reality
        }

        return new LegFactsOutcome(leg, deviationPlanned, deviationActual);
    }

    /// <summary>Closes the day and returns it (for the summary/logbook fold); null when no day
    /// is open.</summary>
    public DayState? EndDay()
    {
        if (Day is not { IsOpen: true } day)
        {
            return null;
        }

        day.State = DayPhase.Ended;
        return day;
    }

    /// <summary>
    /// Closes the open day as ABANDONED (issue #239) and forgets it: the day is not the day in
    /// progress any more and nothing of it is resumed — the engine is back at "no day", the
    /// state a hand-emptied <c>daystate.json</c> gave. The legs without an actual on-blocks
    /// (the unfinished sector, and the sectors of a planned rotation never begun) are removed
    /// from the returned state, so the logbook day record built from it holds flown legs only
    /// and its duty ends at the last on-blocks (<see cref="DayMath.DutyMinutes"/> for a closed
    /// day). Null when no day is open.
    /// </summary>
    public DayState? AbandonDay()
    {
        if (Day is not { IsOpen: true } day)
        {
            return null;
        }

        day.Legs.RemoveAll(l => string.IsNullOrEmpty(l.ActualOnUtc));
        day.CurrentLegIndex = day.Legs.Count == 0 ? 0 : day.Legs.Max(l => l.Index);
        day.State = DayPhase.Ended;
        Day = null;
        return day;
    }

    /// <summary>The derived view for the given moment; null when no day exists.</summary>
    public DayView? BuildView(DateTimeOffset nowUtc)
        => Day is null ? null : DayMath.BuildView(Day, nowUtc);

    /// <summary>The one line the debrief appends for day context: "Leg 2 of 4 complete." in a
    /// planned multi-leg day, "Leg 2 complete." otherwise; null when no day is open.</summary>
    public string? DebriefContextLine
        => Day is { IsOpen: true } day
            ? day.Mode == DayMode.Planned && day.Legs.Count > 1
                ? $"Leg {day.CurrentLegIndex} of {day.Legs.Count} complete."
                : $"Leg {day.CurrentLegIndex} complete."
            : null;

    /// <summary>The FDP warning's table and settings (issue #189); null = the warning is off.
    /// Set by the service from the options and the user's ftl-easa.json.</summary>
    public FdpConfiguration? FdpConfiguration { get; set; }

    /// <summary>The FDP picture for the open or last day; null with the warning off.</summary>
    public FdpStatus? Fdp(DateTimeOffset nowUtc)
        => Day is { } day && FdpConfiguration is { Enabled: true } configuration ? FdpCalculator.Evaluate(day, configuration, nowUtc) : null;

    /// <summary>The full snapshot the <see cref="DayStatusStore"/> publishes to the web page.</summary>
    public DaySnapshot BuildSnapshot(DateTimeOffset nowUtc)
    {
        if (Day is not { } day)
        {
            return DaySnapshot.Empty;
        }

        var legs = day.Legs
            .OrderBy(l => l.Index)
            .Select(l => new DayLegView(
                l.Index, l.From, l.To, l.FlightNo, l.ScheduledOffUtc, l.ScheduledOnUtc,
                l.ActualOffUtc, l.ActualOnUtc, l.BlockMinutes, l.Landed, l.Stabilized, l.Deviation, l.FoName))
            .ToList();
        return new DaySnapshot(
            DayMath.BuildView(day, nowUtc), legs, DebriefContextLine, Fdp(nowUtc), day.DayId,
            // The tech log counts MEL days from here while the day is open.
            day.IsOpen ? DayMath.ParseUtc(day.DutyStartUtc) ?? DayMath.ParseUtc(day.StartedUtc) : null);
    }

    private static string Iso(DateTimeOffset t) => t.ToString("O", CultureInfo.InvariantCulture);

    private static bool? OverallStabilized(DebriefFacts facts)
    {
        if (facts.Gates.Any(g => string.Equals(g.Result, "unstable", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (facts.Gates.Any(g => string.Equals(g.Result, "stable", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return null;
    }
}
