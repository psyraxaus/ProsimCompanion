using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>The cross-feature signals the relay derives from GSX service lifecycle edges.</summary>
public enum GroundOpsRelaySignal
{
    RefuelServiceActive,
    RefuelCompleted,
    BoardingStarted,
    BoardingCompleted,
    DeboardingCompleted,
    DeiceCompleted,
}

/// <summary>
/// Pure mapping + once-per-cycle memory behind <see cref="GsxGroundOpsSignalRelay"/>
/// (issue #90). The lifecycle tracker latches each (service, event) once per cycle, but two
/// paths leak a second edge inside one turnaround: a service that drops out of the mirror
/// (Couatl/GSX restart, aircraft swap) loses its latches and re-fires on the next reading,
/// and the de-ice match is a substring over the service id, so two spellings in one mirror
/// ("Deice" + "De-Ice") each complete. The milestone consumers (prelim/final loadsheet,
/// outbound notifications, the holdover card) must hear each milestone once per cycle, so the
/// memory lives here, keyed by the SIGNAL rather than the service id, and is cleared only by
/// the real flight-cycle reset — never by a mirror vanish.
/// <para>The two phase-evidence signals (<see cref="GroundOpsRelaySignal.BoardingStarted"/>,
/// <see cref="GroundOpsRelaySignal.DeboardingCompleted"/>) are deliberately NOT latched: the
/// phase engine is idempotent and must never be starved of evidence, e.g. a sim reload on the
/// ground that never passes the arrival reset.</para>
/// Not thread-safe — the relay serializes calls (tracker events arrive on one thread).
/// </summary>
public sealed class GroundOpsSignalRelayCore
{
    private readonly HashSet<GroundOpsRelaySignal> _raisedThisCycle = [];
    private int? _deiceLvarState;
    private bool _deiceCompletedRaised;

    /// <summary>Maps one lifecycle edge to its signal, or null when the edge carries no
    /// cross-feature meaning. Pure; no memory involved.</summary>
    public static GroundOpsRelaySignal? Map(string serviceId, GsxServiceLifecycleEvent lifecycleEvent)
    {
        ArgumentNullException.ThrowIfNull(serviceId);

        if (serviceId.Equals(GsxServiceIds.Refueling, StringComparison.OrdinalIgnoreCase))
        {
            return lifecycleEvent switch
            {
                GsxServiceLifecycleEvent.Active => GroundOpsRelaySignal.RefuelServiceActive,
                GsxServiceLifecycleEvent.Completed => GroundOpsRelaySignal.RefuelCompleted,
                _ => null,
            };
        }

        if (serviceId.Equals(GsxServiceIds.Boarding, StringComparison.OrdinalIgnoreCase))
        {
            return lifecycleEvent switch
            {
                GsxServiceLifecycleEvent.Active => GroundOpsRelaySignal.BoardingStarted,
                GsxServiceLifecycleEvent.Completed => GroundOpsRelaySignal.BoardingCompleted,
                _ => null,
            };
        }

        if (serviceId.Equals(GsxServiceIds.Deboarding, StringComparison.OrdinalIgnoreCase))
        {
            return lifecycleEvent == GsxServiceLifecycleEvent.Completed
                ? GroundOpsRelaySignal.DeboardingCompleted
                : null;
        }

        // Service id tolerance: GSX has shipped "Deice"/"De-Ice"/"Deicing" spellings.
        if (lifecycleEvent == GsxServiceLifecycleEvent.Completed
            && serviceId.Replace("-", "").Contains("deic", StringComparison.OrdinalIgnoreCase))
        {
            return GroundOpsRelaySignal.DeiceCompleted;
        }

        return null;
    }

    /// <summary>True for the signals that fire at most once per flight cycle; false for the
    /// phase-evidence signals that always pass through.</summary>
    public static bool IsOncePerCycle(GroundOpsRelaySignal signal)
        => signal is not (GroundOpsRelaySignal.BoardingStarted or GroundOpsRelaySignal.DeboardingCompleted or GroundOpsRelaySignal.DeiceCompleted);

    /// <summary>
    /// De-icing completes once per TREATMENT, not once per cycle (EFHK 2026-12-11: two
    /// treatments in one departure; the second had no "de-icing complete" call and the
    /// holdover card kept the first one's start). Two witnesses, the first one wins:
    /// <c>L:FSDT_GSX_DEICING_STATE</c> reaching 6, and the Remote API's Completed edge (40-43 s
    /// later on the recorded treatments; on 2026-12-11 it did not come at all the second time).
    /// A new treatment is one the LVAR shows under way (4 Requested, 5 Active) - never a
    /// service edge alone, so the leak paths of issue #90 (a mirror vanish re-firing Completed,
    /// two spellings of the id) still raise nothing a second time.
    /// </summary>
    /// <returns>True when this LVAR reading completes a treatment that was not reported yet.</returns>
    public bool OnDeiceLvar(int state)
    {
        var first = _deiceLvarState is null;
        var changed = _deiceLvarState != state;
        _deiceLvarState = state;
        if (!changed)
        {
            return false;
        }

        if (state is 4 or 5)
        {
            _deiceCompletedRaised = false;
            return false;
        }

        if (state != 6 || _deiceCompletedRaised)
        {
            return false;
        }

        _deiceCompletedRaised = true;

        // The first reading of a session is a state, not an edge: a treatment that completed
        // before the app looked was reported by the session that saw it.
        return !first;
    }

    /// <summary>Decides whether an edge is relayed: returns the signal to raise, or null when
    /// the edge maps to nothing or its once-per-cycle signal already went out. Marks the
    /// signal raised when it returns it.</summary>
    public GroundOpsRelaySignal? TryTake(string serviceId, GsxServiceLifecycleEvent lifecycleEvent, out bool suppressed)
    {
        suppressed = false;
        var signal = Map(serviceId, lifecycleEvent);
        if (signal is null)
        {
            return null;
        }

        if (signal == GroundOpsRelaySignal.DeiceCompleted)
        {
            if (_deiceCompletedRaised)
            {
                suppressed = true;
                return null;
            }

            _deiceCompletedRaised = true;
            return signal;
        }

        if (!IsOncePerCycle(signal.Value))
        {
            return signal;
        }

        if (!_raisedThisCycle.Add(signal.Value))
        {
            suppressed = true;
            return null;
        }

        return signal;
    }

    /// <summary>True when the signal has already been relayed this cycle.</summary>
    public bool HasRaised(GroundOpsRelaySignal signal) => _raisedThisCycle.Contains(signal);

    /// <summary>The flight-cycle boundary (GSX arrival reset): every milestone may fire again.</summary>
    public void Reset()
    {
        _raisedThisCycle.Clear();
        _deiceCompletedRaised = false;
    }
}
