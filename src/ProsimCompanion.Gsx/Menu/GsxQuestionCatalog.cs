using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Gsx.Menu;

/// <summary>
/// The question/answer catalogue (docs/integrations/gsx-remote-api.md §5): registers handlers on
/// the rising-edge dispatcher for the GSX-raised menus that have configured answers. Every
/// handler checks its option live (hot-reload friendly), answers through the safe-fail intent
/// executor, and records a decision — including "left for the user" — so a smoke test shows
/// exactly what was answered and why.
/// </summary>
public sealed class GsxQuestionCatalog
{
    private readonly IGsxRemoteApi _api;
    private readonly GsxMenuIntentExecutor _executor;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly IFlightPhaseSource _flightState;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GsxQuestionCatalog> _logger;
    private readonly PushbackChoiceStore? _pushbackChoice;
    private readonly Gate.IGsxAssignedGateSource? _assignedGate;
    private readonly DeiceRequestStore? _deiceRequest;
    private readonly DeiceActivityStore? _deiceActivity;
    private readonly Core.Deice.DeiceHoldoverService? _holdover;
    private readonly GsxJetwayMenuPicker? _jetwayMenu;
    private volatile bool _directionAutoSelected;
    private volatile bool _selectPositionSeenWhileMoving;

    /// <summary>GSX's direction menu title (manual p.24).</summary>
    internal const string PushbackDirectionTitle = "Select pushback direction";

    /// <summary>GSX's two de-icing menus as the 2026-10-10 EFHK log shows them (issue #166):
    /// the fluid and the concentration are asked SEPARATELY — "Select fluid type" 62 s after
    /// the crew went Active, "Select concentration" 11 s later. The catalogue only knew the
    /// predecessor's combined "Select de-icing type" title, so both were "left for the user"
    /// and GSX sprayed its default while the holdover card armed with the configured fluid.</summary>
    internal const string FluidTypeTitle = "Select fluid type";
    internal const string ConcentrationTitle = "Select concentration";
    internal const string LegacyDeiceTypeTitle = "Select de-icing type";

    public GsxQuestionCatalog(
        IGsxRemoteApi api,
        GsxMenuIntentExecutor executor,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        IFlightPhaseSource flightState,
        JsonlEventLog eventLog,
        ILogger<GsxQuestionCatalog> logger,
        PushbackChoiceStore? pushbackChoice = null,
        Gate.IGsxAssignedGateSource? assignedGate = null,
        DeiceRequestStore? deiceRequest = null,
        DeiceActivityStore? deiceActivity = null,
        GsxJetwayMenuExpectation? jetwayMenu = null,
        Core.Deice.DeiceHoldoverService? holdover = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(flightState);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _api = api;
        _executor = executor;
        _options = options;
        _diagnostics = diagnostics;
        _flightState = flightState;
        _eventLog = eventLog;
        _logger = logger;
        _pushbackChoice = pushbackChoice;
        _assignedGate = assignedGate;
        _deiceRequest = deiceRequest;
        _deiceActivity = deiceActivity;
        _holdover = holdover;
        _jetwayMenu = jetwayMenu is null ? null : new GsxJetwayMenuPicker(api, executor, jetwayMenu, RecordDecision);

        // App-lifetime singleton — no unsubscribe needed. A Couatl engine restart starts a new
        // GSX session, so the once-per-session direction latch re-arms.
        _api.Mirror.SidChanged += (_, _) =>
        {
            _directionAutoSelected = false;
            _selectPositionSeenWhileMoving = false;
        };
        _flightState.PhaseChanged += OnPhaseChanged;

        if (_pushbackChoice is not null)
        {
            // The pilot answers the FO (or clicks a Korry button) while GSX's direction menu is
            // still open: apply it now. And when the menu goes away, withdraw the open question.
            _pushbackChoice.Observe(snapshot =>
            {
                if (snapshot.Choice is not null && IsPushbackDirectionMenuOpen() && !_directionAutoSelected)
                {
                    _ = HandlePushbackDirectionAsync(CancellationToken.None);
                }
            });
            _api.Mirror.Updated += key =>
            {
                if ((key.Equals("menushown", StringComparison.OrdinalIgnoreCase) || key.Equals("menu", StringComparison.OrdinalIgnoreCase))
                    && !IsPushbackDirectionMenuOpen())
                {
                    _pushbackChoice.Withdraw();
                }
            };
        }
    }

