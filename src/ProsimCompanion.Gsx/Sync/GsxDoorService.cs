using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Drives the ProSim aircraft doors from GSX activity, the predecessor's proven model with the
/// ProSim door state authoritative throughout:
///
/// - GSX's door-request toggles (<c>AIRCRAFT_CARGO_n_TOGGLE</c> rising = open that cargo door,
///   <c>AIRCRAFT_SERVICE_n_TOGGLE</c> rising = toggle the right-side catering door);
/// - cargo doors open shortly after boarding/deboarding starts and close a crew-realistic
///   delay after each GSX loader finishes (<c>BOARDING_CARGO_EXIT_n</c> dropping to 0); on
///   arrival, with <c>gsx.doorCargoPerHoldOnDeboarding</c>, the same per hold from GSX's
///   unloading flags (<c>DEBOARDING_CARGO_EXIT_n</c>) — else both close when deboarding completes;
/// - entry doors open when GSX stairs dock (L1 only at jetway-less stands — with a jetway,
///   ProSim's own autoDoor handles L1) and close when the stairs leave;
/// - <c>DISABLE_DOORS_MSG</c> suppresses GSX's "waiting for your action" prompts while we
///   drive the doors — re-asserted periodically because it resets on every Couatl restart.
///
/// Door writes go through the gateway (EFB domain); every action is decision-logged.
/// </summary>
public sealed class GsxDoorService : IDisposable
{
    private static readonly TimeSpan ReassertInterval = TimeSpan.FromSeconds(10);
    private const int StairsActiveState = 5;
    private const int JetwayLvarNotPresent = 2;

    private readonly GsxProsimWriter _writer;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly SettingsWriter _settings;
    private readonly ILogger<GsxDoorService> _logger;
    private readonly CancellationTokenSource _shutdown = new();

    private readonly IDataRefSubscription<bool> _door1L;
    private readonly IDataRefSubscription<bool> _door4L;
    private readonly IDataRefSubscription<bool> _door1R;
    private readonly IDataRefSubscription<bool> _door4R;
    private readonly IDataRefSubscription<bool> _cargoFwd;
    private readonly IDataRefSubscription<bool> _cargoAft;
    private readonly IDataRefSubscription<bool> _cargoBulk;

    private readonly ISimVars _simVars;
    private readonly IDataRefSubscription<double> _disableDoorsMsg;
    private readonly IDataRefSubscription<double> _toggleCargo1;
    private readonly IDataRefSubscription<double> _toggleCargo2;
    private readonly IDataRefSubscription<double> _toggleService1;
    private readonly IDataRefSubscription<double> _toggleService2;
    private readonly IDataRefSubscription<double> _cargoExit0;
    private readonly IDataRefSubscription<double> _cargoExit1;
    private readonly IDataRefSubscription<double> _unloadExit0;
    private readonly IDataRefSubscription<double> _unloadExit1;
    private readonly IDataRefSubscription<double> _stairsState;
    private readonly IDataRefSubscription<double> _jetwayLvar;

    // The stand's jetway answer, kept from before the app's own jetway/stairs calls
    // (2026-12-12). Optional: without it the LVAR at the docking moment decides, as before.
    private readonly GsxJetwayEvidence? _jetwayEvidence;

    // Telemetry (rc.19): both optional, a hand-built service (tests) records nothing.
    private readonly DoorWriteLedger? _doorWrites;
    private readonly Core.EventLog.JsonlEventLog? _eventLog;

    private readonly Timer _reassertTimer;
    private double _lastToggleCargo1;
    private double _lastToggleCargo2;
    private double _lastToggleService1;
    private double _lastToggleService2;
    private double _lastCargoExit0;
    private double _lastCargoExit1;
    private double _lastUnloadExit0;
    private double _lastUnloadExit1;

