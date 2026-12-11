using ProsimCompanion.Core.Aircraft.Ofp;

namespace ProsimCompanion.Core.Day;

/// <summary>
/// "The duty day is over and nothing new was planned": from the end of the duty day until a
/// flight plan with another plan id is loaded or a new duty day starts, the crew stays quiet
/// and the old plan is not handled again.
/// <para>LGTS 2026-12-11 (rc.15, FIN1897): 06:22:46Z day.ended; at 06:25:39Z the phase went
/// Preflight on the plan just flown and the app spoke the tech log brief, noted the arrival
/// gate as the departure gate, called "a few passengers still to board" and ran a "new OFP"
/// SimBrief reload for the same plan 196419102.</para>
/// <para>Not kept across an app restart: a restart after the end of duty starts without a
/// plan cycle of its own, and the day-end already cleared the flight-state snapshot.</para>
/// </summary>
public sealed class AfterDutyQuiet : IDisposable
{
    private readonly DutyDaySignals _signals;
    private readonly OfpStore _ofp;
    private readonly object _gate = new();
    private bool _quiet;
    private string? _endedOnPlanId;

    public AfterDutyQuiet(DutyDaySignals signals, OfpStore ofp)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(ofp);
        _signals = signals;
        _ofp = ofp;
        _signals.DayEnded += OnDayEnded;
        _signals.DayStarted += OnDayStarted;
        _ofp.Changed += OnOfpChanged;
    }

    /// <summary>True from the end of the duty day until another plan or a new day.</summary>
    public bool IsQuiet
    {
        get
        {
            lock (_gate)
            {
                return _quiet;
            }
        }
    }

    /// <summary>Raised when <see cref="IsQuiet"/> changes, on the raiser's thread.</summary>
    public event Action? Changed;

    public void Dispose()
    {
        _signals.DayEnded -= OnDayEnded;
        _signals.DayStarted -= OnDayStarted;
        _ofp.Changed -= OnOfpChanged;
    }

    private void OnDayEnded(DutyDayEnded ended) => Set(true, OfpPlanIdentity.PlanId(_ofp.Current));

    private void OnDayStarted() => Set(false, null);

    private void OnOfpChanged(object? sender, EventArgs e)
    {
        var planId = OfpPlanIdentity.PlanId(_ofp.Current);
        lock (_gate)
        {
            // The same plan loaded again (a refresh, a restore) is not a new flight plan.
            if (!_quiet || planId is null || string.Equals(planId, _endedOnPlanId, StringComparison.Ordinal))
            {
                return;
            }
        }

        Set(false, null);
    }

    private void Set(bool quiet, string? endedOnPlanId)
    {
        lock (_gate)
        {
            if (_quiet == quiet)
            {
                _endedOnPlanId = quiet ? endedOnPlanId : null;
                return;
            }

            _quiet = quiet;
            _endedOnPlanId = quiet ? endedOnPlanId : null;
        }

        Changed?.Invoke();
    }
}
