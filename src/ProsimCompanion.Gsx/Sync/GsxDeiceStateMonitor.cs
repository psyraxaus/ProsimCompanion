using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Deice;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Reads GSX's de-icing LVAR pair — <c>L:FSDT_GSX_DEICING_STATE</c> (first read in this app,
/// 2026-10-09) and <c>L:FSDT_GSX_DEICING_TYPE</c> — and publishes every transition to the GSX
/// diagnostics page, the decision log and a <c>gsx-deice-state</c> session event. This class
/// is the evidence; since 2026-12-12 the state acts in two other places: the trigger slot
/// takes a state of 4 or more as GSX's confirmation of a DeIce call, and the signal relay
/// takes state 6 as the completed treatment (the holdover card arms on it - the recorded
/// treatments, docs/integrations/gsx.md §2, show state 6 some 43 s ahead of the Remote API's
/// Completed edge, and on 2026-12-11 that edge did not come at all for a second treatment).
/// Also reads <c>L:FSDT_GSX_DEICE_STATE</c>, the name the manual prints for the same state
/// (GSX manual 4.1.2 p.106): its value rides on every event and its own changes are a Debug
/// line, so one de-iced departure shows which name GSX drives. Nothing depends on it.
/// Startup module: construction subscribes; the host calls <see cref="Start"/>.
/// </summary>
public sealed class GsxDeiceStateMonitor : Core.Hosting.IStartupModule, IDisposable
{
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GsxDeiceStateMonitor> _logger;
    private readonly IDataRefSubscription<double> _state;
    private readonly IDataRefSubscription<double> _type;
    private readonly IDataRefSubscription<double> _stateManualName;
    private readonly object _gate = new();
    private int _lastState = -1;
    private int _lastType = -1;
    private int? _lastStateManualName;

    public GsxDeiceStateMonitor(
        ISimVars simVars,
        GsxDiagnosticsStore diagnostics,
        JsonlEventLog eventLog,
        ILogger<GsxDeiceStateMonitor> logger)
    {
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _diagnostics = diagnostics;
        _eventLog = eventLog;
        _logger = logger;
        _state = simVars.Subscribe(GsxLvarNames.DeicingState);
        _type = simVars.Subscribe(GsxLvarNames.DeicingType);
        _stateManualName = simVars.Subscribe(GsxLvarNames.DeiceStateManual);
    }

    public void Start()
    {
        _state.ValueChanged += OnChanged;
        _type.ValueChanged += OnChanged;
        _stateManualName.ValueChanged += OnManualNameChanged;
        OnChanged(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _state.ValueChanged -= OnChanged;
        _type.ValueChanged -= OnChanged;
        _stateManualName.ValueChanged -= OnManualNameChanged;
        _state.Dispose();
        _type.Dispose();
        _stateManualName.Dispose();
    }

    /// <summary>The per-service state convention as a label: 1–6 as GSX manual 4.1.2 p.106
    /// lists them (2 = not available, 3 = bypassed — neither seen on this LVAR yet); 0 is
    /// what the rig reads at rest and the manual does not list. Display text only.</summary>
    public static string Label(int state) => state switch
    {
        0 => "0 (not reported / none)",
        1 => "1 Callable",
        2 => "2 Not available",
        3 => "3 Bypassed",
        4 => "4 Requested",
        5 => "5 Active",
        6 => "6 Completed",
        _ => $"{state} (unknown)",
    };

    /// <summary>The fluid the type LVAR names while a treatment is Active (5) or Completed (6),
    /// read as a zero-based index — "Type IV" for 3 (issue #166: 0 with Type I on 2026-10-10,
    /// 3 with Type IV picked on 2026-11-14; inferred, not documented). Null at any other state:
    /// at rest the LVAR reads 0, or still holds the last treatment's value, and names nothing.</summary>
    public static string? AssumedFluid(int state, int type)
        => state is 5 or 6 && DeiceAppliedFluid.FromLvar(type) is { } fluidType ? DeiceAppliedFluid.Label(fluidType) : null;

    private void OnChanged(object? sender, EventArgs e)
    {
        try
        {
            // Nothing reported yet (SimConnect absent, GSX absent): keep the page at "—".
            if (_state.RawValue is null && _type.RawValue is null)
            {
                return;
            }

            var state = (int)_state.Value;
            var type = (int)_type.Value;
            lock (_gate)
            {
                if (state == _lastState && type == _lastType)
                {
                    return;
                }

                var previous = _lastState;
                _lastState = state;
                _lastType = type;
                _diagnostics.UpdateDeiceLvars(new GsxDeiceLvarView(DateTimeOffset.UtcNow, state, Label(state), type));
                var assumed = AssumedFluid(state, type);
                if (assumed is null)
                {
                    _logger.LogInformation(
                        "GSX de-icing LVARs: state {State} ({Label}), fluid type {Type} (was state {Previous})",
                        state, Label(state), type, previous);
                }
                else
                {
                    _logger.LogInformation(
                        "GSX de-icing LVARs: state {State} ({Label}), fluid type {Type} = {Assumed} as a zero-based index (assumed, not documented) (was state {Previous})",
                        state, Label(state), type, assumed, previous);
                }

                // deiceStateManualName: L:FSDT_GSX_DEICE_STATE, the name the manual prints (p.106), at
                // this moment; left out of the event (null is not written) when the sim never delivered
                // it. Evidence for which name GSX drives — nothing reads it back.
                _eventLog.Record("gsx-deice-state", new { state, label = Label(state), fluidType = type, fluidAssumed = assumed, previousState = previous, deiceStateManualName = ManualNameValue() });

                // EFHK 2026-10-10 (issue #166): state 6 arrived 43 s BEFORE the Remote API's
                // Completed edge and the fluid type read 0 throughout. Until 2026-12-12 it was
                // logged only; the signal relay now completes the treatment on it.
                if (state == 6)
                {
                    _logger.LogInformation(
                        "GSX de-icing LVAR reports Completed (state 6) — the treatment is complete; the holdover card arms on the first of this and the Remote API Completed edge (fluid type LVAR {Type})",
                        type);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "De-icing LVAR update failed");
        }
    }

    private int? ManualNameValue() => _stateManualName.RawValue is null ? null : (int)_stateManualName.Value;

    /// <summary>A change of the manual's LVAR name alone: a Debug line, no event, no state — the
    /// <c>gsx-deice-state</c> event of the next DEICING_STATE / TYPE change carries its value.</summary>
    private void OnManualNameChanged(object? sender, EventArgs e)
    {
        try
        {
            var value = ManualNameValue();
            int? previous;
            lock (_gate)
            {
                if (value == _lastStateManualName)
                {
                    return;
                }

                previous = _lastStateManualName;
                _lastStateManualName = value;
            }

            _logger.LogDebug(
                "GSX de-icing LVAR L:FSDT_GSX_DEICE_STATE (the manual's name): {Value} (was {Previous}); L:FSDT_GSX_DEICING_STATE reads {State}",
                value,
                previous,
                (int)_state.Value);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "De-icing LVAR (manual name) update failed");
        }
    }
}