    // gsx.doorCargoPerHoldOnDeboarding: a hold is dealt with (closed, or kept open by the
    // setting) at most once per deboarding, whichever flag fell first. Cleared when a
    // deboarding starts.
    private bool _fwdHandledThisDeboarding;
    private bool _aftHandledThisDeboarding;
    private bool _stairsWereActive;
    private bool _stairsOpenedL1;

    private enum Loading { None, Boarding, Deboarding }

    private volatile Loading _loading = Loading.None;

    public GsxDoorService(
        IProsimDataRefs prosim,
        ISimVars simVars,
        GsxProsimWriter writer,
        GsxServiceLifecycleTracker lifecycle,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        SettingsWriter settings,
        ILogger<GsxDoorService> logger,
        GsxJetwayEvidence? jetwayEvidence = null,
        DoorWriteLedger? doorWrites = null,
        Core.EventLog.JsonlEventLog? eventLog = null)
    {
        _jetwayEvidence = jetwayEvidence;
        _doorWrites = doorWrites;
        _eventLog = eventLog;
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);

        _simVars = simVars;
        _writer = writer;
        _options = options;
        _settings = settings;
        _diagnostics = diagnostics;
        _logger = logger;

        _door1L = prosim.Subscribe(ProsimDataRefNames.Door1L);
        _door4L = prosim.Subscribe(ProsimDataRefNames.Door4L);
        _door1R = prosim.Subscribe(ProsimDataRefNames.Door1R);
        _door4R = prosim.Subscribe(ProsimDataRefNames.Door4R);
        _cargoFwd = prosim.Subscribe(ProsimDataRefNames.DoorCargoForward);
        _cargoAft = prosim.Subscribe(ProsimDataRefNames.DoorCargoAft);
        _cargoBulk = prosim.Subscribe(ProsimDataRefNames.DoorCargoBulk);

        _disableDoorsMsg = simVars.Subscribe(GsxLvarNames.DisableDoorsMsg);
        _toggleCargo1 = simVars.Subscribe(GsxLvarNames.DoorToggleCargo1);
        _toggleCargo2 = simVars.Subscribe(GsxLvarNames.DoorToggleCargo2);
        _toggleService1 = simVars.Subscribe(GsxLvarNames.DoorToggleService1);
        _toggleService2 = simVars.Subscribe(GsxLvarNames.DoorToggleService2);
        _cargoExit0 = simVars.Subscribe(GsxLvarNames.BoardingCargoExit0);
        _cargoExit1 = simVars.Subscribe(GsxLvarNames.BoardingCargoExit1);
        _unloadExit0 = simVars.Subscribe(GsxLvarNames.DeboardingCargoExit0);
        _unloadExit1 = simVars.Subscribe(GsxLvarNames.DeboardingCargoExit1);
        _stairsState = simVars.Subscribe(GsxLvarNames.Stairs);
        _jetwayLvar = simVars.Subscribe(GsxLvarNames.Jetway);

        _toggleCargo1.ValueChanged += OnLvarChanged;
        _toggleCargo2.ValueChanged += OnLvarChanged;
        _toggleService1.ValueChanged += OnLvarChanged;
        _toggleService2.ValueChanged += OnLvarChanged;
        _cargoExit0.ValueChanged += OnLvarChanged;
        _cargoExit1.ValueChanged += OnLvarChanged;
        _unloadExit0.ValueChanged += OnLvarChanged;
        _unloadExit1.ValueChanged += OnLvarChanged;
        _stairsState.ValueChanged += OnLvarChanged;
        lifecycle.ServiceEvent += OnServiceEvent;

