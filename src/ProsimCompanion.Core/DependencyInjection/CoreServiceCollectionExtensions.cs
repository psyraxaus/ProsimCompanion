using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Hosting;
using ProsimCompanion.Core.Profiles;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.DependencyInjection;

public static class CoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the domain services shared by every surface: option bindings from
    /// config/settings.json, the settings write path, the state stores, the flight state engine
    /// and the session event log.
    /// </summary>
    public static IServiceCollection AddCoreServices(
        this IServiceCollection services,
        IConfiguration configuration,
        string settingsFilePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFilePath);

        // Every option section registers through AddOptionSection (campaign #84): one call
        // binds the section, applies the binder list-append fix, and records the section in
        // the registry the settings-defaults writer enumerates. The binder-appends-to-defaults
        // archaeology lives on OptionsListBinding.
        services.AddOptionSection<WebUiOptions>(configuration);
        services.AddOptionSection<ProsimOptions>(configuration);
        services.AddOptionSection<GsxOptions>(configuration);
        services.AddOptionSection<AudioOptions>(configuration);
        services.AddOptionSection<SpeechOptions>(configuration);
        services.AddOptionSection<ChecklistOptions>(configuration);
        services.AddOptionSection<SopOptions>(configuration);
        services.AddOptionSection<BriefingOptions>(configuration);
        services.AddOptionSection<McduOptions>(configuration);
        services.AddOptionSection<SayIntentionsOptions>(configuration);
        services.AddOptionSection<CabinOptions>(configuration);
        services.AddOptionSection<GroundCrewOptions>(configuration);
        services.AddOptionSection<AccentOptions>(configuration);
        services.AddOptionSection<CompanyOptions>(configuration);
        services.AddOptionSection<VoicesOptions>(configuration);
        services.AddOptionSection<DayOptions>(configuration);
        services.AddOptionSection<WeatherOptions>(configuration);
        // HTTP command API gate — bound here with every other section (it used to live in
        // App/Program.cs, which is how it escaped the defaults writer's notice pre-#84).
        services.AddOptionSection<CommandApiOptions>(configuration);
        // Read-only telemetry API (issue #94) — serves session/log files to the
        // flight-verification workflow.
        services.AddOptionSection<TelemetryApiOptions>(configuration);
        // vJoy input relay (2026-10-24): remote keys press a vJoy button on the sim PC so
        // ChasePlane view changes can come from a second PC.
        services.AddOptionSection<InputRelayOptions>(configuration);
        // Skalarki hardware link (PANELS page, 2026-10-27): options and the state store live
        // in Core so the settings page and the collector read them with the SDK absent.
        services.AddOptionSection<SkalarkiOptions>(configuration);
        services.AddSingleton<Hardware.Skalarki.SkalarkiStatusStore>();
        // Cockpit switches (2026-10-24): Stream Deck keys press catalogued ProSim switches; the
        // state store lives in Core so the status feed and the page read it with ProSim absent.
        services.AddOptionSection<CockpitSwitchesOptions>(configuration);
        services.AddSingleton<State.CockpitSwitchStateStore>();
        // Display & FOV (2026-10-28): the pilot's screens and the realism blend behind the
        // one-button cameras.cfg rewrite; the maths and the editor are pure Core.
        services.AddOptionSection<DisplayOptions>(configuration);
        services.AddOptionSection<TechLogOptions>(configuration);
        services.AddOptionSection<LogbookOptions>(configuration);
        services.AddOptionSection<DebriefOptions>(configuration);
        services.AddOptionSection<FlightDataOptions>(configuration);
        // Wind limits for the performance pages, the briefings and the FO's wind check
        // (issue #182) — A320 demonstrated values by default, editable per operator.
        services.AddOptionSection<AircraftLimitsOptions>(configuration);
        // The captain's fuel decision and the holding-time advice (issue #183).
        services.AddOptionSection<FuelOptions>(configuration);
        // The diversion workflow switch (issue #184).
        services.AddOptionSection<FlightOptions>(configuration);
        services.AddOptionSection<LoggingOptions>(configuration);
        services.AddOptionSection<AircraftProfilesOptions>(configuration);
        services.AddOptionSection<UpdateCheckOptions>(configuration);
        services.AddOptionSection<PersonaOptions>(configuration);
        // Cruise small talk (issue #195): the FO's unprompted lines in the cruise.
        services.AddOptionSection<SmallTalkOptions>(configuration);
        // Scenario mode (issue #197, ADR-0018): scheduled non-normals through the SDK failure API.
        services.AddOptionSection<ScenarioOptions>(configuration);
        // ECAM abnormals + drills (2026-10-08) — the dialogue's switch and timeouts.
        services.AddOptionSection<AbnormalsOptions>(configuration);
        // Wake-on-LAN targets list (2026-10-08) — supersedes briefing.llmWakeOnLan.
        services.AddOptionSection<WakeTargetsOptions>(configuration);
        services.AddOptionSection<FlightStateOptions>(configuration);
        // Flight Status hero widgets (owner request 2026-09-22): gate monitor thresholds and
        // the weather-card refresh cadence, edited on Display & Flight Data.
        services.AddOptionSection<FlightStatusOptions>(configuration);
        // Support bundle sizing (Logs page, "Export diagnostics").
        services.AddOptionSection<DiagnosticsOptions>(configuration);
        services.AddOptionSection<SteeringOptions>(configuration);
        services.AddOptionSection<NotificationOptions>(configuration);
        // Remote mixer client (VoicemeeterBridge on another PC, 2026-10-10).
        services.AddOptionSection<MixerOptions>(configuration);

        // The running build, resolved once: session headers, the log banner, the telemetry
        // summary, the update banner and the diagnostics bundle all stamp from this one object.
        services.AddSingleton<Diagnostics.IAppBuildInfo>(Diagnostics.AppBuildInfo.Current);
        services.AddSingleton<Diagnostics.DiagnosticsBundleBuilder>();

        // ECAM-style diagnostics pages (ADR-0016): the metric registries feature projects record
        // into, the event ring, the memo source, the store and the 1 Hz snapshot service.
        // Collectors are registered by the feature projects that own the data.
        services.AddSingleton<Diagnostics.Metrics.UptimeTracker>();
        services.AddSingleton<Diagnostics.Metrics.LatencyRegistry>();
        services.AddSingleton<Diagnostics.Metrics.RateRegistry>();
        services.AddSingleton<Diagnostics.ApiClientRegistry>();
        services.AddSingleton<Diagnostics.Ecam.DiagEventLog>();
        services.AddSingleton<Diagnostics.Ecam.DiagnosticsStore>();
        services.AddSingleton<Diagnostics.Ecam.IDiagMemoSource, Diagnostics.Ecam.DiagMemoSource>();
        services.AddHostedService<Diagnostics.Ecam.DiagnosticsSnapshotService>();

        // The object the web UI saves with: each save also refreshes the last good copy (rc.22, EF).
        services.AddSingleton(new JsonSettingsFile(settingsFilePath) { KeepLastGoodCopy = true });
        // The typed settings write path — pages and services write through this, never through
        // hand-written section/key strings.
        services.AddSingleton<SettingsWriter>();
        services.AddSingleton<WeatherStore>();
        services.AddSingleton<MixerStatusStore>();
        // Weather-provider chain — registration order of the array IS the tier order:
        // ActiveSky (file → API, the injected sim weather wins) → ProSim gateway METAR →
        // the SayIntentions store cache (never a network call).
        services.AddSingleton<Weather.ActiveSkyWxProvider>();
        services.AddSingleton<Weather.GatewayWxProvider>();
        services.AddSingleton<Weather.SayIntentionsStoreWxProvider>();
        // ATIS letters heard on the frequency, laid over every observation (2026-12-11).
        services.AddSingleton<Weather.AtisBroadcastStore>();
        services.AddSingleton<Weather.DepartureSurfaceStore>();
        services.AddSingleton<Weather.IWxProvider>(p => new Weather.CompositeWxProvider(
            [
                p.GetRequiredService<Weather.ActiveSkyWxProvider>(),
                p.GetRequiredService<Weather.GatewayWxProvider>(),
                p.GetRequiredService<Weather.SayIntentionsStoreWxProvider>(),
            ],
            p.GetRequiredService<WeatherStore>(),
            p.GetRequiredService<ILogger<Weather.CompositeWxProvider>>(),
            p.GetRequiredService<Weather.AtisBroadcastStore>()));
        // Flight Status hero widgets (2026-09-22): the two weather cards and the gate monitor.
        // Both modules degrade to "no data" without GSX / ProSim / a flight plan.
        services.AddSingleton<Weather.HeroWeatherStore>();
        services.AddStartupModule<Weather.HeroWeatherService>();
        services.AddSingleton<Boarding.GateStatusStore>();
        services.AddStartupModule<Boarding.GateMonitorService>();
        // Leg boundary (ADR-0019 §2, issues #210/#211): the FMS-clear watcher and the
        // three-step Turnaround / Awaiting plan / new-leg machine shown beside the phase — a
        // separate small state, never new FlightPhase values. Other pillars take the "leg
        // began" edge from ILegBoundaryEvents, never from the Preflight edge.
        services.AddSingleton<Aircraft.FmsPlanWatcher>();
        services.AddSingleton<Flight.LegBoundaryStore>();
        services.AddStartupModule<Flight.LegBoundaryService>();
        services.AddSingleton<Flight.ILegBoundaryEvents>(p => p.GetRequiredService<Flight.LegBoundaryService>());
        // The boundary state is the one snapshot part that persists across legs (ADR-0019 §9,
        // issue #220): a restart in a turnaround lands in the same Turnaround / Awaiting plan
        // state; the GSX resync's tracking LVARs are the fallback through ILegBoundaryRecovery.
        services.AddSingleton<Flight.IFlightStatePart>(p => p.GetRequiredService<Flight.LegBoundaryService>());
        services.AddSingleton<Flight.ILegBoundaryRecovery>(p => p.GetRequiredService<Flight.LegBoundaryService>());
        // Radios tile (owner request 2026-10-25): COM1 from the push read model, the
        // SayIntentions assignment from the Speech pillar; the tune is dataref standby-then-swap.
        services.AddSingleton<Radios.RadioStore>();
        services.AddSingleton<Radios.Com1PanelService>();
        services.AddSingleton<Radios.IRadioTuner>(p => p.GetRequiredService<Radios.Com1PanelService>());
        services.AddSingleton(new Hosting.StartupModuleRegistration(
            nameof(Radios.Com1PanelService), p => p.GetRequiredService<Radios.Com1PanelService>()));
        // Fuel log (#154): plan vs actual per navlog fix for the Fuel Log page, and the FO's
        // spoken fuel checks kept for the same page.
        services.AddSingleton<Flight.FuelLogStore>();
        services.AddStartupModule<Flight.FuelLogService>();
        services.AddSingleton<Flight.IFlightStatePart>(p => p.GetRequiredService<Flight.FuelLogService>());
        services.AddSingleton<Flight.FuelCheckLogStore>();
        // "What are we flying over?" (#153): the shipped atlas, read on the first question,
        // and the optional Wikipedia summary source behind it.
        services.AddSingleton<Geo.IPlaceLookup>(_ => new Geo.PlaceLookup(() => Geo.Atlas.Default));
        // The airport-extras hook (2026-12-13): one GET to the user's own service, only when
        // briefing.airportExtrasEnabled is on. Contract: docs/integrations/airport-extras.md.
        services.AddSingleton(p => new Airports.Extras.AirportExtrasClient(
            p.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Airports.Extras.AirportExtrasClient>>()));
        services.AddSingleton<Geo.WikipediaSummaryClient>();
        services.AddSingleton<Geo.IPlaceSummarySource>(p => p.GetRequiredService<Geo.WikipediaSummaryClient>());
        // Wake-on-LAN for every PC the app depends on (2026-10-08): startup packets + the
        // Setup page's "Send now".
        services.AddStartupModule<Network.WakeOnLanStartup>();
        services.AddSingleton<State.IWakeOnLanControl>(p => p.GetRequiredService<Network.WakeOnLanStartup>());
        // Off/on-blocks, takeoff and landing stamps for the Flight Monitor board (2026-09-23).
        services.AddSingleton<Flight.FlightTimesStore>();
        services.AddStartupModule<Flight.FlightTimesTracker>();
        services.AddSingleton<Flight.IFlightStatePart>(p => p.GetRequiredService<Flight.FlightTimesTracker>());
        // Position-based flight progress (issue #145): distance flown / to go, ground-speed
        // ETA and the top-of-descent estimate. Airport coordinates come from the ordered
        // IAirportCoordinateSource tiers — the gateway here, the Navigraph DFD from the
        // Speech pillar when it is composed in; with neither, every figure stays time-based.
        services.AddSingleton<Airports.IAirportCoordinateSource, Airports.GatewayAirportCoordinates>();
        services.AddSingleton<Airports.AirportLocator>();
        // Airport parking knowledge (2026-10-04): the GSX pillar contributes the profile tier
        // (.ini stands + .py names), the Sim pillar the scenery's own TAXI_PARKING list; the
        // catalogue merges them per stand so a typed "W40" resolves by scenery identity.
        services.AddSingleton<Airports.Parking.AirportParkingCatalog>();
        services.AddSingleton<Airports.Parking.IAirportParkingCatalog>(p => p.GetRequiredService<Airports.Parking.AirportParkingCatalog>());
        // Runway geometry tiers (gateway here, DFD from Speech) and the pushback advisor that
        // ranks a stand's push directions against the departure runway (2026-10-04).
        services.AddSingleton<Airports.IRunwayGeometrySource, Airports.GatewayRunwayGeometry>();
        services.AddSingleton<Airports.RunwayLocator>();
        services.AddSingleton<PushbackChoiceStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<PushbackChoiceStore>());
        services.AddStartupModule<Airports.Parking.PushbackSuggestionService>();
        // The taxi network of the origin and the destination (2026-12-13): the Sim pillar
        // reads it from the simulator's facility data. The loader asks for nothing until a
        // registered ITaxiNetworkNeed is true - this commit registers none.
        services.AddSingleton<Airports.Taxi.TaxiNetworkCatalog>();
        services.AddSingleton<Airports.Taxi.ITaxiNetworkCatalog>(p => p.GetRequiredService<Airports.Taxi.TaxiNetworkCatalog>());
        services.AddStartupModule<Airports.Taxi.TaxiNetworkLoader>();
        // SayIntentions' current taxi route for every pillar, and its check against the
        // network - only when the network is already loaded (taxi.route-check).
        services.AddSingleton<Airports.Taxi.TaxiRouteStore>();
        services.AddStartupModule<Airports.Taxi.TaxiRouteChecker>();
        // Arrival-gate suffix question (issue #156, 2026-10-11): GSX's "W36 is 36A or 36B?"
        // asked here by the GSX pillar, answered by the FO dialogue, the OFP page or the
        // Status card.
        services.AddSingleton<GateChoiceStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<GateChoiceStore>());
        // Per-departure de-icing decision (2026-10-09): the GSX policy writes the verdict and
        // the captain's question; the FO dialogue, the Status board and the sequencer read it.
        services.AddSingleton<DeiceRequestStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<DeiceRequestStore>());
        // Turnaround "commence ground services?" question (issue #169): the GSX automation
        // asks, the FO voice dialogue answers.
        services.AddSingleton<TurnaroundStartStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<TurnaroundStartStore>());
        // "Captain, is that the end of our duty day?" (ADR-0019 §8, issue #217): the duty-day
        // service asks once cold and dark with no plan, the FO dialogue answers; and the
        // duty-day-ended seam the snapshot, the departure cycle and the roster subscribe to (#218).
        services.AddSingleton<EndOfDutyOfferStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<EndOfDutyOfferStore>());
        // The set-up warnings (2026-12-19, prosim.warnMissingSetup): the flags the web banner
        // shows and the "Shall I start the duty day?" question. Written by the Speech pillar.
        services.AddSingleton<SetupWarningStore>();
        services.AddSingleton<StartDutyOfferStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<StartDutyOfferStore>());
        services.AddSingleton<Day.DutyDaySignals>();
        services.AddSingleton<Day.AfterDutyQuiet>();
        // The FO's MCDU check (D-I-F-S-R-I-P-P, 2026-11-15): the result for the web card and
        // the "Shall I enter it?" offer the FO dialogue and the open-questions card answer.
        services.AddSingleton<BoxCheckStore>();
        services.AddSingleton<BoxCheckFixStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<BoxCheckFixStore>());
        // "Shall I tune it?" — the FO's offer when COM1 is off the frequency ATC expects
        // (2026-11-16): the wrong-frequency report asks, the FO dialogue or the card answers.
        services.AddSingleton<Radios.Com1TuneOfferStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<Radios.Com1TuneOfferStore>());
        // "Shall I set three four in the MCDU?" - the FO's offer when the runway in use is not
        // the planned one the FMS still has (2026-12-13; speech.runwayChangeOffer, off by default).
        services.AddSingleton<Airports.Taxi.RunwayChangeOfferStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<Airports.Taxi.RunwayChangeOfferStore>());
        // "Any other threats, captain?" after the emergency half of the takeoff briefing
        // (issue #180): the briefing asks, the FO dialogue takes the free-text answer.
        services.AddSingleton<ThreatsQuestionStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<ThreatsQuestionStore>());
        // "Any questions, captain?" after every briefing (issue #201): "no questions" closes
        // with "Briefing complete", a question is answered and the FO asks again.
        services.AddSingleton<BriefingQuestionsStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<BriefingQuestionsStore>());
        // "Change First Officer now — are you sure?" behind the "new first officer" re-draw (issue #194).
        services.AddSingleton<Persona.FoRosterChangeStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<Persona.FoRosterChangeStore>());
        // "Coffee, captain?" — the cruise small-talk offer (issue #195).
        services.AddSingleton<Persona.SmallTalkOfferStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<Persona.SmallTalkOfferStore>());
        // "I'd like to raise it in the tech log — shall I?" after a walkaround finding (issue #196),
        // and whether the FO is in the cockpit to answer at all.
        services.AddSingleton<Crew.WalkaroundRaiseStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<Crew.WalkaroundRaiseStore>());
        services.AddSingleton<FoAvailabilityStore>();
        services.AddSingleton<Crew.WalkaroundFindingBank>();
        // Scenario mode (issue #197): the catalogue, the per-flight plan's state file, the live
        // state for the STATUS page, and the FO's decision question after the ECAM.
        services.AddSingleton<Scenarios.ScenarioCatalogueBank>();
        services.AddSingleton<Scenarios.ScenarioStateFile>();
        // ProSim's live failure list on disk (prosim-failures.json under the data root), for
        // mapping the catalogue offline; the diagnostics bundle carries it.
        services.AddSingleton<Scenarios.ProsimFailureListFile>();
        services.AddSingleton<Scenarios.ScenarioStore>();
        services.AddSingleton<Scenarios.ScenarioDecisionStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<Scenarios.ScenarioDecisionStore>());
        // "Issue a revised final?" after a last-minute change beyond tolerance (issue #181):
        // the loadsheet pipeline asks, the FO dialogue or the card answers.
        services.AddSingleton<LmcRevisionStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<LmcRevisionStore>());
        // The landing runway condition for this flight (issue #182): the Landing page sets it,
        // the wind-limit check, the briefing and the FO read it.
        services.AddSingleton<RunwayConditionStore>();
        // The captain's fuel decision at dispatch and the holding time on each fuel check
        // (issue #183): the Speech pillar asks and computes, the Fuel page and the hero read.
        services.AddSingleton<FuelDecisionStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<FuelDecisionStore>());
        services.AddSingleton<HoldingTimeStore>();
        // "Delay code?" at a late off-blocks (issue #185): the movement service asks, the FO
        // dialogue or the card answers; the IATA list is user-editable.
        services.AddSingleton<DelayCodeStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<DelayCodeStore>());
        services.AddSingleton<Company.DelayCodeCatalog>();
        // The four captain's questions above share one store module (architecture review C2);
        // the ICaptainsQuestionStore registrations feed the FO dialogue, the web card and this
        // one TTL clock — the only thing that settles a question on silence (issue #166).
        services.AddStartupModule<CaptainsQuestionTtlSweeper>();
        // The de-icing activity seam (issue #166): the GSX relay writes the crew's lifecycle
        // stage and the fluid/concentration menu answers; the abnormal monitor, the FO's
        // packs/ditching procedure and the holdover card read them.
        services.AddSingleton<DeiceActivityStore>();
        services.AddSingleton<Flight.FlightProgressStore>();
        services.AddSingleton<Flight.DepartureAirportSource>();
        services.AddSingleton<Flight.IDepartureAirportSource>(p => p.GetRequiredService<Flight.DepartureAirportSource>());
        services.AddStartupModule<Flight.FlightProgressService>();
        // Landing analysis (issue #146): one `touchdown` session event per landing, read
        // back by the debrief and the logbook fold. Passive — it never writes to the aircraft.
        services.AddStartupModule<Flight.TouchdownRecorder>();
        // Turbulence, cabin management and the captain's PA (issue #186): the ride level from
        // the same acceleration dataref, the purser's "secure the cabin?" question and the PA
        // prompt card state. The detector runs only with cabin.turbulenceDetection on.
        services.AddSingleton<Flight.TurbulenceStore>();
        services.AddStartupModule<Flight.TurbulenceMonitor>();
        services.AddSingleton<CabinSecureQuestionStore>();
        services.AddSingleton<ICaptainsQuestionStore>(p => p.GetRequiredService<CabinSecureQuestionStore>());
        services.AddSingleton<PaPromptStore>();
        // The next planned step climb (issue #189): written by the Speech advisor, read by the
        // SayIntentions request filler's {stepLevel} token.
        services.AddSingleton<StepClimbStore>();
        // Outbound event notifications (issue #151): one bounded queue + one background
        // sender; the signal source only ever writes to the queue, so no raiser waits.
        services.AddSingleton<Notifications.NotificationDispatcher>();
        services.AddStartupModule<Notifications.NotificationSignalSource>();
        services.AddSingleton<Flight.IFlightStatePart>(p => p.GetRequiredService<Notifications.NotificationSignalSource>());
        services.AddSingleton<ConnectionStatusStore>();
        // One definition of "boarding started" for the gate monitor and the walkaround (review 2026-11-05); the GSX lifecycle tracker writes it.
        services.AddSingleton<BoardingEvidenceStore>();
        // The ProSim setup check (2026-10-06): written by the ProSim pillar after each read of
        // the IOS options, read by the Setup page card and the Getting Started card.
        services.AddSingleton<ProsimSetupStore>();
        services.AddSingleton<SwitchCatalogStore>();
        // Written by the Sim pillar's session monitor; read by session-gated automation and
        // the web UI. Stays at Empty (phase Unknown = hold) when the Sim pillar is absent.
        services.AddSingleton<SimSessionStore>();
        services.AddSingleton<GsxDiagnosticsStore>();
        services.AddSingleton<AudioStatusStore>();
        services.AddSingleton<SpeechStatusStore>();
        services.AddSingleton<VoiceSignalStore>();
        services.AddSingleton<Diagnostics.Metrics.VoiceTurnTracker>();
        // Utterances nothing acted on (issue #112) — written by the Speech pillar's router,
        // read by the Voice page's "Heard but not understood" section.
        services.AddSingleton<UnmatchedUtteranceStore>();
        // LLM endpoint health (issue #66) — written by the speech pillar's LLM client and
        // re-probe; read by the web banner and the FO's one-shot offline advisory.
        services.AddSingleton<LlmHealthStore>();
        // User-content parse failures (issue #74) — written by the checklist/abnormal/command/
        // phrase/ATC-request loaders; read by the web warning banner.
        services.AddSingleton<ConfigProblemStore>();
        // What the web host actually listens on (ADR-0013) — set by the host after Start.
        services.AddSingleton<WebListenerStatus>();
        services.AddSingleton<ArrivalMinimaStore>();
        services.AddSingleton<Aircraft.Ofp.OfpStore>();
        // The diversion for this flight (issue #184): overlays the OFP store's destination so
        // every consumer follows the aircraft through the one Changed edge.
        services.AddSingleton<DiversionStore>();
        // ofp.loaded session event (issue #164): the planned route on record whether or not a
        // briefing is ever spoken — the extractor's fallback for logbook/debrief/duty-day legs.
        services.AddHostedService<Aircraft.Ofp.OfpEventRecorder>();
        services.AddSingleton<LoadsheetStore>();
        // The last takeoff performance result (issue #148): the Takeoff page writes it, the
        // gross-error check reads it.
        services.AddSingleton<TakeoffPerfStore>();
        services.AddSingleton<GroundOpsSignals>();
        // The crew's block-fuel confirmation (2026-09-19 SOP seam): written by the GSX
        // service control, read by the departure hold rule and the INIT / Flight Status pages.
        services.AddSingleton<FuelConfirmationStore>();
        services.AddSingleton<RefuelShortfallStore>();
        // rc.21, DH: a boarding GSX reports complete with nobody on board is not counted as done.
        services.AddSingleton<BoardingShortfallStore>();
        services.AddSingleton<GsxServiceSkipStore>();
        services.AddSingleton<GsxServiceSkipControl>();
        services.AddSingleton<GsxResyncState>();
        // The departure cycle (CONTEXT.md): shared owner of started/complete/turnaround/prep
        // flags so the GSX automation and the prep coordinator never reference each other
        // (campaign #78).
        services.AddSingleton<DepartureCycleState>();
        services.AddSingleton<DisplayUnitService>();
        // Spoken text (CONTEXT.md, campaign #81): pronunciation decided once — friendly
        // airport names come from the optional DFD-backed resolver when the Speech pillar
        // registered one, NATO-spelled codes otherwise.
        services.AddSingleton<Speech.ISpokenText>(provider =>
            new Speech.SpokenText(provider.GetService<Airports.IAirportNames>(), provider.GetService<Speech.IFixNames>()));
        // Airline radio callsigns for spoken flight numbers (2026-11-14), loaded on first use.
        services.AddSingleton<Speech.AirlineCallsigns>();
        // Per-profile GSX settings (Prosim2GSX model): the active profile's stored block is
        // written over the live gsx section on activation.
        services.AddHostedService<Profiles.ProfileGsxApplier>();
        // The write half: the GSX Settings page mirrors the saved gsx section back into the
        // active profile's stored block after every save.
        services.AddSingleton<Profiles.ProfileGsxMirror>();
        services.AddSingleton<Checklists.ChecklistService>();
        // The files that failed to parse, for the First Officer's spoken notice (2026-12-12).
        services.AddSingleton<Checklists.IChecklistFileProblems>(provider => provider.GetRequiredService<Checklists.ChecklistService>());
        services.AddSingleton<Deice.DeiceHoldoverService>();
        services.AddSingleton<Aircraft.PassengerManifestService>();

        services.AddSingleton(provider => new JsonlEventLog(
            UserDataPaths.Sessions,
            provider.GetRequiredService<ILogger<JsonlEventLog>>()));

        // Company day mode: persisted state, live view store and the summary composer (the
        // day service itself lives in the Speech project — it speaks).
        services.AddSingleton<Day.DayStateFile>();
        services.AddSingleton<Day.DayStatusStore>();
        // The FO roster (issue #194): the pool from fo-roster.json in the user config tree, the
        // persisted draw beside daystate.json. The Speech pillar decides when to draw.
        services.AddSingleton<Persona.FoRosterStateFile>();
        services.AddSingleton<Persona.FoRosterService>();
        services.AddSingleton<Persona.IFoRosterService>(p => p.GetRequiredService<Persona.FoRosterService>());
        services.AddSingleton<Day.IDaySummaryComposer, Day.DaySummaryComposer>();

        // Post-flight bookkeeping pillar: tech log & MEL, pilot logbook, session finalizer.
        // Finalization steps run in explicit Order (debrief 10 → logbook 20 → techlog 30),
        // so registration order here does not matter.
        services.AddSingleton<TechLog.TechLogService>();
        services.AddSingleton<TechLog.ITechLogService>(p => p.GetRequiredService<TechLog.TechLogService>());
        services.AddSingleton<Debrief.IDebriefFactExtractor, Debrief.DebriefFactExtractor>();
        services.AddSingleton<Logbook.LogbookService>();
        services.AddSingleton<Logbook.ILogbookService>(p => p.GetRequiredService<Logbook.LogbookService>());
        services.AddSingleton<Sessions.ISessionFinalizationStep>(p => p.GetRequiredService<Logbook.LogbookService>());
        services.AddSingleton<Sessions.ISessionFinalizationStep>(p => p.GetRequiredService<TechLog.TechLogService>());
        services.AddSingleton<Sessions.SessionFinalizer>();
        services.AddHostedService<Hosting.PostFlightBootstrapService>();

        // Flight state across an app restart (issue #167): the OFP, minima and departure-cycle
        // parts are adapters over their stores; the trackers above register themselves. The
        // service goes LAST among the Core modules so every part (the Speech pillar adds the
        // chrono and cabin latches) exists when it starts; it waits for ProSim's aircraft
        // title and EFB flag before restoring, so startup order never races the evidence.
        services.AddSingleton<Flight.FlightStateSnapshotStore>();
        services.AddSingleton<Flight.IFlightStatePart, Flight.OfpSnapshotPart>();
        services.AddSingleton<Flight.IFlightStatePart, Flight.ArrivalMinimaSnapshotPart>();
        services.AddSingleton<Flight.IFlightStatePart, Flight.DepartureCycleSnapshotPart>();
        services.AddSingleton<Flight.IFlightStatePart, Flight.DeiceVerdictSnapshotPart>();
        services.AddStartupModule<Flight.FlightStateSnapshotService>();

        // IFlightDataSource and IProsimDataRefs come from the Prosim project's registrations.
        services.AddSingleton<FlightStateEngine>();
        services.AddSingleton<IFlightPhaseSource>(p => p.GetRequiredService<FlightStateEngine>());
        services.AddSingleton<IFlightPhaseControl>(p => p.GetRequiredService<FlightStateEngine>());
        // The committed ground facts (beacon, engines off, park brake, external power, parked)
        // the ground-ops consumers read instead of raw datarefs — same engine, same clock.
        services.AddSingleton<IGroundFactsSource>(p => p.GetRequiredService<FlightStateEngine>());
        // Per-second flight-sample recorder: makes every flight replayable through the phase
        // rule table (FlightReplay) — the regression harness for phase fixes.
        services.AddHostedService<FlightSampleRecorder>();
        // Diagnostics telemetry (rc.19): who changed a door, and the frozen-sim suspicion.
        services.AddSingleton<Aircraft.DoorWriteLedger>();
        services.AddSingleton<Commands.ICameraToolWatch, Commands.ChasePlaneWatch>();
        services.AddSingleton<Commands.ViewPressProbe>();
        services.AddHostedService<FlightDiagnosticsWatch>();
        // Nose-wheel steering samples (rc.20, CL; diagnostics.recordSteeringSamples, off by
        // default). Read-only: it has no write path to MSFS or ProSim.
        services.AddHostedService<Diagnostics.SteeringProbeService>();
        // The steering lab, stage 1 (rc.21, DD; diagnostics.steeringLab, off by default): the
        // one writer of aircraft.fbw.ground.rudderSensitivity. It restores the original value
        // on each of its stop paths; the tug watch keeps its writes out of a pushback or tow.
        services.AddSingleton<Diagnostics.GroundTugWatch>();
        services.AddSingleton<Diagnostics.SteeringLabStateFile>();
        services.AddSingleton<Diagnostics.SteeringLabService>();
        services.AddSingleton<Diagnostics.ISteeringLabControl>(p => p.GetRequiredService<Diagnostics.SteeringLabService>());
        services.AddHostedService(p => p.GetRequiredService<Diagnostics.SteeringLabService>());
        // The MSFS steering cap (rc.21, DE; rc.22, EC: steering.msfsNosewheelSteering, Off by
        // default; "Remove above 130 kt" or "Follow ProSim's nose wheel"): the one writer of
        // NOSEWHEEL MAX STEERING ANGLE. It writes the value of the session start back below
        // 120 kt (35 kt in follow mode) and on each stop path, and stops when another
        // program writes the SimVar. Follow mode reads ProSim's nose-wheel angle; it writes
        // nothing to ProSim.
        services.AddSingleton<Steering.SteeringCapStateFile>();
        services.AddSingleton<Steering.SteeringCapService>();
        services.AddSingleton<Steering.ISteeringCapStatus>(p => p.GetRequiredService<Steering.SteeringCapService>());
        services.AddSingleton<Steering.ISteeringCapControl>(p => p.GetRequiredService<Steering.SteeringCapService>());
        services.AddHostedService(p => p.GetRequiredService<Steering.SteeringCapService>());
        // The live tile of the Steering page (rc.21, DF): read only, subscribed while a page is open.
        services.AddSingleton<Steering.ISteeringLiveFeed, Steering.SteeringLiveFeed>();
        // The simulated clock as a value (issue #95): loadsheet timestamps and STD triggers
        // follow the sim's day, falling back to real UTC when the sim clock is not live.
        services.AddSingleton<Aircraft.SimClock>();
        services.AddSingleton<Aircraft.ISimClock>(p => p.GetRequiredService<Aircraft.SimClock>());
        // Local time of day at the aircraft (MSFS LOCAL TIME) for the FO's greeting (2026-10-25).
        services.AddSingleton<Aircraft.SimLocalTime>();
        services.AddSingleton<Aircraft.ISimLocalTime>(p => p.GetRequiredService<Aircraft.SimLocalTime>());
        // Arrival-gate workflow: Confirm queues, cruise auto-fires to GSX + SayIntentions
        // ATC, Send Now fires immediately. Both targets come from other pillars (Gsx and
        // Speech) and resolve as optional so a composition without them still starts.
        // The queue survives an app restart in flight (2026-09-20: two restarts in the
        // descent lost the confirmed gate) — the core bootstrap restores it at startup.
        services.AddSingleton<Gate.ArrivalGateStateFile>();
        services.AddSingleton(p => new Gate.ArrivalGateCoordinator(
            p.GetRequiredService<IFlightPhaseSource>(),
            p.GetRequiredService<Aircraft.Ofp.OfpStore>(),
            p.GetService<IGsxGateControl>(),
            p.GetService<Gate.ISayIntentionsGateAssign>(),
            p.GetRequiredService<ILogger<Gate.ArrivalGateCoordinator>>(),
            p.GetRequiredService<Gate.ArrivalGateStateFile>(),
            p.GetService<Airports.Parking.IAirportParkingCatalog>(),
            p.GetRequiredService<EventLog.JsonlEventLog>(),
            p.GetService<GateChoiceStore>(),
            () => p.GetService<Microsoft.Extensions.Options.IOptionsMonitor<Configuration.GsxOptions>>()?.CurrentValue.AskPilotOnAmbiguousGate ?? false));
        services.AddSingleton<AircraftProfileService>();
        services.AddHostedService<CoreBootstrapService>();

        // Update-available banner: GitHub releases check, silent offline, never blocks startup.
        services.AddSingleton<UpdateStore>();
        services.AddHostedService<Updates.UpdateCheckService>();

        return services;
    }
}
