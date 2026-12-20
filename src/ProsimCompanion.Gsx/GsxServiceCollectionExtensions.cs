using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ProsimCompanion.Core.Hosting;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx;

public static class GsxServiceCollectionExtensions
{
    /// <summary>
    /// Registers GSX Pro connectivity: the Couatl Remote API v2 client (and, as Phase 2
    /// progresses, the menu intent framework, gate selection and the ground automation state
    /// machine on top of it). Spec: docs/integrations/gsx-remote-api.md.
    /// </summary>
    public static IServiceCollection AddGsxServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<GsxRemoteApiClient>();
        services.AddSingleton<IGsxRemoteApi>(provider => provider.GetRequiredService<GsxRemoteApiClient>());
        // Diagnostics pages (ADR-0016): the GSX page and the SIM page's GSX source box.
        services.AddSingleton<Core.Diagnostics.Ecam.IDiagnosticsCollector, Diagnostics.GsxDiagnosticsCollector>();
        services.AddSingleton<Core.Diagnostics.Ecam.IDiagnosticsCollector, Diagnostics.GsxSourceDiagnosticsCollector>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<GsxRemoteApiClient>());
        // The passenger check behind a completed boarding (rc.21, DH): read only.
        services.AddSingleton<Sync.IBoardingPaxCheck, Sync.BoardingPaxCheck>();
        services.AddSingleton(provider => new GsxServiceLifecycleTracker(
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GsxServiceLifecycleTracker>>(),
            provider.GetService<Core.State.BoardingEvidenceStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Sync.IBoardingPaxCheck>(),
            provider.GetService<Core.State.BoardingShortfallStore>()));
        services.AddSingleton<IGsxServiceLifecycleView>(provider => provider.GetRequiredService<GsxServiceLifecycleTracker>());
        // One way to ask for the menu (Remote API, then the legacy LVAR — issue #141), shared
        // by the intent executor and the parking wake.
        services.AddSingleton<Menu.GsxMenuOpener>();
        services.AddSingleton<Menu.GsxMenuIntentExecutor>();
        services.AddSingleton<Menu.GsxQuestionDispatcher>();
        services.AddSingleton<Menu.GsxJetwayMenuExpectation>();
        // "Is there a jetway at this stand?" - the menu, the scenery and the kept answer (2026-12-12).
        services.AddSingleton<Sync.GsxJetwayEvidence>();
        services.AddSingleton<Menu.GsxQuestionCatalog>();
        // Manual menu driving from the web menu card (issue #135) — same executor pipeline
        // as the automation, so a pilot's click is guarded exactly like an intent.
        services.AddSingleton<Menu.GsxMenuControl>();
        services.AddSingleton<Core.State.IGsxMenuControl>(provider => provider.GetRequiredService<Menu.GsxMenuControl>());
        // Airport parking knowledge from GSX's own profiles (.ini stands + .py name templates):
        // the tier of the Core parking catalogue that knows what GSX will CALL a stand before
        // GSX has loaded the airport (issue: EFHK "W40" → "Gate 40", 2026-10-04).
        services.AddSingleton<Core.Airports.Parking.IAirportParkingSource, Profiles.GsxProfileParkingSource>();
        services.AddSingleton<Gate.GsxGateSelectionService>();
        services.AddSingleton<Core.State.IGsxGateControl>(provider => provider.GetRequiredService<Gate.GsxGateSelectionService>());
        services.AddSingleton<Gate.IGsxAssignedGateSource>(provider => provider.GetRequiredService<Gate.GsxGateSelectionService>());
        services.AddSingleton<Gate.IGsxArrivalGateRequester>(provider => provider.GetRequiredService<Gate.GsxGateSelectionService>());
        // The trigger slot (CONTEXT.md): the single serialized service.trigger path shared by
        // every sender — sequencer, on-demand commands, arrival, pushback, jetway/stairs.
        services.AddSingleton<Automation.GsxTriggerSlot>();
        services.AddSingleton<Automation.IGsxTriggerSlot>(provider => provider.GetRequiredService<Automation.GsxTriggerSlot>());
        // The departure pump behind its seams (architecture review C1): decision log, latch
        // storage, pax-target armer, inputs gatherer and effect applier are the host's own
        // modules — registered so DI shares the one lifecycle tracker, slot and stores with them.
        services.AddSingleton<Automation.IGsxDecisionLog, Automation.GsxDepartureDecisionLog>();
        services.AddSingleton<Automation.DepartureCycleLatches>();
        services.AddSingleton<Automation.GsxPaxTargetArmer>();
        services.AddSingleton<Automation.DeparturePumpGatherer>();
        services.AddSingleton<Automation.DeparturePumpEffectApplier>();
        services.AddSingleton<Automation.IDeparturePumpEffectApplier>(provider => provider.GetRequiredService<Automation.DeparturePumpEffectApplier>());
        services.AddSingleton<Automation.GsxAutomationService>();
        services.AddSingleton<Core.State.IGsxDepartureControl>(provider => provider.GetRequiredService<Automation.GsxAutomationService>());
        // The on-demand path's way into the cycle (issue #169): a hail that calls Boarding
        // before "commence ground services" arms the pax target and starts the cycle first.
        services.AddSingleton<Automation.IGsxDepartureStarter>(provider => provider.GetRequiredService<Automation.GsxAutomationService>());
        services.AddSingleton<Automation.IGsxAutomationPhaseView>(provider => provider.GetRequiredService<Automation.GsxAutomationService>());
        // One flight-plan rule for the sequencer gate AND the on-demand path (ADR-0006).
        services.AddSingleton<Automation.GsxFlightPlanMonitor>();
        services.AddSingleton<Automation.IGsxFlightPlanStatus>(provider => provider.GetRequiredService<Automation.GsxFlightPlanMonitor>());
        // On-demand per-service calls (gsx.request*/gsx.retract* commands, voice) — routed
        // through the automation's single serialized trigger slot, never a second writer.
        services.AddSingleton<GsxServiceControl>();
        services.AddSingleton<Core.State.IGsxServiceControl>(provider => provider.GetRequiredService<GsxServiceControl>());
        services.AddSingleton<Sync.GsxProsimWriter>();
        // Sync modules are startup modules (campaign #87): construction is their activation
        // (event wiring in the ctor), driven by the StartupModuleHost — never by a bootstrap
        // constructor parameter list.
        services.AddStartupModule<Sync.GsxRefuelSync>();
        services.AddStartupModule<Sync.GsxBoardingSync>();
        services.AddStartupModule<Sync.GsxGroundEquipmentService>();
        // Manual ground-power connect/disconnect (issue #170): the hail's "connect ground
        // power" falls back to the ProSim GPU when GSX offers none at the stand.
        services.AddSingleton<Sync.IGroundPowerEquipment>(provider => provider.GetRequiredService<Sync.GsxGroundEquipmentService>());
        services.AddStartupModule<Sync.GsxJetwayStairsService>();
        // The one retraction path for the jetway/stairs toggles (issue #225): the beacon
        // sequence, the on-final hook, the stairs-after-departure step AND the crew's
        // "retract jetway" share its per-cycle "retraction sent" latch.
        services.AddSingleton<Sync.IGsxJetwayRetraction>(provider => provider.GetRequiredService<Sync.GsxJetwayStairsService>());
        services.AddStartupModule<Sync.GsxRepositionService>();
        services.AddSingleton<Sync.GsxGateAnchorService>();
        services.AddSingleton<Sync.GsxParkingWakeService>();
        services.AddStartupModule<Sync.GsxGroundPrepCoordinator>();
        services.AddSingleton<Sync.IGsxGroundPrepStatus>(provider => provider.GetRequiredService<Sync.GsxGroundPrepCoordinator>());
        services.AddStartupModule<Sync.ProsimNativeGsxGuard>();
        services.AddStartupModule<Sync.GsxDoorService>();
        // The pushback tick behind its seams (architecture review C1): the ground-actions
        // adapter, the latch storage, the inputs gatherer and the effect applier are the
        // host's own modules. Registered here (2026-10-19, C4): the C1 merge registered the
        // departure pump's modules above but not these, so the sequence host could not be
        // resolved at start-up and the startup-module host would have disabled it.
        services.AddSingleton<Sync.IPushbackGroundActions, Sync.GsxPushbackGroundActions>();
        services.AddSingleton<Sync.PushbackTickLatches>();
        services.AddSingleton<Sync.PushbackTickGatherer>();
        services.AddSingleton<Sync.PushbackTickEffectApplier>();
        services.AddStartupModule<Sync.GsxPushbackSequenceService>();
        services.AddStartupModule<Sync.GsxArrivalService>();
        services.AddStartupModule<Sync.GsxGroundOpsSignalRelay>();
        // De-icing (2026-10-09): the weather/OAT auto-request policy that shapes the
        // departure sequence, and the first read of GSX's own DEICING_STATE LVAR (evidence
        // for the diagnostics page until a flight settles its values).
        services.AddSingleton<Automation.IDeicePushReadinessSource, Automation.DeicePushReadinessSource>();
        services.AddStartupModule<Automation.GsxDeiceRequestService>();
        services.AddStartupModule<Sync.GsxDeiceStateMonitor>();
        // GSX's own flight plan against ours (2026-12-08): a row on the GSX status card, and
        // a warning with gsx.warnOnPlanMismatch. Display only.
        services.AddStartupModule<Sync.GsxPlanCheckMonitor>();
        // The de-icing crew's lifecycle edges onto the Core activity seam (issue #166): the
        // pack-fault hold and the FO's packs/ditching procedure read it from Speech.
        services.AddStartupModule<Sync.GsxDeiceActivityRelay>();
        // GSX SimBrief reload for the VDGS (2026-10-09): once per new OFP behind its option,
        // and on demand through the Core seam (Status button, gsx.reloadSimbrief).
        services.AddStartupModule<Sync.GsxSimbriefReloadService>();
        services.AddSingleton<Core.State.IGsxSimbriefReloadControl>(
            provider => provider.GetRequiredService<Sync.GsxSimbriefReloadService>());
        // The one writer of the companion tracking LVARs (issue #230): owns the MSFS-down
        // queue and the three bulk resets, shared by the resync and the automation's
        // new-plan / end-of-duty clears.
        services.AddSingleton<Sync.CompanionTrackingLvars>();
        // Startup resync (issue #30): tracking LVARs + dataref evidence seed the lifecycle
        // latches after an app restart mid-turnaround; the sequencer holds until assessed.
        services.AddStartupModule<Sync.GsxStartupResyncService>();
        // Cold-and-dark verification (issue #63): once per session, after the resync verdict
        // distinguishes a fresh departure from a turnaround. The Core control seam is how the
        // web button and the voice command trigger an on-demand re-check (issue #92).
        services.AddStartupModule<Sync.AircraftStateCheckService>();
        services.AddSingleton<Core.State.IAircraftStateCheckControl>(
            provider => provider.GetRequiredService<Sync.AircraftStateCheckService>());
        services.AddHostedService<GsxBootstrapService>();

        return services;
    }
}
