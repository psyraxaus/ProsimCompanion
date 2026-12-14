namespace ProsimCompanion.Core.State;

/// <summary>
/// Cross-feature ground-operation edges, published by the GSX pillar and consumed by the
/// flight-data pillar (feature projects never reference each other — this Core hub is the
/// seam). Events fire on the publisher's thread; subscribers must not block.
/// </summary>
public sealed class GroundOpsSignals
{
    /// <summary>GSX Refueling service went Active — the predecessor's preliminary-loadsheet
    /// trigger.</summary>
    public event Action? RefuelServiceActive;

    /// <summary>The refuel sync skipped the transfer for tankering while GSX Refueling ran
    /// anyway (the FOB already met the plan): the crew animation and the Completed edge still
    /// happen, but no fuel moved. Consumers that announce "refueling complete" must stay
    /// silent — 2026-09-28 EDDN (ticket t-20260929-1933): "refueling complete, 9.6 tonnes"
    /// was spoken for a 4,800 kg plan on a 9,576 kg FOB.</summary>
    public event Action? RefuelSkippedForTankering;

    /// <summary>GSX Boarding went Active — the phase engine's Preflight → Departure evidence
    /// (owner decision 2026-09-20: the departure is "in progress" once passengers board).</summary>
    public event Action? BoardingStarted;

    /// <summary>GSX Boarding completed — the final-loadsheet trigger (after a crew-realism
    /// delay owned by the subscriber).</summary>
    public event Action? BoardingCompleted;

    /// <summary>The ground-ops cycle reset for a new leg: raised at the GSX arrival reset and,
    /// since ADR-0019 §6 (issue #213), when a DIFFERENT plan lands at the stand before boarding
    /// has started. Loadsheet caches, edition counters, upcall and notification latches reset
    /// here. The argument says which of the two it is — the arrival-side state (the startup
    /// resync's turnaround LVARs, the flight-state snapshot) must survive a new-plan reset,
    /// which only concerns the departure. The kind travels WITH the event (review 2026-11-05):
    /// a shared "last kind" property read on the raising thread was wrong whenever two resets
    /// raced from different threads (the GSX arrival edge vs the SimBrief poller). A handler
    /// that treats both kinds alike says so in its signature (<c>FlightCycleResetKind _</c>).</summary>
    public event Action<FlightCycleResetKind>? FlightCycleReset;

    /// <summary>GSX de-icing completed; the argument is the applied fluid type (1=Type I …
    /// 4=Type IV, 0 = unknown) as the GSX relay resolved it — the fluid-menu entry the app
    /// answered, else <c>L:FSDT_GSX_DEICING_TYPE</c> read as a zero-based index
    /// (<see cref="Deice.DeiceAppliedFluid.Resolve"/>, issue #166: never the raw LVAR, which
    /// read 3 for Type IV on 2026-11-14). Arms the holdover card.</summary>
    public event Action<int>? DeiceCompleted;

    /// <summary>The arrival is done with the aircraft (deboarding completed): the phase
    /// engine may now treat a parked, beacon-off Shutdown as the start of the next leg's
    /// Preflight. Without it the engine stays in Shutdown — 2026-08-29 ESSA: a time-only
    /// turnaround rule flipped to Preflight 30 s after shutdown, ground prep repositioned the
    /// aircraft under the passengers and departure services ran mid-deboarding.</summary>
    public event Action? ArrivalCompleted;

    // ---- milestones added for the outbound notifications (issue #151). Raised by the feature
    // that owns the fact (GSX relay, GSX sequencer, cabin crew, flight progress); consumed by
    // the Core notification source. Nothing here waits on a listener.

    /// <summary>GSX reported the refuelling service completed (the truck is done).</summary>
    public event Action? RefuelCompleted;

    /// <summary>Every departure service completed or was skipped: ready for pushback.</summary>
    public event Action? DepartureServicesCompleted;

    /// <summary>The purser reported the cabin secure.</summary>
    public event Action? CabinSecured;