    private bool IsPushbackDirectionMenuOpen()
        => _api.Mirror.MenuShown
            && _api.Mirror.Menu?.Title.StartsWith(PushbackDirectionTitle, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Registers all catalogued questions on the dispatcher.</summary>
    public void RegisterAll(GsxQuestionDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);

        // The jetway submenu after the app's own OperateJetways trigger (EGLL 545L,
        // 2026-12-10): at some stands GSX asks which door to undock instead of toggling.
        if (_jetwayMenu is { } jetwayMenu)
        {
            dispatcher.Register(GsxJetwayMenuPicker.TitlePrefix + "s", ct => jetwayMenu.HandleAsync(ct));
        }

        dispatcher.Register("Request FollowMe", ct => AnswerIfAsync(
            () => _options.CurrentValue.SkipFollowMe,
            "FollowMe question",
            "Request FollowMe",
            "^no",
            closeAfter: true,
            ct));

        // GSX 4's crew menus offer Nobody/Crew/Pilots/Both — the configured entry is picked
        // exactly (pattern built at dispatch time so setting changes hot-apply).
        dispatcher.Register("Do you want to board crew", ct => AnswerIfAsync(
            () => _options.CurrentValue.AnswerCrewQuestions,
            "board-crew question",
            "Do you want to board crew",
            $"^{Regex.Escape(_options.CurrentValue.CrewBoardingAnswer)}$",
            closeAfter: true,
            ct));

        dispatcher.Register("Do you want to deboard crew", ct => AnswerIfAsync(
            () => _options.CurrentValue.AnswerCrewQuestions,
            "deboard-crew question",
            "Do you want to deboard crew",
            $"^{Regex.Escape(_options.CurrentValue.CrewBoardingAnswer)}$",
            closeAfter: true,
            ct));

        dispatcher.Register("Do you want to request", ct => AnswerIfAsync(
            () => _options.CurrentValue.ConfirmPushbackRequest,
            "pushback confirmation",
            "Do you want to request",
            "^yes",
            closeAfter: true,
            ct));

        dispatcher.Register("Ice warning", HandleIceWarningAsync);

        // Menu title from Prosim2GSX GsxConstants.MenuTugAttach — verified constant, not guessed.
        dispatcher.Register("Attach Pushback Tug", HandleTugQuestionAsync);

        dispatcher.Register("Select pushback direction", HandlePushbackDirectionAsync);
        dispatcher.Register(FluidTypeTitle, HandleFluidTypeMenuAsync);
        dispatcher.Register(ConcentrationTitle, HandleConcentrationMenuAsync);
        dispatcher.Register(LegacyDeiceTypeTitle, HandleDeIceTypeAsync);

        // Facility/parking-conflict surfaces (issue #44): GSX raises these when its remembered
        // parking disagrees with the aircraft's stand (or a parking change is attempted while
        // services run). No safe automated answer is known yet — the value is the decision-log
        // visibility, which names the gate GSX is anchored on instead of "no question handler".
        dispatcher.Register("Change parking or service", HandleParkingConflictAsync);

        // The unknown-parking spawn (issue #44, 2026-08-23 LGAV): GSX raises "Select
        // Position at <airport>" when it does not recognize the aircraft's stand. The menu
        // stays with the user (picking a stand is a crew decision) — registering it turns
        // the anonymous "no question handler" line into a named decision; the pilot-facing
        // conflict itself is published by the ground-prep coordinator's hold.
        dispatcher.Register("Select Position", ct =>
        {
            HandleSelectPosition();
            return Task.CompletedTask;
        });
        dispatcher.Register("This will revoke all active services", ct =>
        {
            RecordDecision(
                "revoke-services confirmation",
                "left for the user (never auto-answered — revoking active services is a crew decision)");
            return Task.CompletedTask;
        });
        dispatcher.Register("Select handling operator", ct => HandleOperatorMenuAsync("handling operator", ct));
        dispatcher.Register("Select catering operator", ct => HandleOperatorMenuAsync("catering operator", ct));
    }