        _reassertTimer = new Timer(_ => ReassertDoorsMsgSuppression(), null, ReassertInterval, ReassertInterval);
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        _reassertTimer.Dispose();
        _door1L.Dispose();
        _door4L.Dispose();
        _door1R.Dispose();
        _door4R.Dispose();
        _cargoFwd.Dispose();
        _cargoAft.Dispose();
        _cargoBulk.Dispose();
        _disableDoorsMsg.Dispose();
        _toggleCargo1.Dispose();
        _toggleCargo2.Dispose();
        _toggleService1.Dispose();
        _toggleService2.Dispose();
        _cargoExit0.Dispose();
        _cargoExit1.Dispose();
        _unloadExit0.Dispose();
        _unloadExit1.Dispose();
        _stairsState.Dispose();
        _jetwayLvar.Dispose();
    }

    private bool Enabled => _options.CurrentValue.AutomationEnabled && _options.CurrentValue.DoorAutomationEnabled;

    /// <summary>True while any tracked entry or cargo door reads open in ProSim — the
    /// pushback sequence's doors-closed gate.</summary>
    public bool AnyDoorOpen =>
        _door1L.Value || _door4L.Value
        || _door1R.Value || _door4R.Value
        || _cargoFwd.Value || _cargoAft.Value || _cargoBulk.Value;

    /// <summary>Closes every tracked door that reads open (the departure-sequence doors step).</summary>
    public async Task CloseAllDoorsAsync()
    {
        RecordDecision("doors", "closing all doors");
        await SetDoorAsync(_door1L, ProsimDataRefNames.Door1L, false, "1L", "closing all doors").ConfigureAwait(false);
        await SetDoorAsync(_door4L, ProsimDataRefNames.Door4L, false, "4L", "closing all doors").ConfigureAwait(false);
        await SetDoorAsync(_door1R, ProsimDataRefNames.Door1R, false, "1R", "closing all doors").ConfigureAwait(false);
        await SetDoorAsync(_door4R, ProsimDataRefNames.Door4R, false, "4R", "closing all doors").ConfigureAwait(false);
        await SetDoorAsync(_cargoFwd, ProsimDataRefNames.DoorCargoForward, false, "cargo fwd", "closing all doors").ConfigureAwait(false);
        await SetDoorAsync(_cargoAft, ProsimDataRefNames.DoorCargoAft, false, "cargo aft", "closing all doors").ConfigureAwait(false);
        await SetDoorAsync(_cargoBulk, ProsimDataRefNames.DoorCargoBulk, false, "cargo bulk", "closing all doors").ConfigureAwait(false);
    }

    /// <summary>DISABLE_DOORS_MSG resets to 0 whenever Couatl restarts — this periodic
    /// compare-and-write keeps it asserted (or clears it when the option is turned off).</summary>
    private void ReassertDoorsMsgSuppression()
    {
        try
        {
            var desired = Enabled && _options.CurrentValue.SuppressGsxDoorMessages ? 1.0 : 0.0;
            // GetValueOr(desired): compare against the intended value, so "no data yet" never
            // triggers a write — the catalog's static 0 fallback is meaningless here (#83).
            if (Math.Abs(_disableDoorsMsg.GetValueOr(desired) - desired) > 0.5)
            {
                _ = _simVars.WriteAsync(GsxLvarNames.DisableDoorsMsg.Name, desired);
                _logger.LogInformation("GSX door-message suppression LVAR set to {Value}", desired);
            }
        }
        catch (InvalidOperationException)
        {
            // MSFS not connected — nothing to suppress.
        }
    }

    private void OnServiceEvent(string serviceId, GsxServiceLifecycleEvent lifecycleEvent)
    {
        if (!Enabled)
        {
            return;
        }

        var isBoarding = serviceId.Equals("Boarding", StringComparison.OrdinalIgnoreCase);
        var isDeboarding = serviceId.Equals("Deboarding", StringComparison.OrdinalIgnoreCase);
        if (!isBoarding && !isDeboarding)
        {
            return;
        }

        var options = _options.CurrentValue;
        switch (lifecycleEvent)
        {
            case GsxServiceLifecycleEvent.Active:
                _loading = isBoarding ? Loading.Boarding : Loading.Deboarding;
                _fwdHandledThisDeboarding = false;
                _aftHandledThisDeboarding = false;
                if (options.DoorCargoHandling && options.DoorOpenOnBoardingActive)
                {
                    _ = OpenCargoDoorsDelayedAsync(isBoarding ? "boarding" : "deboarding");
                }
                break;

            case GsxServiceLifecycleEvent.Completed:
                _loading = Loading.None;
                if (!options.DoorCargoHandling)
                {
                    break;
                }
                if (isDeboarding && options.KeepCargoDoorsOpenAfterUnload)
                {
                    RecordDecision("doors", "deboarding complete — cargo doors kept open (configured)");
                    break;
                }
                _ = CloseCargoDoorsAsync(isBoarding ? "boarding complete" : "deboarding complete");
                break;
        }
    }

    private async Task OpenCargoDoorsDelayedAsync(string reason)
    {
        try
        {
            await Task.Delay(
                TimeSpan.FromSeconds(Math.Max(0, _options.CurrentValue.CargoDoorOpenDelaySec)),
                _shutdown.Token).ConfigureAwait(false);
            RecordDecision("doors", $"{reason} started — opening cargo doors");
            await SetDoorAsync(_cargoFwd, ProsimDataRefNames.DoorCargoForward, true, "cargo fwd", $"{reason} started").ConfigureAwait(false);
            await SetDoorAsync(_cargoAft, ProsimDataRefNames.DoorCargoAft, true, "cargo aft", $"{reason} started").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cargo door open failed");
        }
    }

    private async Task CloseCargoDoorsAsync(string reason)
    {
        try
        {
            RecordDecision("doors", $"{reason} — closing cargo doors");
            await SetDoorAsync(_cargoFwd, ProsimDataRefNames.DoorCargoForward, false, "cargo fwd", reason).ConfigureAwait(false);
            await SetDoorAsync(_cargoAft, ProsimDataRefNames.DoorCargoAft, false, "cargo aft", reason).ConfigureAwait(false);
            await SetDoorAsync(_cargoBulk, ProsimDataRefNames.DoorCargoBulk, false, "cargo bulk", reason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cargo door close failed");
        }
    }

    private void OnLvarChanged(object? sender, EventArgs e)
    {
        try
        {
            // The service-door toggles are read before any gate: GSX pulses SERVICE_1 (1R) or
            // SERVICE_2 (4R) for the door its aircraft profile caters through, and that is the
            // only way the app learns which door that is (gsx.cateringDoor = auto). Learning
            // must work with door automation off too, so the edge is taken here, once, and the
            // door write below reuses it.
            var service1Rose = Rose(_toggleService1, ref _lastToggleService1);
            var service2Rose = Rose(_toggleService2, ref _lastToggleService2);
            if (service2Rose)
            {
                LearnCateringDoor(GsxOptions.CateringDoorAft, "4R", "service-2");
            }
            else if (service1Rose)
            {
                LearnCateringDoor(GsxOptions.CateringDoorForward, "1R", "service-1");
            }

            if (!Enabled)
            {
                return;
            }

            // Per-door-class gates (predecessor Gate & Doors sub-tab): each class of rule can
            // be turned off independently under the master door-automation switch.
            var options = _options.CurrentValue;
            if (options.DoorCargoHandling)
            {
                HandleToggle(_toggleCargo1, ref _lastToggleCargo1, () =>
                    OpenIfClosedAsync(_cargoFwd, ProsimDataRefNames.DoorCargoForward, "cargo fwd", "GSX cargo-1 toggle"));
                HandleToggle(_toggleCargo2, ref _lastToggleCargo2, () =>
                    OpenIfClosedAsync(_cargoAft, ProsimDataRefNames.DoorCargoAft, "cargo aft", "GSX cargo-2 toggle"));
                HandleCargoExit(_cargoExit0, ref _lastCargoExit0, _cargoFwd, ProsimDataRefNames.DoorCargoForward, "cargo fwd", "BOARDING_CARGO_EXIT_0", ref _fwdHandledThisDeboarding);
                HandleCargoExit(_cargoExit1, ref _lastCargoExit1, _cargoAft, ProsimDataRefNames.DoorCargoAft, "cargo aft", "BOARDING_CARGO_EXIT_1", ref _aftHandledThisDeboarding);
                HandleUnloadExit(_unloadExit0, ref _lastUnloadExit0, _cargoFwd, ProsimDataRefNames.DoorCargoForward, "cargo fwd", "DEBOARDING_CARGO_EXIT_0", ref _fwdHandledThisDeboarding);
                HandleUnloadExit(_unloadExit1, ref _lastUnloadExit1, _cargoAft, ProsimDataRefNames.DoorCargoAft, "cargo aft", "DEBOARDING_CARGO_EXIT_1", ref _aftHandledThisDeboarding);
            }

            if (options.DoorCateringHandling)
            {
                if (service1Rose)
                {
                    _ = ToggleDoorAsync(_door1R, ProsimDataRefNames.Door1R, "1R", "GSX service-1 toggle");
                }

                if (service2Rose)
                {
                    _ = ToggleDoorAsync(_door4R, ProsimDataRefNames.Door4R, "4R", "GSX service-2 toggle");
                }
            }

            if (options.DoorStairHandling)
            {
                HandleStairs();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Door LVAR handling failed");
        }
    }

    private static void HandleToggle(IDataRefSubscription<double> toggle, ref double last, Func<Task> action)
    {
        if (Rose(toggle, ref last))
        {
            _ = action();
        }
    }

    /// <summary>True on the 0 → non-zero edge of a GSX toggle LVAR; <paramref name="last"/>
    /// keeps the previous reading so a value that stays high is one edge, not many.</summary>
    private static bool Rose(IDataRefSubscription<double> toggle, ref double last)
    {
        var value = toggle.Value;
        var rising = value != 0 && last == 0;
        last = value;
        return rising;
    }

    /// <summary>Remember which service door GSX caters through (gsx.cateringDoorLearned) so
    /// the diagnostics GSX page draws CATERING beside the right door next time too. Written
    /// only when it changes — one line in the file per real change, none per pulse.</summary>
    private void LearnCateringDoor(string door, string label, string toggle)
    {
        var options = _options.CurrentValue;
        if (string.Equals(options.CateringDoorLearned, door, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RecordDecision("doors", $"catering door learned: {label} (GSX {toggle} toggle)");
        if (!string.Equals(options.CateringDoor, GsxOptions.CateringDoorAuto, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("GSX caters through {Door} but gsx.cateringDoor is {Pick}; the learned door is recorded, the pick stays", label, options.CateringDoor);
        }

        try
        {
            _settings.Set<GsxOptions, string?>(o => o.CateringDoorLearned, door);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save the learned catering door {Door} to settings.json", label);
        }
    }

    /// <summary>A loader LVAR dropping back to 0 after working means that hold is done — close
    /// its door after the crew-realism delay (predecessor: 16 s). The keep-open options skip
    /// this per direction (boarding = KeepCargoDoorsOpenAfterLoad, deboarding =
    /// KeepCargoDoorsOpenAfterUnload); the service-completed close still applies.</summary>
    private void HandleCargoExit(
        IDataRefSubscription<double> exit,
        ref double last,
        IDataRefSubscription<bool> door,
        DataRef<bool> doorRef,
        string label,
        string flag,
        ref bool handledThisDeboarding)
    {
        var value = exit.Value;
        var finished = value == 0 && last != 0;
        last = value;

        // Per-hold closing on arrival (option): the boarding flag falling during a deboarding
        // counts as that hold's edge too, once — see HandleUnloadExit.
        if (finished && _loading == Loading.Deboarding && _options.CurrentValue.DoorCargoPerHoldOnDeboarding)
        {
            CloseHoldOnceThisDeboarding(door, doorRef, label, "loader", flag, ref handledThisDeboarding);
            return;
        }

        var keepOpen = _loading switch
        {
            Loading.Boarding => _options.CurrentValue.KeepCargoDoorsOpenAfterLoad,
            Loading.Deboarding => _options.CurrentValue.KeepCargoDoorsOpenAfterUnload,
            _ => false,
        };
        if (finished && keepOpen)
        {
            RecordDecision("doors", $"{label} loader finished — door kept open (configured)");
            return;
        }
        if (finished && _loading != Loading.None && door.Value)
        {
            var delay = Math.Max(0, _options.CurrentValue.CargoDoorCloseDelaySec);
            RecordDecision("doors", $"{label} loader finished — closing in {delay}s");
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delay), _shutdown.Token).ConfigureAwait(false);
                    await SetDoorAsync(door, doorRef, false, label, $"{label} loader finished").ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            });
        }
    }

    /// <summary><c>gsx.doorCargoPerHoldOnDeboarding</c>: GSX's unloading flag for one exit
    /// dropping back to 0 during a deboarding means that hold is empty — close its door after
    /// the same delay as after boarding. The reading is always taken (so switching the option
    /// on mid-turnaround starts from the real value); it acts only with the option on and only
    /// while Deboarding is the active service.</summary>
    private void HandleUnloadExit(
        IDataRefSubscription<double> exit,
        ref double last,
        IDataRefSubscription<bool> door,
        DataRef<bool> doorRef,
        string label,
        string flag,
        ref bool handledThisDeboarding)
    {
        var value = exit.Value;
        var finished = value == 0 && last != 0;
        last = value;
        if (finished && _loading == Loading.Deboarding && _options.CurrentValue.DoorCargoPerHoldOnDeboarding)
        {
            CloseHoldOnceThisDeboarding(door, doorRef, label, "unloading", flag, ref handledThisDeboarding);
        }
    }

    /// <summary>One hold, at most once per deboarding, by whichever flag fell first (the
    /// decision names it). <c>KeepCargoDoorsOpenAfterUnload</c> wins: nothing closes.</summary>
    private void CloseHoldOnceThisDeboarding(
        IDataRefSubscription<bool> door,
        DataRef<bool> doorRef,
        string label,
        string what,
        string flag,
        ref bool handledThisDeboarding)
    {
        if (handledThisDeboarding)
        {
            return;
        }

        if (_options.CurrentValue.KeepCargoDoorsOpenAfterUnload)
        {
            handledThisDeboarding = true;
            RecordDecision("doors", $"{label} {what} finished ({flag}) — door kept open (configured)");
            return;
        }

        if (!door.Value)
        {
            return; // nothing to close; a later edge may still find it open
        }

        handledThisDeboarding = true;
        var delay = Math.Max(0, _options.CurrentValue.CargoDoorCloseDelaySec);
        RecordDecision("doors", $"{label} {what} finished ({flag}) — closing in {delay}s");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), _shutdown.Token).ConfigureAwait(false);
                await SetDoorAsync(door, doorRef, false, label, $"{label} {what} finished").ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    /// <summary>Stairs docked (state 5) open L4 — and L1 too at jetway-less stands (with a
    /// jetway, ProSim's autoDoor owns L1). Stairs leaving close what we opened.
    /// <para>"Jetway-less" is the stand's answer from <see cref="GsxJetwayEvidence"/>, not the
    /// LVAR of the docking moment (LGTS Gate 10B, 2026-12-11: the LVAR read 2 at 06:15:35Z,
    /// the app triggered OperateJetways, and when the stairs docked at 06:17:51Z the LVAR
    /// no longer read 2 - "stairs docked — opening L4", the front door stayed closed and 112
    /// passengers left through 4L). A connected jetway is always "a jetway". The same rule
    /// serves a departure stand: this handler does not know the flight phase.</para></summary>
    private void HandleStairs()
    {
        var active = (int)_stairsState.Value == StairsActiveState;
        if (active == _stairsWereActive)
        {
            return;
        }
        _stairsWereActive = active;

        var jetwayLvar = (int)_jetwayLvar.Value;
        var presence = _jetwayEvidence?.Read(jetwayLvar);
        var noJetway = presence is { } answer ? !answer.Exists : jetwayLvar == JetwayLvarNotPresent;
        if (active)
        {
            _stairsOpenedL1 = noJetway;
            var why = presence is { } known ? $"{known.Source}; rule: {known.Rule}" : $"jetway LVAR={jetwayLvar}";
            RecordDecision("doors", $"stairs docked — opening L4{(noJetway ? $" + L1 (no jetway at stand: {why})" : $" (L1 is left to ProSim: {why})")}");
            _ = OpenIfClosedAsync(_door4L, ProsimDataRefNames.Door4L, "4L", "stairs docked");
            if (noJetway)
            {
                _ = OpenIfClosedAsync(_door1L, ProsimDataRefNames.Door1L, "1L", "stairs docked");
            }
        }
        else
        {
            RecordDecision("doors", "stairs leaving — closing entry doors they served");
            _ = SetDoorAsync(_door4L, ProsimDataRefNames.Door4L, false, "4L", "stairs leaving");
            if (_stairsOpenedL1)
            {
                _stairsOpenedL1 = false;
                _ = SetDoorAsync(_door1L, ProsimDataRefNames.Door1L, false, "1L", "stairs leaving");
            }
        }
    }

    private Task OpenIfClosedAsync(IDataRefSubscription<bool> door, DataRef<bool> doorRef, string label, string reason)
    {
        if (door.Value)
        {
            return Task.CompletedTask;
        }
        RecordDecision("doors", $"{reason} — opening {label}");
        return SetDoorAsync(door, doorRef, true, label, reason);
    }

    private Task ToggleDoorAsync(IDataRefSubscription<bool> door, DataRef<bool> doorRef, string label, string reason)
    {
        var newState = !door.Value;
        RecordDecision("doors", $"{reason} — {(newState ? "opening" : "closing")} {label}");
        return SetDoorAsync(door, doorRef, newState, label, reason);
    }

    /// <summary>The single door write. Every write is one Information log line and one
    /// <c>door.write</c> session event with the door, the value and the reason (rc.19,
    /// 2026-12-15), and is noted on the ledger so the <c>door.changed</c> that follows is named
    /// the app's own.</summary>
    private async Task SetDoorAsync(IDataRefSubscription<bool> door, DataRef<bool> doorRef, bool open, string label, string reason)
    {
        if (door.Value == open)
        {
            return;
        }

        var name = DoorLabel(doorRef.Name) ?? label;
        _doorWrites?.Note(name, open, nameof(GsxDoorService), DateTimeOffset.UtcNow);
        var ok = await _writer.WriteAsync(doorRef.Name, open).ConfigureAwait(false);
        _logger.LogInformation(
            "Door write {Door} -> {DoorState} ({DoorWriteReason}; written {Ok})", name, open ? "open" : "closed", reason, ok);
        _eventLog?.Record("door.write", new { door = name, open, reason, ok, service = nameof(GsxDoorService) });
    }

    /// <summary>The door's name as <see cref="DoorStateReader"/> and the telemetry spell it.</summary>
    internal static string? DoorLabel(string dataRefName)
    {
        if (dataRefName == ProsimDataRefNames.Door1L.Name) { return "1L"; }
        if (dataRefName == ProsimDataRefNames.Door4L.Name) { return "4L"; }
        if (dataRefName == ProsimDataRefNames.Door1R.Name) { return "1R"; }
        if (dataRefName == ProsimDataRefNames.Door4R.Name) { return "4R"; }
        if (dataRefName == ProsimDataRefNames.DoorCargoForward.Name) { return "FWD CGO"; }
        if (dataRefName == ProsimDataRefNames.DoorCargoAft.Name) { return "AFT CGO"; }
        if (dataRefName == ProsimDataRefNames.DoorCargoBulk.Name) { return "BULK"; }
        return null;
    }

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX {Action}: {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
    }
}