    /// <summary>The once-per-flight top-of-descent lead crossing (issue #145); the payload is
    /// the estimate behind it.</summary>
    public event Action<Flight.TodApproaching>? TodApproaching;

    public void RaiseRefuelCompleted() => RefuelCompleted?.Invoke();

    public void RaiseDepartureServicesCompleted() => DepartureServicesCompleted?.Invoke();

    public void RaiseCabinSecured() => CabinSecured?.Invoke();

    public void RaiseTodApproaching(Flight.TodApproaching estimate) => TodApproaching?.Invoke(estimate);

    public void RaiseRefuelServiceActive() => RefuelServiceActive?.Invoke();

    public void RaiseRefuelSkippedForTankering() => RefuelSkippedForTankering?.Invoke();

    public void RaiseArrivalCompleted() => ArrivalCompleted?.Invoke();

    /// <summary>True from GSX Boarding going Active until it completes or the cycle resets.
    /// A queryable latch beside the <see cref="BoardingStarted"/> edge (issue #168): the phase
    /// engine re-raises its own boarding latch from this after a genuine session reset, so a
    /// Preflight re-classified mid-boarding goes back to Departure instead of sitting on
    /// PREFLIGHT until the push (EGCC 2026-10-11: 26 minutes).</summary>
    public bool BoardingUnderway => Volatile.Read(ref _boardingUnderway) == 1;

    private int _boardingUnderway;

    public void RaiseBoardingStarted()
    {
        Volatile.Write(ref _boardingUnderway, 1);
        BoardingStarted?.Invoke();
    }

    public void RaiseBoardingCompleted()
    {
        Volatile.Write(ref _boardingUnderway, 0);
        BoardingCompleted?.Invoke();
    }

    public void RaiseFlightCycleReset() => RaiseFlightCycleReset(FlightCycleResetKind.Arrival);

    /// <summary>Raises the cycle reset with its reason (see <see cref="FlightCycleResetKind"/>).</summary>
    public void RaiseFlightCycleReset(FlightCycleResetKind kind)
    {
        Volatile.Write(ref _boardingUnderway, 0);
        FlightCycleReset?.Invoke(kind);
    }

    public void RaiseDeiceCompleted(int fluidType) => DeiceCompleted?.Invoke(fluidType);

    /// <summary>One pushback milestone (owner request 2026-11-07, plan V2): raised by the GSX
    /// pushback tick on the LVAR edge or the sequence step, spoken by the pushback crew.</summary>
    public event Action<PushbackStage>? PushbackProgress;

    public void RaisePushbackProgress(PushbackStage stage) => PushbackProgress?.Invoke(stage);

    /// <summary>The pilot asked for pushback ("request pushback", the web or Stream Deck key)
    /// or GSX's pushback service was requested on its own menu (rc.19, 2026-12-15) — the
    /// moment the FO says what is still open about de-icing. May be raised more than once per
    /// departure; subscribers keep their own once-only rule.</summary>
    public event Action? PushbackRequested;

    public void RaisePushbackRequested() => PushbackRequested?.Invoke();

    /// <summary>GSX did not take the de-icing request made after the pushback
    /// (<c>gsx.deice.location = remotePad</c>, rc.19) — the FO says so. The argument is the
    /// departure airport, empty when not known.</summary>
    public event Action<string>? DeicePadUnavailable;

    public void RaiseDeicePadUnavailable(string icao) => DeicePadUnavailable?.Invoke(icao);
}

/// <summary>Why a <see cref="GroundOpsSignals.FlightCycleReset"/> was raised.</summary>
public enum FlightCycleResetKind
{
    /// <summary>The arrival boundary (TaxiIn → Shutdown): the whole cycle, arrival side
    /// included, starts over for the turnaround.</summary>
    Arrival,

    /// <summary>A different plan landed at the stand before boarding started (ADR-0019 §6,
    /// issue #213): the departure side starts over; the arrival side (deboarding, GPU, jetway,
    /// the turnaround LVARs, the restart snapshot) is left as it stands.</summary>
    NewPlan,
}