    private async Task AnswerIfAsync(
        Func<bool> enabled,
        string questionName,
        string titlePrefix,
        string answerPattern,
        bool closeAfter,
        CancellationToken cancellationToken)
    {
        if (!enabled())
        {
            RecordDecision(questionName, "left for the user (disabled in settings)");
            return;
        }

        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = questionName,
                TitlePrefixes = [titlePrefix],
                EntryPattern = new Regex(answerPattern, RegexOptions.IgnoreCase),
            },
            cancellationToken).ConfigureAwait(false);

        RecordDecision(questionName, result.Succeeded ? $"answered: {result.Detail}" : $"{result.Outcome}: {result.Detail}");

        if (result.Succeeded && closeAfter)
        {
            // GSX does not reliably dismiss question prompts after a pick — close explicitly.
            _ = await _api.SendCommandAsync("menu.close", null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>GSX's "Attach Pushback Tug" question raised during boarding. The predecessor
    /// answered POSITIONALLY — yes = entry 1, no = entry 2 (its DispatchTug; the entries are
    /// not literal yes/no text) — so the entry text is taken from the live menu at that index
    /// and re-found exactly (TOCTOU-safe, same pattern as the operator menus).</summary>
    private async Task HandleTugQuestionAsync(CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var answer = options.TugQuestionAnswer;
        if (!options.AutomationEnabled
            || string.Equals(answer, "ignore", StringComparison.OrdinalIgnoreCase))
        {
            RecordDecision("tug question", "left for the user (gsx.tugQuestionAnswer)");
            return;
        }

        var menu = _api.Mirror.Menu;
        if (menu is null || !_api.Mirror.MenuShown)
        {
            return;
        }

        var index = string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        if (index >= menu.Entries.Count)
        {
            RecordDecision(
                "tug question",
                $"left for the user (menu shows {menu.Entries.Count} entries — expected at least {index + 1})");
            return;
        }

        var entry = menu.Entries[index];
        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = "tug question answer",
                TitlePrefixes = ["Attach Pushback Tug"],
                EntryPattern = new Regex($"^{Regex.Escape(entry)}$"),
            },
            cancellationToken).ConfigureAwait(false);

        RecordDecision(
            "tug question",
            result.Succeeded ? $"answered '{answer}' — picked '{entry}'" : $"{result.Outcome}: {result.Detail}");

        // Predecessor force-closed this prompt only when crew questions are skipped (the crew
        // question follows it in the same menu flow — closing early would eat that prompt).
        if (result.Succeeded && options.SkipCrewBoardingQuestion)
        {
            _ = await _api.SendCommandAsync("menu.close", null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Issue #44 diagnostics: the "Change parking or service" menu's first entry names
    /// the facility GSX is anchored on ("Change Facility [… Gate D5 …]") — logging it makes a
    /// stale-facility conflict visible the moment it happens, next to the gate session the
    /// mirror reports. When the session gate is UNKNOWN (EGLL Stand 547, 2026-08-22: GSX did
    /// not recognize the spawn position and the pilot restarted the app four times at a state
    /// no restart can fix) the conflict is also published to the diagnostics store, which
    /// drives the Flight Status row and the FO's spoken guidance. The menu itself stays with
    /// the user (its semantics are unverified) — the app advises, never clicks.
    /// <para>Not a conflict (issue #157, LKPR 2026-10-04): the facility is the arrival gate
    /// gate.select assigned. GSX shows this menu in the air right after the assignment
    /// ("Change Facility [Gate C 29]") and names the parking in the mirror only at the stand —
    /// the FO warned of an unknown parking at the gate GSX had prepared and then served.</para></summary>
    private Task HandleParkingConflictAsync(CancellationToken cancellationToken)
    {
        var facilityEntry = _api.Mirror.MenuShown
            ? _api.Mirror.Menu?.Entries.FirstOrDefault(e => e.StartsWith("Change Facility", StringComparison.OrdinalIgnoreCase))
            : null;
        var gateKey = _api.Mirror.GateContextKey;

        if (facilityEntry is not null && gateKey is null
            && _assignedGate?.AssignedGate is { } assigned
            && Gate.GsxGateResolver.FacilityNamesGate(ExtractFacility(facilityEntry), assigned.Requested, assigned.GsxName))
        {
            RecordDecision(
                "parking-change menu",
                $"left for the user — GSX is anchored on '{facilityEntry}', the arrival gate {assigned.Requested} "
                    + "it accepted; not a parking conflict");
            _diagnostics.UpdateParkingConflict(null);
            return Task.CompletedTask;
        }

        // Same number, different suffix = not a conflict (issue #156, EFHK 2026-10-11): W36
        // was refused, GSX anchored on "Gate 36B with Safedock©" and serviced it, and the FO
        // announced an unrecognised parking. The request adopts GSX's pick.
        if (facilityEntry is not null && gateKey is null
            && _assignedGate?.TryAdoptFacility(ExtractFacility(facilityEntry)) == true)
        {
            RecordDecision(
                "parking-change menu",
                $"left for the user — GSX is anchored on '{facilityEntry}', our arrival gate's number with "
                    + "another suffix; adopted as the assignment (same number, different suffix = not a conflict)");
            _diagnostics.UpdateParkingConflict(null);
            return Task.CompletedTask;
        }

        // The stand of our arrival request under another facility name, or the stand the
        // pilot picked in GSX (LGTS 2026-12-11, 05:43:36Z: 'Change Facility [Terminal/Main
        // Apron Gate 10B]' for our "TERMINAL 2 GATE 10B" was published as a conflict and
        // spoken at the right stand at 06:15:26Z).
        if (facilityEntry is not null && gateKey is null
            && _assignedGate?.TryYieldTo(ExtractFacility(facilityEntry)) == true)
        {
            RecordDecision(
                "parking-change menu",
                $"left for the user — GSX is anchored on '{facilityEntry}': the stand of our arrival request, or the "
                    + "stand picked in GSX (kept; our request is cancelled); not a parking conflict");
            _diagnostics.UpdateParkingConflict(null);
            return Task.CompletedTask;
        }

        RecordDecision(
            "parking-change menu",
            facilityEntry is null
                ? "left for the user"
                : $"left for the user — GSX is anchored on '{facilityEntry}' while the session gate is "
                    + $"'{gateKey ?? "unknown"}' (facility/stand conflict? see issue #44)");

        if (facilityEntry is not null && gateKey is null)
        {
            _diagnostics.UpdateParkingConflict(new GsxParkingConflictView(
                DateTimeOffset.UtcNow, ExtractFacility(facilityEntry)));
        }
        else if (gateKey is not null)
        {
            // The session gate is known again — whatever conflict stood is over.
            _diagnostics.UpdateParkingConflict(null);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The "Select Position at …" menu has three different meanings, and only one of them is
    /// a parking conflict (2026-09-21 review of the 09-13 and 09-20 flights):
    /// <list type="bullet">
    /// <item>Our own reposition step opened it (Reposition Aircraft → Select Position). GSX
    /// already knows the stand — the intent executor is driving this menu. Not a conflict;
    /// the FO spoke "GSX doesn't recognise our parking position" on every departure because
    /// this case was not distinguished.</item>
    /// <item>GSX asks for the arrival parking while the aircraft is still rolling (EGLL
    /// 2026-09-20: 31 s after touchdown). Normal GSX behaviour with no gate pre-selected —
    /// the pilot picks, or GSX identifies the stand on parking. Held: it becomes a conflict
    /// only if the menu is still up, with no parking identified, once parked with engines
    /// off (checked on the phase change, see <see cref="OnPhaseChanged"/>).</item>
    /// <item>The aircraft is parked, engines off, and GSX still does not know the stand —
    /// the genuine #44 case. Published (the Flight Status row + the FO's guidance).</item>
    /// </list>
    /// </summary>
    private void HandleSelectPosition()
    {
        var title = _api.Mirror.Menu?.Title ?? "Select Position at";
        if (_executor.IsDriving(title))
        {
            RecordDecision(
                "position-select menu",
                "opened by our own reposition step — GSX knows the stand; not a parking conflict");
            return;
        }

        var data = _flightState.Snapshot().Data;
        if (!ParkingConflictGate.IsParkedEnginesOff(data))
        {
            _selectPositionSeenWhileMoving = true;
            RecordDecision(
                "position-select menu",
                "left for the user — GSX is asking for the parking while the aircraft is moving or running; "
                + "a conflict only if it is still unanswered once parked");
            return;
        }

        PublishSelectPositionConflict();
    }

    private void PublishSelectPositionConflict()
    {
        RecordDecision(
            "position-select menu",
            "left for the user — GSX does not recognize the parking; pick the stand or reposition (issue #44)");

        // Publish the conflict from HERE too (issue #121, 2026-08-30 EGLL arrival): on
        // arrival there is no prep hold to publish it, so the menu appeared and the
        // pilot heard nothing. Once per standing conflict — the advisory speaks each
        // timestamp once and re-publishing would re-speak it.
        if (_diagnostics.Snapshot().ParkingConflict is null)
        {
            _diagnostics.UpdateParkingConflict(new GsxParkingConflictView(DateTimeOffset.UtcNow, ""));
        }
    }

    /// <summary>The held arrival case: the position menu appeared while rolling, the aircraft
    /// has now parked (Shutdown), and GSX still names no parking with the menu still up —
    /// that is the genuine conflict, published now rather than during the landing roll.</summary>
    private void OnPhaseChanged(object? sender, FlightPhaseChangedEventArgs e)
    {
        try
        {
            if (!_selectPositionSeenWhileMoving || !e.Current.IsAtGate())
            {
                return;
            }

            _selectPositionSeenWhileMoving = false;
            var menuStillUp = _api.Mirror.MenuShown
                && _api.Mirror.Menu?.Title.StartsWith("Select Position", StringComparison.OrdinalIgnoreCase) == true;
            if (menuStillUp && _api.Mirror.GateContextKey is null)
            {
                PublishSelectPositionConflict();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Select Position phase follow-up failed");
        }
    }

    /// <summary>"Change Facility [Terminal 5B (531-548) Stand 547 with Safedock©]" → the
    /// bracketed facility; falls back to the whole entry when the brackets are absent.</summary>
    internal static string ExtractFacility(string changeFacilityEntry)
    {
        var open = changeFacilityEntry.IndexOf('[', StringComparison.Ordinal);
        var close = changeFacilityEntry.LastIndexOf(']');
        return open >= 0 && close > open + 1
            ? changeFacilityEntry[(open + 1)..close].Trim()
            : changeFacilityEntry.Trim();
    }

    private async Task HandlePushbackDirectionAsync(CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (!options.AutomationEnabled)
        {
            RecordDecision("pushback direction menu", "left for the user (automation off)");
            return;
        }

        // GSX has been seen to re-open the direction menu mid-push (predecessor archaeology,
        // 2026-08: re-selecting then is never right) — apply the preference once per GSX
        // session; the SidChanged reset re-arms it for the next engine restart/turnaround.
        if (_directionAutoSelected)
        {
            RecordDecision("pushback direction menu", "left for the user (preference already applied this session)");
            return;
        }

        var menu = _api.Mirror.Menu;
        if (menu is null || !_api.Mirror.MenuShown)
        {
            return;
        }

        // 2026-10-04: the pilot's choice for THIS flight (voice / Korry / API) wins; else the
        // configured mode — auto applies the runway-facing suggestion, ask hands it to the FO.
        var state = _pushbackChoice?.Snapshot();
        var decision = PushbackDirectionDecider.Decide(menu.Entries, options.PushbackPreference, options.PushbackAskWhenUnsure, state);
        _eventLog.Record("pushback-direction-decision", new
        {
            kind = decision.Kind.ToString(),
            entry = decision.Entry,
            reason = decision.Reason,
            entries = menu.Entries,
            choice = state?.Choice?.Spoken,
            suggestion = state?.Suggestion?.Option.Label,
        });

        switch (decision.Kind)
        {
            case PushbackDecisionKind.Ask:
                if (_pushbackChoice is null)
                {
                    RecordDecision("pushback direction menu", $"left for the user ({decision.Reason}; no choice store)");
                    return;
                }

                _pushbackChoice.AskPilot(decision.Options);
                RecordDecision("pushback direction menu", $"asked the pilot — {decision.Reason}");
                return;

            case PushbackDecisionKind.Leave:
                RecordDecision("pushback direction menu", $"left for the user ({decision.Reason})");
                return;
        }

        // Re-match the resolved entry text exactly in the live menu (predecessor semantics): a
        // menu that changed between resolution and pick fails safe instead of picking blind.
        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = "pushback direction selection",
                TitlePrefixes = [PushbackDirectionTitle],
                EntryPattern = new Regex($"^{Regex.Escape(decision.Entry!)}$"),
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Succeeded)
        {
            _directionAutoSelected = true;
            _pushbackChoice?.Withdraw();
        }

        RecordDecision(
            "pushback direction menu",
            result.Succeeded
                ? $"picked '{decision.Entry}' — {decision.Reason}"
                : $"{result.Outcome}: {result.Detail}");
    }

    /// <summary>
    /// GSX's own "Ice warning: do you request the de-icing treatment?" offer. With
    /// <c>gsx.autoDeIce</c> off it is left for the user, as before. On, the answer obeys the
    /// app's own de-icing decision (issue #166, EFHK 2026-10-10: the captain's question had
    /// been declined, yet this handler picked 'Yes' and the trucks came anyway): a declined
    /// question answers <b>No</b>; a question still standing is left open (the pilot's pick on
    /// GSX's menu is then their answer — a direct call counts as "yes"); an accepted or
    /// auto-requested de-ice answers Yes. With the policy off, or a verdict that never asked
    /// (not required / no data), GSX's own icing judgement stands and the legacy Yes applies.
    /// <para>A treatment already completed this departure answers <b>No</b> (EFHK 2026-12-11:
    /// de-icing completed at 02:40:08Z; at pushback, 02:46:34Z, GSX asked again and the app
    /// picked Yes because de-icing was still "requested this departure" - a second treatment
    /// ran 02:48:03-02:50:15Z). Only when the holdover time of that treatment has expired is
    /// the offer left on GSX's menu: a second treatment is then the captain's decision.</para>
    /// </summary>
    private async Task HandleIceWarningAsync(CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (!options.AutoDeIce)
        {
            RecordDecision("de-icing offer", "left for the user (disabled in settings)");
            return;
        }

        var deice = _deiceRequest?.Snapshot() ?? DeiceRequestSnapshot.Empty;
        var holdoverExpired = _holdover?.Snapshot().Expired == true;
        var answer = IceWarningAnswer(deice, DateTimeOffset.UtcNow, holdoverExpired);
        if (answer is null && deice.Completed is { } done)
        {
            RecordDecision(
                "de-icing offer",
                $"left for the captain — the treatment completed at {done.AtUtc:HH:mm:ss}Z and its holdover time has expired (pick Yes on GSX's menu for a second treatment)");
            return;
        }

        if (answer is null && TimedOutUnanswered(deice))
        {
            RecordDecision(
                "de-icing offer",
                "left for the user — the de-icing question was not answered (timeout), and that is not the captain's no: pick Yes or No on GSX's menu");
            return;
        }

        if (answer is null)
        {
            RecordDecision(
                "de-icing offer",
                "left for the user — the captain's de-icing question is still open (answer it, or pick on GSX's menu: a direct call counts as yes)");
            return;
        }

        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = "de-icing offer",
                TitlePrefixes = ["Ice warning"],
                EntryPattern = new Regex(answer.Value ? "^yes" : "^no", RegexOptions.IgnoreCase),
            },
            cancellationToken).ConfigureAwait(false);

        var why = deice.Completed is { } completed
            ? $"de-icing was completed at {completed.AtUtc:HH:mm:ss}Z this departure and its holdover time has not expired"
            : deice.Declined is not null
            ? $"the captain declined de-icing ({deice.Declined})"
            : deice.RequestThisCycle
                ? deice.AtPad ? "de-icing is planned at the pad after the pushback" : "de-icing is requested this departure"
                : $"policy verdict {deice.Verdict} — GSX's own icing judgement stands";
        RecordDecision(
            "de-icing offer",
            result.Succeeded ? $"answered: {result.Detail} — {why}" : $"{result.Outcome}: {result.Detail}");

        if (result.Succeeded && !answer.Value)
        {
            // GSX does not reliably dismiss question prompts after a pick — close explicitly.
            _ = await _api.SendCommandAsync("menu.close", null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>true = Yes, false = No, null = leave the offer for the user. Pure, for tests.</summary>
    /// <param name="holdoverExpired">The holdover card reports the time of the completed
    /// treatment as expired (no holdover figure = never expired: the app never repeats a
    /// treatment by itself).</param>
    public static bool? IceWarningAnswer(DeiceRequestSnapshot deice, DateTimeOffset nowUtc, bool holdoverExpired = false)
        => IceWarningAnswerCore(deice, nowUtc, holdoverExpired);

    /// <summary>True when the de-icing question ended by the clock, with no answer from the
    /// captain and no treatment done.</summary>
    public static bool TimedOutUnanswered(DeiceRequestSnapshot deice)
    {
        ArgumentNullException.ThrowIfNull(deice);
        return deice.Completed is null && deice.Asking.Answer is { Accepted: false, Source: "timeout" };
    }

    private static bool? IceWarningAnswerCore(DeiceRequestSnapshot deice, DateTimeOffset nowUtc, bool holdoverExpired)
    {
        ArgumentNullException.ThrowIfNull(deice);

        // One treatment per departure: done is done, whatever the answer of the cycle was.
        if (deice.Completed is not null)
        {
            return holdoverExpired ? null : false;
        }

        if (deice.RequestThisCycle)
        {
            // Planned for the pad after the pushback (gsx.deice.location = remotePad, rc.19):
            // the offer at the pushback is for a treatment here and now — No.
            return !deice.AtPad;
        }

        // A timeout is not the captain's answer (2026-12-15 01:05:39Z: GSX's offer at the
        // pushback was answered "No" for a question nobody had answered): the offer is left
        // for the pilot. A "no" the captain gave (voice, web, a command) still answers No.
        if (TimedOutUnanswered(deice))
        {
            return null;
        }

        if (deice.Declined is not null)
        {
            return false;
        }

        return deice.QuestionOpen(nowUtc) ? null : true;
    }

    /// <summary>The fluid-type menu ("Type I" … "Type IV" entries): answered from
    /// <c>gsx.deIceFluidType</c> when the offer is auto-accepted OR the app itself requested
    /// de-icing this cycle (the settings hint promises the same fluid for both). A de-ice the
    /// pilot ordered from the GSX menu with auto-accept off stays theirs to answer.</summary>
    private Task HandleFluidTypeMenuAsync(CancellationToken cancellationToken)
        => HandleDeiceFluidMenuAsync(
            "fluidType",
            FluidTypeTitle,
            options => FluidTypePattern(options.DeIceFluidType),
            options => $"{options.DeIceFluidType}",
            cancellationToken);

    /// <summary>The concentration menu ("100%", "75%" … entries) from <c>gsx.deIceConcentration</c>.</summary>
    private Task HandleConcentrationMenuAsync(CancellationToken cancellationToken)
        => HandleDeiceFluidMenuAsync(
            "concentration",
            ConcentrationTitle,
            options => ConcentrationPattern(options.DeIceConcentration),
            options => $"{options.DeIceConcentration}%",
            cancellationToken);

    private async Task HandleDeiceFluidMenuAsync(
        string asked,
        string title,
        Func<GsxOptions, Regex> pattern,
        Func<GsxOptions, string> wanted,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var deice = _deiceRequest?.Snapshot();
        var action = $"de-icing {asked} menu";
        if (!options.AutoDeIce && deice?.RequestThisCycle != true)
        {
            RecordDecision(action, "left for the user (auto-accept off and the app did not request de-icing)");
            _eventLog.Record("gsx-deice-fluid", new { asked, answered = false, source = "user", entries = _api.Mirror.Menu?.Entries });
            return;
        }

        var menu = _api.Mirror.Menu;
        if (menu is null || !_api.Mirror.MenuShown)
        {
            return;
        }

        var regex = pattern(options);
        var picked = menu.Entries.FirstOrDefault(regex.IsMatch);
        if (picked is null)
        {
            RecordDecision(action, $"left for the user — no entry matches {wanted(options)} among [{string.Join(" | ", menu.Entries)}]");
            _eventLog.Record("gsx-deice-fluid", new { asked, answered = false, source = "settings", wanted = wanted(options), entries = menu.Entries });
            return;
        }

        // Re-find by exact entry text (TOCTOU-safe: the intent resolves against the live menu).
        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = $"de-icing {asked} selection",
                TitlePrefixes = [title],
                EntryPattern = new Regex($"^{Regex.Escape(picked)}$"),
            },
            cancellationToken).ConfigureAwait(false);

        RecordDecision(
            action,
            result.Succeeded ? $"picked '{picked}' for {wanted(options)} (settings)" : $"{result.Outcome}: {result.Detail}");

        if (result.Succeeded)
        {
            var fluidType = asked == "fluidType" ? FluidTypeOf(picked) : null;
            var concentration = asked == "concentration" ? ConcentrationOf(picked) : null;
            _deiceActivity?.RecordMenuAnswer(fluidType, concentration);
            _eventLog.Record("gsx-deice-fluid", new
            {
                asked,
                answered = true,
                fluidType = fluidType ?? _deiceActivity?.Snapshot().MenuFluidType,
                concentration = concentration ?? _deiceActivity?.Snapshot().MenuConcentration,
                source = "settings",
                picked,
                entries = menu.Entries,
            });
        }
    }

    /// <summary>"Type IV" → matches "Type IV", "Type IV (100%)", never "Type I"/"Type II"
    /// — the roman numeral must end at a word boundary. Public and pure for tests.</summary>
    public static Regex FluidTypePattern(string configuredFluidType)
    {
        ArgumentNullException.ThrowIfNull(configuredFluidType);
        var roman = Core.Deice.DeiceHoldoverService.ParseFluidType(configuredFluidType) switch
        {
            1 => "I",
            2 => "II",
            3 => "III",
            _ => "IV",
        };
        return new Regex($@"(?<![A-Z])Type\s*{roman}(?![IV])", RegexOptions.IgnoreCase);
    }

    /// <summary>"75" → matches "75%", "75 %", "75/25", "Type IV 75%"; never "175".</summary>
    public static Regex ConcentrationPattern(string configuredConcentration)
    {
        ArgumentNullException.ThrowIfNull(configuredConcentration);
        var digits = new string(configuredConcentration.Where(char.IsDigit).ToArray());
        return new Regex($@"(?<!\d){(digits.Length == 0 ? "100" : digits)}(?!\d)");
    }

    /// <summary>The fluid type a menu entry names (1–4), null when none.</summary>
    public static int? FluidTypeOf(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var m = Regex.Match(entry, @"(?<![A-Z])Type\s*(IV|III|II|I)(?![IV])", RegexOptions.IgnoreCase);
        return m.Success
            ? m.Groups[1].Value.ToUpperInvariant() switch { "I" => 1, "II" => 2, "III" => 3, _ => 4 }
            : null;
    }

    /// <summary>The concentration a menu entry names (first 1–100 figure), null when none.</summary>
    public static int? ConcentrationOf(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var m = Regex.Match(entry, @"(?<!\d)(\d{1,3})(?!\d)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var value) && value is >= 1 and <= 100 ? value : null;
    }

    /// <summary>The predecessor's combined "Select de-icing type" menu (one entry carrying
    /// both tokens) — kept for GSX builds that still show it.</summary>
    private async Task HandleDeIceTypeAsync(CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (!options.AutoDeIce && _deiceRequest?.Snapshot().RequestThisCycle != true)
        {
            RecordDecision("de-icing type menu", "left for the user (auto-accept off and the app did not request de-icing)");
            return;
        }

        // The entry must carry both the fluid-type token and the concentration token.
        var pattern = $"(?=.*{FluidTypePattern(options.DeIceFluidType)})(?=.*{ConcentrationPattern(options.DeIceConcentration)})";
        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = "de-icing type selection",
                TitlePrefixes = [LegacyDeiceTypeTitle],
                EntryPattern = new Regex(pattern, RegexOptions.IgnoreCase),
            },
            cancellationToken).ConfigureAwait(false);

        RecordDecision(
            "de-icing type menu",
            result.Succeeded
                ? $"selected {options.DeIceFluidType} {options.DeIceConcentration}%: {result.Detail}"
                : $"{result.Outcome}: {result.Detail}");

        if (result.Succeeded)
        {
            _deiceActivity?.RecordMenuAnswer(
                Core.Deice.DeiceHoldoverService.ParseFluidType(options.DeIceFluidType),
                int.TryParse(options.DeIceConcentration, out var c) ? c : null);
            _eventLog.Record("gsx-deice-fluid", new
            {
                asked = "combined",
                answered = true,
                fluidType = Core.Deice.DeiceHoldoverService.ParseFluidType(options.DeIceFluidType),
                concentration = options.DeIceConcentration,
                source = "settings",
            });
        }
    }

    private async Task HandleOperatorMenuAsync(string menuKind, CancellationToken cancellationToken)
    {
        var menu = _api.Mirror.Menu;
        if (menu is null || !_api.Mirror.MenuShown)
        {
            return;
        }

        var index = GsxOperatorMatcher.PickOperator(menu.Entries, _options.CurrentValue.OperatorPreferences);
        if (index is null)
        {
            RecordDecision($"{menuKind} menu", "left for the user (no preference matched)");
            return;
        }

        // Re-find by exact entry text (TOCTOU-safe: the intent resolves against the live menu).
        var result = await _executor.ExecuteAsync(
            new GsxMenuIntent
            {
                Name = $"{menuKind} selection",
                TitlePrefixes = [menu.Title],
                EntryPattern = new Regex($"^{Regex.Escape(menu.Entries[index.Value])}$"),
            },
            cancellationToken).ConfigureAwait(false);

        RecordDecision(
            $"{menuKind} menu",
            result.Succeeded ? $"picked '{menu.Entries[index.Value]}'" : $"{result.Outcome}: {result.Detail}");
    }

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX question {Action}: {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
        _eventLog.Record("gsx-question", new { action, reason });
    }
}
