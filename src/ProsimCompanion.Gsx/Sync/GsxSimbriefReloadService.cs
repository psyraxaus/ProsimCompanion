using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Menu;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Asks GSX to re-read the SimBrief flight plan for its VDGS / marshaller boards (2026-10-09,
/// the Prosim2GSX <c>ReloadSimbrief</c> port): a keyword intent that walks the gate menu
/// ("Activate Services at …"), then "Additional Services ▶" and its "Next Page ▶" pages
/// (issue #174, 2026-10-11: the row was on neither the gate menu nor page 1 of Additional
/// Services on any recorded flight, and page 2 had never been opened; the GSX manual calls it
/// the "Reload Simbrief" button and shows the integration only with a SimBrief username set
/// in GSX's own settings — docs/integrations/gsx.md §4) and picks the row matching
/// <see cref="SimbriefLine"/> — never an ordinal (the predecessor's v1 was a fixed
/// <c>Select(15)</c>). Runs (a) once per new OFP behind <c>gsx.reloadSimbriefOnNewOfp</c>,
/// armed on the OFP change and fired as soon as GSX is Ready with the aircraft parked at the
/// gate — never in flight, never while taxiing; a plan that arrives airborne simply waits for
/// the next time the aircraft is at a gate with that OFP still current — and (b) on demand
/// from the Status section button, the FO and <c>gsx.reloadSimbrief</c>. Verification: GSX
/// patches <c>handlerData</c> on a SimBrief reload (integration guide §8.13), so that patch —
/// or the menu closing/moving — is the success signal; a pick GSX acknowledged without either
/// is reported "sent, unconfirmed", as the predecessor had no clean signal at all. A menu this
/// service opened is closed again afterwards, pages walked or not. When no page has the row
/// the Status card says so once per app session and the OFP is not retried. With
/// <c>gsx.simbriefReloadViaCommand</c> (2026-12-08, off by default) the menu walk is replaced by
/// GSX's own <c>command.run RELOAD_SIMBRIEF</c>, confirmed on the <c>simbrief.gen</c> counter
/// (GSX manual 4.1.2 p.280 §10, p.273 §8.4); a GSX that refuses the command gets the walk for
/// the rest of its session. Startup module:
/// construction wires the events; the host calls <see cref="Start"/>.
/// </summary>
public sealed class GsxSimbriefReloadService : Core.Hosting.IStartupModule, IGsxSimbriefReloadControl, IDisposable
{
    /// <summary>The gate-menu title anchor (docs/integrations/gsx.md §1).</summary>
    internal const string GateMenuTitle = "Activate Services at";

    /// <summary>GSX's second-level services page (docs/integrations/gsx.md §1).</summary>
    internal const string AdditionalServicesTitle = "Additional Services";

    /// <summary>The row to pick: "Reload Simbrief" (the manual's name), a hyphenated
    /// "Sim-Brief", "SimBrief reload", "Reload flight plan" … — case-insensitive. Status rows
    /// such as "Flight plan not loaded" match too; GSX greys a dead row and the executor
    /// refuses greyed rows.</summary>
    internal static readonly Regex SimbriefLine = new(@"sim-?brief|flight\s*plan|reload.*plan", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The "Additional Services ▶" row of the gate menu.</summary>
    internal static readonly Regex AdditionalServicesRow = new(@"^\s*additional\s+services\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly TimeSpan VerifyBudget = TimeSpan.FromSeconds(10);

    /// <summary>GSX's static command id for the SimBrief reload (manual 4.1.2 p.291 App. C).</summary>
    internal const string ReloadCommandId = "RELOAD_SIMBRIEF";

    /// <summary>The <c>method</c> values of the <c>gsx-simbrief-reload</c> event.</summary>
    internal const string MethodCommand = "command";
    internal const string MethodMenu = "menu";

    private static readonly TimeSpan CommandConfirmPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>How long the command path waits for <c>simbrief.gen</c> to go up — the same
    /// budget as the menu pick's verification. Settable for tests only.</summary>
    internal TimeSpan CommandConfirmWindow { get; set; } = VerifyBudget;

    /// <summary>How many times the menu walk is started when another GSX action moves the menu
    /// away from "Additional Services" during it (EFRO 2026-12-14 20:29:38Z).</summary>
    internal const int WalkAttempts = 3;

    /// <summary>The wait before the walk starts again after the menu was moved. The service
    /// sequencer sends about one <c>service.trigger</c> a second at the start of a turnaround.
    /// Settable for tests only.</summary>
    internal TimeSpan WalkRetryDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The trigger name of the one more try after a moved end (commit BI).</summary>
    internal const string IdleRetryTrigger = "new OFP (menu idle)";

    /// <summary>After a walk that ended "moved" on every try, the plan gets one more try when
    /// the GSX menu has been closed and unchanged for this long (rc.19, commit BI): before, a
    /// plan left pending was tried again only at the next readiness / phase / OFP edge, and
    /// when none came before pushback the reload did not run. The other GSX actions (the
    /// service sequencer, about one trigger a second at the start of a turnaround) are over
    /// by then. Settable for tests only.</summary>
    internal TimeSpan IdleRetryQuiet { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How many quiet periods the idle try waits through with a menu on screen or
    /// the aircraft not parked before it is dropped (10 minutes at the default).</summary>
    internal const int IdleRetryChecks = 30;

    private readonly IGsxRemoteApi _api;
    private readonly GsxMenuIntentExecutor _executor;
    private readonly OfpStore _ofpStore;
    private readonly IFlightPhaseSource _flightState;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GsxSimbriefReloadService> _logger;
    private readonly Automation.DepartureCycleLatches _latches;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly object _gate = new();
    private string? _pendingRequestId;
    private string? _doneRequestId;

    // The plan of the last reload that worked. It outlives a Couatl restart (which clears
    // _doneRequestId so a new GSX session at the departure stand reads the plan again): after
    // a flight the plan GSX already read is not a "new OFP" (2026-12-12).
    private string? _lastReloadedPlanId;
    private readonly Core.Day.AfterDutyQuiet? _afterDuty;
    private bool _rowMissingReported;

    // The one more try after a moved end: the plan it is armed for, the plan that had it, the
    // quiet timer (restarted by every menu change) and the checks left.
    private Timer? _idleRetryTimer;
    private string? _idleRetryFor;
    private string? _idleRetryUsedFor;
    private int _idleRetryChecksLeft;

    // GSX answered command.run RELOAD_SIMBRIEF with unknown_verb / bad_args: the menu walk is
    // used until the GSX session ends (a new connection or a Couatl restart may be a newer GSX).
    private bool _commandUnsupported;

    public GsxSimbriefReloadService(
        IGsxRemoteApi api,
        GsxMenuIntentExecutor executor,
        OfpStore ofpStore,
        IFlightPhaseSource flightState,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        JsonlEventLog eventLog,
        ILogger<GsxSimbriefReloadService> logger,
        Automation.DepartureCycleLatches latches,
        Core.Day.AfterDutyQuiet? afterDuty = null)
    {
        _afterDuty = afterDuty;
        ArgumentNullException.ThrowIfNull(latches);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(ofpStore);
        ArgumentNullException.ThrowIfNull(flightState);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _api = api;
        _executor = executor;
        _ofpStore = ofpStore;
        _flightState = flightState;
        _options = options;
        _diagnostics = diagnostics;
        _eventLog = eventLog;
        _logger = logger;
        _latches = latches;
    }

    public void Start()
    {
        _ofpStore.Changed += OnOfpChanged;
        _api.ReadinessChanged += OnReadinessChanged;
        _flightState.PhaseChanged += OnPhaseChanged;
        _api.Mirror.SidChanged += OnSidChanged;
        _api.Mirror.Updated += OnMirrorUpdated;
        // An OFP already in the store at startup (restored from disk) counts as new for a
        // fresh GSX session: GSX has not seen it either.
        OnOfpChanged(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _ofpStore.Changed -= OnOfpChanged;
        _api.ReadinessChanged -= OnReadinessChanged;
        _flightState.PhaseChanged -= OnPhaseChanged;
        _api.Mirror.SidChanged -= OnSidChanged;
        _api.Mirror.Updated -= OnMirrorUpdated;
        lock (_gate)
        {
            _idleRetryFor = null;
            _idleRetryTimer?.Dispose();
            _idleRetryTimer = null;
        }

        _runLock.Dispose();
    }

    private void OnOfpChanged(object? sender, EventArgs e)
    {
        var ofp = _ofpStore.Current;
        if (ofp is null || string.IsNullOrWhiteSpace(ofp.RequestId))
        {
            return;
        }

        // The plan the aircraft arrived with is not a new OFP for GSX (issue #223, ADR-0019
        // §2; EGLL 2026-11-01 05:24Z: the reload re-ran at the destination for the plan just
        // flown). Before any arrival this session every plan counts; after one, only a plan
        // other than the arrival's (the turnaround auto-start's own test).
        if (!IsNextLegPlan(ofp))
        {
            return;
        }

        lock (_gate)
        {
            if (string.Equals(ofp.RequestId, _doneRequestId, StringComparison.Ordinal)
                || string.Equals(ofp.RequestId, _pendingRequestId, StringComparison.Ordinal))
            {
                return;
            }

            _pendingRequestId = ofp.RequestId;
        }

        TryAutoReload();
    }

    /// <summary>Whether <paramref name="ofp"/> is a plan GSX should read for the NEXT leg: any
    /// plan before an arrival this session, else one other than the arrival's baseline.</summary>
    private bool IsNextLegPlan(OfpData ofp)
    {
        var latches = _latches.Snapshot();
        return !latches.ArrivalOfpKnown
            || Automation.DeparturePumpGatherer.NextLegOfpLoaded(latches.ArrivalOfpKnown, latches.ArrivalOfp, ofp);
    }

    private void OnReadinessChanged(GsxReadiness readiness)
    {
        // Disconnected = the GSX session is over; the next connection starts with a new hello.
        if (readiness == GsxReadiness.Disconnected)
        {
            Volatile.Write(ref _commandUnsupported, false);
        }

        TryAutoReload();
    }

    private void OnPhaseChanged(object? sender, FlightPhaseChangedEventArgs e) => TryAutoReload();

    /// <summary>A Couatl restart is a new GSX session that has not read the plan: the
    /// current OFP becomes pending again.</summary>
    private void OnSidChanged(string? oldSid, string? newSid)
    {
        var current = _ofpStore.Current;
        lock (_gate)
        {
            _doneRequestId = null;
            _pendingRequestId = current is not null && IsNextLegPlan(current) ? current.RequestId : null;
        }

        Volatile.Write(ref _commandUnsupported, false);
        TryAutoReload();
    }

    private void TryAutoReload()
    {
        string? requestId;
        lock (_gate)
        {
            requestId = _pendingRequestId;
        }

        if (requestId is null || !_options.CurrentValue.ReloadSimbriefOnNewOfp)
        {
            return;
        }

        // LGTS 2026-12-11 06:25:40Z: gsx-simbrief-reload trigger "new OFP" for request
        // 196419102 - the plan of the flight just flown (the Couatl restart of 05:40Z, in
        // flight, had made it pending again), after the end of the duty day. A "new OFP" is a
        // plan with another id than the last reload once the aircraft has flown, and nothing
        // is reloaded between the end of the duty day and the next plan or day.
        if (_afterDuty?.IsQuiet == true)
        {
            return;
        }

        if (IsThePlanFlown(requestId))
        {
            lock (_gate)
            {
                if (string.Equals(_pendingRequestId, requestId, StringComparison.Ordinal))
                {
                    _pendingRequestId = null;
                }
            }

            _logger.LogInformation(
                "SimBrief reload for plan {RequestId} not run — GSX read this plan before the flight; a new OFP has another plan id",
                requestId);
            return;
        }

        if (!AtGateAndReady(out _))
        {
            return; // re-tried on the next readiness / phase / OFP edge
        }

        _ = RunAsync("new OFP", requestId);
    }

    /// <summary>Arms the one more try for <paramref name="requestId"/> after a moved end; false
    /// when the plan is not pending or already had its try. Never a loop: one try per plan.</summary>
    private bool ArmIdleRetry(string? requestId)
    {
        if (requestId is null || !_options.CurrentValue.ReloadSimbriefOnNewOfp)
        {
            return false;
        }

        lock (_gate)
        {
            if (!string.Equals(_pendingRequestId, requestId, StringComparison.Ordinal)
                || string.Equals(_idleRetryUsedFor, requestId, StringComparison.Ordinal))
            {
                return false;
            }

            _idleRetryFor = requestId;
            _idleRetryChecksLeft = IdleRetryChecks;
            _idleRetryTimer ??= new Timer(_ => OnIdleRetryTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _idleRetryTimer.Change(IdleRetryQuiet, Timeout.InfiniteTimeSpan);
        }

        _logger.LogInformation(
            "SimBrief reload: one more try for plan {RequestId} when the GSX menu has been idle for {Quiet} s",
            requestId, IdleRetryQuiet.TotalSeconds);
        return true;
    }

    /// <summary>A menu change while the idle try is armed starts the quiet time again.</summary>
    private void OnMirrorUpdated(string stateEntry)
    {
        if (!stateEntry.Equals("menu", StringComparison.OrdinalIgnoreCase)
            && !stateEntry.Equals("menuShown", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_gate)
        {
            if (_idleRetryFor is not null)
            {
                _idleRetryTimer?.Change(IdleRetryQuiet, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnIdleRetryTimer()
    {
        try
        {
            string? requestId;
            lock (_gate)
            {
                requestId = _idleRetryFor;
                if (requestId is null)
                {
                    return;
                }

                // Another edge did the reload, or a new plan came: nothing left to try.
                if (!string.Equals(_pendingRequestId, requestId, StringComparison.Ordinal))
                {
                    _idleRetryFor = null;
                    return;
                }
            }

            if (_api.Mirror.MenuShown || !AtGateAndReady(out _))
            {
                lock (_gate)
                {
                    if (--_idleRetryChecksLeft <= 0)
                    {
                        _idleRetryFor = null;
                    }
                    else
                    {
                        _idleRetryTimer?.Change(IdleRetryQuiet, Timeout.InfiniteTimeSpan);
                    }
                }

                return;
            }

            lock (_gate)
            {
                _idleRetryFor = null;
                _idleRetryUsedFor = requestId;
            }

            if (!_options.CurrentValue.ReloadSimbriefOnNewOfp || _afterDuty?.IsQuiet == true)
            {
                return;
            }

            _ = RunIdleRetryAsync(requestId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SimBrief reload: the try after an idle menu could not start");
        }
    }

    private async Task RunIdleRetryAsync(string requestId)
    {
        try
        {
            await RunAsync(IdleRetryTrigger, requestId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SimBrief reload ({Source}) failed", IdleRetryTrigger);
        }
    }

    /// <summary>True when <paramref name="requestId"/> is the plan of the last reload and the
    /// aircraft has been airborne since: the plan just flown.</summary>
    private bool IsThePlanFlown(string requestId)
    {
        string? last;
        lock (_gate)
        {
            last = _lastReloadedPlanId;
        }

        return last is not null
            && string.Equals(last, OfpPlanIdentity.Normalize(requestId), StringComparison.Ordinal)
            && _flightState.Snapshot().HasBeenAirborneThisSession;
    }

    public async Task<GsxSimbriefReloadOutcome> ReloadAsync(string source, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        try
        {
            return await RunAsync(source, _ofpStore.Current?.RequestId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SimBrief reload ({Source}) failed", source);
            return new(GsxSimbriefReloadStatus.NotPerformed, $"The reload failed unexpectedly: {ex.Message}");
        }
    }

    private async Task<GsxSimbriefReloadOutcome> RunAsync(string source, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return Report(source, requestId, new(GsxSimbriefReloadStatus.NotPerformed, "a SimBrief reload is already running"), rowMissing: false, pagesSeen: [], method: UseCommand() ? MethodCommand : MethodMenu);
        }

        try
        {
            if (!AtGateAndReady(out var why))
            {
                return Report(source, requestId, new(GsxSimbriefReloadStatus.NotPerformed, why), rowMissing: false, pagesSeen: [], method: UseCommand() ? MethodCommand : MethodMenu);
            }

            // gsx.simbriefReloadViaCommand: GSX's own reload command instead of the menu walk.
            // Only the mechanism differs — the triggers, the once-per-OFP latch and the #223
            // rule above are the same. Null = GSX does not know the command: walk the menus.
            if (UseCommand()
                && await ReloadByCommandAsync(source, requestId, cancellationToken).ConfigureAwait(false) is { } byCommand)
            {
                return byCommand;
            }

            var mirror = _api.Mirror;
            var openedByUs = !mirror.MenuShown;
            var walk = await WalkToSimbriefRowAsync(cancellationToken).ConfigureAwait(false);

            GsxSimbriefReloadOutcome outcome;
            var lineMissing = false;
            var idleRetryArmed = false;
            if (walk.Result.Succeeded)
            {
                outcome = new(GsxSimbriefReloadStatus.Reloaded,
                    walk.HandlerDataPatched
                        ? $"GSX re-read the SimBrief plan ({walk.Result.Detail} on {walk.PageName}; handler data patched)"
                        : $"picked the SimBrief line ({walk.Result.Detail} on {walk.PageName}; menu reacted)");
            }
            else if (walk.PickSent)
            {
                outcome = new(GsxSimbriefReloadStatus.SentUnconfirmed,
                    $"the SimBrief line was picked on {walk.PageName} and acknowledged but GSX gave no signal within 10 s — check the VDGS");
            }
            else if (walk.Displaced)
            {
                // Not "no SimBrief row": the pages were not all read. The OFP stays pending.
                outcome = new(GsxSimbriefReloadStatus.NotPerformed,
                    $"another GSX action moved the menu away from '{AdditionalServicesTitle}' during the search ({walk.Attempts} of {WalkAttempts} tries; last menu: {walk.PageName}) — the pages were not all read; the reload is tried again at the next phase change, or use the SimBrief reload button");
                idleRetryArmed = ArmIdleRetry(requestId);
            }
            else if (walk.RowMissing)
            {
                // The row is on no page this GSX shows: retrying on the next phase edge would
                // only re-raise the menu at the pilot every few seconds.
                lineMissing = true;
                outcome = new(GsxSimbriefReloadStatus.NotPerformed,
                    $"no SimBrief row on any page — this GSX version shows no SimBrief row (pages seen: {string.Join("; ", walk.PagesSeen)})");
            }
            else
            {
                outcome = new(GsxSimbriefReloadStatus.NotPerformed, $"{walk.Result.Outcome}: {walk.Result.Detail} — menu left for the user");
            }

            if (outcome.Status != GsxSimbriefReloadStatus.NotPerformed || lineMissing)
            {
                lock (_gate)
                {
                    _doneRequestId = requestId;
                    if (outcome.Status != GsxSimbriefReloadStatus.NotPerformed)
                    {
                        _lastReloadedPlanId = OfpPlanIdentity.Normalize(requestId) ?? _lastReloadedPlanId;
                    }

                    if (string.Equals(_pendingRequestId, requestId, StringComparison.Ordinal))
                    {
                        _pendingRequestId = null;
                    }
                }
            }

            // The menu we raised has done its job — or we walked it to a page the pilot
            // never asked for. Either way a menu WE opened goes away again; one the pilot
            // had open stays exactly where the walk left it.
            if ((outcome.Status != GsxSimbriefReloadStatus.NotPerformed || lineMissing || walk.Displaced) && openedByUs && mirror.MenuShown)
            {
                var close = await _api.SendCommandAsync("menu.close", null, cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("SimBrief reload: closed the menu we opened ({Code})", close.Code);
            }

            return Report(source, requestId, outcome, lineMissing, walk.PagesSeen, attempts: walk.Attempts, displaced: walk.Displaced, displacedPages: walk.DisplacedPages, idleRetryArmed: idleRetryArmed);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private bool UseCommand()
        => _options.CurrentValue.SimbriefReloadViaCommand && !Volatile.Read(ref _commandUnsupported);

    /// <summary>
    /// The reload through GSX's own command (GSX manual 4.1.2 p.280 §10, p.291 App. C):
    /// <c>command.run {"command":"RELOAD_SIMBRIEF"}</c>, confirmed by the <c>simbrief.gen</c>
    /// counter going up (p.273 §8.4: it increments each time a reload completes). Returns null
    /// when GSX answers <c>unknown_verb</c> or <c>bad_args</c> — this GSX does not have the
    /// command, and the menu walk takes over for the rest of the GSX session.
    /// </summary>
    private async Task<GsxSimbriefReloadOutcome?> ReloadByCommandAsync(string source, string? requestId, CancellationToken cancellationToken)
    {
        var mirror = _api.Mirror;
        var genBefore = mirror.SimbriefGen;
        var result = await _api.SendCommandAsync(
            "command.run",
            new JsonObject { ["command"] = ReloadCommandId },
            cancellationToken).ConfigureAwait(false);

        if (!result.Ok)
        {
            if (GsxProtocolRefusalLatch.IsProtocolRefusal(result.Code))
            {
                if (!Interlocked.Exchange(ref _commandUnsupported, true))
                {
                    _logger.LogWarning(
                        "GSX refused command.run {Command} ({Code}) — this GSX does not offer the SimBrief reload command; using the menu search until GSX restarts",
                        ReloadCommandId,
                        result.Code);
                }

                return null;
            }

            // Not ready, not connected, timed out, refused in this context: nothing was done
            // and the OFP stays pending for the next readiness / phase / OFP edge.
            return Report(
                source,
                requestId,
                new(GsxSimbriefReloadStatus.NotPerformed, $"GSX did not take the reload command (command.run {ReloadCommandId}: {result.Code})"),
                rowMissing: false,
                pagesSeen: [],
                method: MethodCommand,
                genBefore: genBefore);
        }

        var deadline = DateTimeOffset.UtcNow + CommandConfirmWindow;
        while (!GenIncreased(genBefore, mirror.SimbriefGen) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(CommandConfirmPoll, cancellationToken).ConfigureAwait(false);
        }

        var genAfter = mirror.SimbriefGen;
        GsxSimbriefReloadOutcome outcome;
        if (!GenIncreased(genBefore, genAfter))
        {
            outcome = new(GsxSimbriefReloadStatus.SentUnconfirmed,
                $"GSX took the reload command but did not report a finished reload within {CommandConfirmWindow.TotalSeconds:0} s (simbrief.gen {Describe(genBefore)} → {Describe(genAfter)}) — check the VDGS");
        }
        else if (string.Equals(mirror.SimbriefStatus, "error", StringComparison.OrdinalIgnoreCase))
        {
            // The reload ran and GSX could not load the plan. Not a success, and worth the
            // pilot's eye: the OFP stays pending, so the next edge tries again.
            outcome = new(GsxSimbriefReloadStatus.NotPerformed,
                $"GSX ran the reload and reports a SimBrief error: {(string.IsNullOrWhiteSpace(mirror.SimbriefError) ? "no detail" : mirror.SimbriefError)} (simbrief.gen {Describe(genBefore)} → {Describe(genAfter)})");
        }
        else
        {
            outcome = new(GsxSimbriefReloadStatus.Reloaded,
                $"GSX re-read the SimBrief plan (command.run {ReloadCommandId}; simbrief.gen {Describe(genBefore)} → {Describe(genAfter)})");
        }

        if (outcome.Status != GsxSimbriefReloadStatus.NotPerformed)
        {
            lock (_gate)
            {
                _doneRequestId = requestId;
                _lastReloadedPlanId = OfpPlanIdentity.Normalize(requestId) ?? _lastReloadedPlanId;
                if (string.Equals(_pendingRequestId, requestId, StringComparison.Ordinal))
                {
                    _pendingRequestId = null;
                }
            }
        }

        return Report(source, requestId, outcome, rowMissing: false, pagesSeen: [], method: MethodCommand, genBefore: genBefore, genAfter: genAfter);
    }

    /// <summary>True when the counter went up; a counter that appears where there was none
    /// counts too (GSX had not sent the <c>simbrief</c> key before its first reload).</summary>
    internal static bool GenIncreased(int? before, int? after)
        => after is { } now && (before is not { } then || now > then);

    private static string Describe(int? gen)
        => gen?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";

    private sealed record WalkResult(
        GsxIntentResult Result,
        bool PickSent,
        bool HandlerDataPatched,
        bool RowMissing,
        string PageName,
        IReadOnlyList<string> PagesSeen,
        bool Displaced = false,
        int Attempts = 1,
        IReadOnlyList<string>? DisplacedPages = null);

    /// <summary>
    /// The walk, started again when another GSX action moved the menu during it. EFRO
    /// 2026-12-14 20:29:38Z (wire trace): the sequencer sent <c>service.trigger Catering</c>
    /// 15 ms before the walk picked "Next Page ▶"; GSX answered with the gate menu, the page
    /// turn took that for page 2 (its check is "the rows changed"), and the walk said "this
    /// GSX version shows no SimBrief row" — which also switched the reload off for that OFP.
    /// The same GSX had the row on page 2 twenty hours before. A page after "Additional
    /// Services ▶" that does not have that title is not a page of the list.
    /// </summary>
    private async Task<WalkResult> WalkToSimbriefRowAsync(CancellationToken cancellationToken)
    {
        var displacedPages = new List<string>();
        for (var attempt = 1; ; attempt++)
        {
            var walk = await WalkOnceAsync(cancellationToken).ConfigureAwait(false);
            if (!walk.Displaced)
            {
                return walk with { Attempts = attempt, DisplacedPages = displacedPages };
            }

            displacedPages.AddRange(walk.PagesSeen.Select(p => $"try {attempt}: {p}"));
            _logger.LogInformation(
                "SimBrief reload: another GSX action moved the menu to {Menu} during the search (try {Attempt} of {Max})",
                walk.PageName, attempt, WalkAttempts);
            if (attempt >= WalkAttempts)
            {
                return walk with { Attempts = attempt, DisplacedPages = displacedPages };
            }

            await Task.Delay(WalkRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gate menu → "Additional Services ▶" → "Next Page ▶" × <c>gsx.simbriefReloadMenuPages</c>,
    /// picking the first row that matches on whichever page shows it. Every hop is an intent
    /// through the executor (safe-fail, TOCTOU re-resolve); a hop that fails ends the walk
    /// with its result. RowMissing is true only when every reachable page was read.
    /// </summary>
    private async Task<WalkResult> WalkOnceAsync(CancellationToken cancellationToken)
    {
        var mirror = _api.Mirror;
        var pagesSeen = new List<string>();
        var maxPages = Math.Max(0, _options.CurrentValue.SimbriefReloadMenuPages);

        // Reach the gate menu (navigation-only intent: open + title check, no pick).
        var reach = await _executor.ExecuteAsync(new GsxMenuIntent
        {
            Name = "SimBrief reload (gate menu)",
            TitlePrefixes = [GateMenuTitle],
        }, cancellationToken).ConfigureAwait(false);
        if (!reach.Succeeded)
        {
            return new(reach, false, false, false, GateMenuTitle, pagesSeen);
        }

        var onGateMenu = true;
        for (var hop = 0; hop <= maxPages + 1; hop++)
        {
            var menu = mirror.MenuShown ? mirror.Menu : null;
            if (menu is null)
            {
                return new(new GsxIntentResult(GsxIntentOutcome.GsxNoResponse, "menu vanished during the walk"), false, false, false, "", pagesSeen);
            }

            pagesSeen.Add(GsxMenuPaging.DescribePage(menu, pagesSeen.Count));
            if (!onGateMenu && !menu.Title.StartsWith(AdditionalServicesTitle, StringComparison.OrdinalIgnoreCase))
            {
                // Not a page of the list: something else moved the menu. Nothing is picked here.
                return new(
                    new GsxIntentResult(GsxIntentOutcome.ItemNotAvailable, $"the menu was moved to '{menu.Title}' during the search"),
                    false, false, false, $"'{menu.Title}'", pagesSeen, Displaced: true);
            }

            if (menu.Entries.Any(SimbriefLine.IsMatch))
            {
                var pick = await PickSimbriefRowAsync(menu.Title, cancellationToken).ConfigureAwait(false);
                return pick with { PagesSeen = pagesSeen };
            }

            GsxIntentResult? hopResult;
            if (onGateMenu)
            {
                if (!menu.Entries.Any(AdditionalServicesRow.IsMatch))
                {
                    break;
                }

                hopResult = await _executor.ExecuteAsync(new GsxMenuIntent
                {
                    Name = "SimBrief reload (Additional Services)",
                    TitlePrefixes = [GateMenuTitle],
                    EntryPattern = AdditionalServicesRow,
                    Verify = m => m.MenuShown && m.Menu?.Title.StartsWith(AdditionalServicesTitle, StringComparison.OrdinalIgnoreCase) == true,
                }, cancellationToken).ConfigureAwait(false);
                onGateMenu = false;
            }
            else
            {
                if (pagesSeen.Count - 1 >= maxPages)
                {
                    break; // the bound: the gate menu plus maxPages Additional Services pages
                }

                hopResult = await GsxMenuPaging.TurnPageAsync(_executor, "SimBrief reload (next page)", [AdditionalServicesTitle], menu.Entries, cancellationToken).ConfigureAwait(false);
                if (hopResult is null)
                {
                    break; // the last page
                }

                if (GsxMenuPaging.MenuWasReplaced(hopResult))
                {
                    // Another action's menu is up (commit BI: the turn itself says so now).
                    // The top of the loop reads it: another title ends this try as "moved";
                    // the list's own title again means GSX put the page back, and the walk
                    // goes on.
                    continue;
                }
            }

            if (!hopResult.Succeeded)
            {
                return new(hopResult, false, false, false, menu.Title, pagesSeen);
            }
        }

        return new(
            new GsxIntentResult(GsxIntentOutcome.ItemNotAvailable, $"no entry matches {SimbriefLine} on {pagesSeen.Count} page(s)"),
            false, false, true, "", pagesSeen);
    }

    private async Task<WalkResult> PickSimbriefRowAsync(string pageTitle, CancellationToken cancellationToken)
    {
        var mirror = _api.Mirror;
        var handlerDataPatched = false;
        var pickSent = false;
        void OnMirrorUpdated(string key)
        {
            if (key.Equals("handlerData", StringComparison.OrdinalIgnoreCase))
            {
                handlerDataPatched = true;
            }
        }

        var intent = new GsxMenuIntent
        {
            Name = "SimBrief reload",
            TitlePrefixes = [pageTitle],
            EntryPattern = SimbriefLine,
            // Verify runs only after menu.pick was accepted, so its first call is the
            // "sent" mark. Success = GSX re-read the plan (handlerData patched) or the
            // menu reacted (closed / moved off this page).
            Verify = m =>
            {
                pickSent = true;
                return handlerDataPatched || !m.MenuShown
                    || m.Menu?.Title.Equals(pageTitle, StringComparison.OrdinalIgnoreCase) != true;
            },
            VerifyTimeout = VerifyBudget,
        };

        mirror.Updated += OnMirrorUpdated;
        GsxIntentResult result;
        try
        {
            result = await _executor.ExecuteAsync(intent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mirror.Updated -= OnMirrorUpdated;
        }

        // A row that matched twice on one page is as unusable as a missing one.
        var rowMissing = !result.Succeeded && !pickSent && result.Outcome is GsxIntentOutcome.AmbiguousMatch;
        return new(result, pickSent, handlerDataPatched, rowMissing, $"'{pageTitle}'", []);
    }

    /// <summary>The safe moment: GSX Ready and the aircraft parked at the gate (ground phase
    /// before pushback, engines off, not rolling) with an OFP to reload.</summary>
    private bool AtGateAndReady(out string reason)
    {
        if (_api.Readiness != GsxReadiness.Ready)
        {
            reason = $"GSX is not ready ({_api.Readiness})";
            return false;
        }

        if (_ofpStore.Current is null)
        {
            reason = "no OFP loaded — fetch the SimBrief plan first";
            return false;
        }

        var view = _flightState.Snapshot();
        var data = view.Data;
        if (!_flightState.CurrentPhase.IsAtGate())
        {
            reason = $"the aircraft is not at the gate ({_flightState.CurrentPhase}) — GSX reads the plan at the stand only";
            return false;
        }

        if (data is not null && (!data.OnGround || data.AnyEngineRunning || data.GroundSpeedKt > 1))
        {
            reason = "the aircraft is moving or an engine is running — wait until parked with engines off";
            return false;
        }

        reason = "";
        return true;
    }

    private GsxSimbriefReloadOutcome Report(
        string source,
        string? requestId,
        GsxSimbriefReloadOutcome outcome,
        bool rowMissing,
        IReadOnlyList<string> pagesSeen,
        string method = MethodMenu,
        int? genBefore = null,
        int? genAfter = null,
        int attempts = 1,
        bool displaced = false,
        IReadOnlyList<string>? displacedPages = null,
        bool idleRetryArmed = false)
    {
        _logger.LogInformation("GSX SimBrief reload ({Source}): {Status} — {Detail}", source, outcome.Status, outcome.Detail);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, "SimBrief reload", $"{source}: {outcome.Status} — {outcome.Detail}"));
        _eventLog.Record("gsx-decision", new { action = "SimBrief reload", reason = $"{source}: {outcome.Status} — {outcome.Detail}" });
        _eventLog.Record("gsx-simbrief-reload", new
        {
            trigger = source,
            outcome = outcome.Status.ToString(),
            detail = outcome.Detail,
            ofpRequestId = requestId,
            pagesSeen,
            rowMissing,
            // How the reload was done: "command" (command.run RELOAD_SIMBRIEF) or "menu" (the
            // walk). genBefore / genAfter are simbrief.gen around a command; left out when GSX
            // sent no counter, and always for the menu walk.
            method,
            genBefore,
            genAfter,
            // The menu walk only (rc.19): how many times it was started, whether another GSX
            // action moved the menu away on the last try, and the pages of the tries that
            // were moved ("try 1: 'title' p0: [...]").
            attempts,
            displaced,
            displacedPages = displacedPages ?? [],
            // Commit BI: true when this moved end armed the one more try (trigger
            // "new OFP (menu idle)") for when the GSX menu has been idle.
            idleRetryArmed,
        });

        // The Status card note (issue #174): once per app session for a missing row — the
        // pages it read are the evidence for the next reader; later outcomes replace it.
        if (rowMissing)
        {
            if (!_rowMissingReported)
            {
                _rowMissingReported = true;
                _logger.LogWarning(
                    "This GSX version shows no SimBrief row on the gate menu or the {Count} Additional Services page(s) read — the reload is off for this OFP; set a SimBrief username in GSX's own settings if it has one. Pages: {Pages}",
                    Math.Max(0, pagesSeen.Count - 1), string.Join("; ", pagesSeen));
                _diagnostics.UpdateSimbriefReload(new GsxSimbriefReloadView(
                    DateTimeOffset.UtcNow, outcome.Status.ToString(),
                    "This GSX version shows no SimBrief row (gate menu + Additional Services pages read). The automatic reload is off for this flight plan; GSX reads SimBrief itself when a SimBrief username is set in its own settings.",
                    RowMissing: true));
            }
        }
        else
        {
            _diagnostics.UpdateSimbriefReload(new GsxSimbriefReloadView(DateTimeOffset.UtcNow, outcome.Status.ToString(), outcome.Detail, RowMissing: false));
        }

        return outcome;
    }
}
