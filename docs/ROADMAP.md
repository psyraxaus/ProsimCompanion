# ProsimCompanion Roadmap

Consolidates Prosim2GSX + ProsimInterface + Prosim2FO into one application. Phases are ordered so that
every phase ends with a usable, shippable application. Feature parity checklists live in
[feature-inventory.md](feature-inventory.md); tick items off there as they are ported.

## Phase 0 — Foundation (scaffold) ✅

- [x] Solution layout (`src/`, `tests/`, `docs/`), central package management, `.editorconfig`
- [x] WPF shell hosting Kestrel + Blazor (interactive server), single DI container
- [x] Settings service (`config/settings.json`, per-feature options, safe defaults)
- [x] Serilog via `Microsoft.Extensions.Logging`, logs to `%LOCALAPPDATA%\ProsimCompanion\logs`
- [x] Planning docs, ADRs, integration knowledge base
- [x] git repository

## Phase 1 — Core infrastructure

The plumbing every pillar depends on. Exit criteria: app connects to ProSim and MSFS, shows live
aircraft state in the browser, and survives any of them being absent or restarting.

- [x] **ProSim SDK access** (`ProsimCompanion.Prosim`) — verified live against ProSim 2026-08-01
  - [x] SDK loading: typed compile-time reference (`Private=false`), runtime load from the
        **user-configured** path (installer/web Settings; no assumed install location), assembly
        resolver + `SetDllDirectory`, optional API key. Targets the current SDK only — the old
        dual legacy/beta reflection probing is deliberately dropped.
  - [x] Push subscription read model (register-once cached DataRefs, tiered 100/250/500/2000 ms,
        shared registrations at the fastest requested tier)
  - [x] Reconnect: SDK self-retrying async connect + single re-armed Connect after an established
        connection drops; registrations replayed on reconnect; stale-flagging on disconnect
  - [x] Write path with code-level allow-list (`ProsimWriteGate`); serialized momentary-press channel
  - [x] Dataref catalog — `ProsimDataRefNames` (717 wire identifiers ported verbatim from
        `ProsimConstants`, set-diff verified; `Prosim_A322_Dataref.csv` at repo root as full reference (renamed 2026-08-14; the B738/B38M catalogs beside it are the Boeing gap-analysis inputs, unused at runtime))
- [x] **ProSim EFB gateway client** (GraphQL dataref read/write with exact predecessor wire
      format, cancelBoarding, vspeeds/ldr calc, runways, METAR with 204-no-retry, failures)
- [x] **SimConnect layer** (`ProsimCompanion.Sim`) — clean-room: headless event-handle pump,
      retry loop, SimVar read model behind `ISimVars`, self-degrading when MSFS absent.
      **LVAR transport deliberately deferred to the start of Phase 2** (investigate how
      CFIT.SimConnectLib reads LVARs without MobiFlight before choosing; gsx.md §5)
- [x] **Flight phase engine** — Prosim2FO's 14-phase model plus the `Departure` phase added
      2026-09-20 ([ADR-0012](decisions/ADR-0012-departure-phase.md), 15 members in
      `FlightPhase` incl. `Unknown`), pure `FlightPhaseEvaluator` + debounced
      `FlightStateEngine`, `FlightDataSnapshot` seam with live ProSim source; verified live
      2026-08-01. Rule table + replay discipline per
      [ADR-0008](decisions/ADR-0008-phase-rule-table-and-replay.md) (2026-08): every
      phase-engine fix ships with a replayed `flight-sample` recording
- [x] **State stores** — 29 `*Store` classes in `Core/State` (connection, OFP, loadsheet,
      flight progress/times, fuel log, gate, hero weather, GSX diagnostics, logbook, tech log,
      setup check, update, …); each arrived with its feature
- [x] **JSONL event log** — structured session record (sessions/, retain 20, non-blocking
      writer). Replay harness delivered: `FlightSampleRecorder` writes `flight-sample` events,
      `FlightReplay` drives the evaluator from a recording; four recordings under
      `tests/ProsimCompanion.Core.Tests/Flight/Recordings` (ADR-0008)
- [x] **Web shell** — layout/nav, connection status page (live data, phase, profile), settings
      page, LAN access with auto-generated bearer token (loopback always exempt; cookie after
      QR/link onboarding; verified 401/token/cookie paths live), QR onboarding + web-server
      settings card in the WPF shell (lockout prevention)
- [x] **Aircraft profiles** — model/matcher/persistence done; per-profile feature settings arrive
      with the pillars. Detection (broken in the predecessors) largely verified live 2026-08-01:
      the loaded livery/title was picked up correctly with MSFS running (`simulator.aircraft.title`
      only populates while the sim is up). `ActiveProfile` is consumed: `ProfileGsxApplier`
      applies the per-profile `gsx` section and `ProfileGsxMirror` saves it back (/settings/
      profiles). Re-match on aircraft change remains a live check, not a code gap

## Phase 2 — GSX ground automation (first feature pillar)

Port of the Prosim2GSX pillar onto the new foundation. Primary references:
`docs/integrations/gsx.md` and **`docs/integrations/gsx-remote-api.md`** (full wire spec,
extracted 2026-08-01, incl. the locked decisions carried verbatim).

> **Round-8 smoke test: provisionally passed** (owner-run quick session ~2026-08-03, reported
> working; logs not yet reviewed). The "Unverified live" markers below are downgraded to
> *provisionally verified* — if issues surface in later sessions they are diagnosed from the
> decision log / CMTrace logs as usual. Deboarding counter semantics (double-logged) remain
> unconfirmed until a log review.

- [x] LVAR transport decision — native SimConnect on both sims, no WASM (gsx.md §5); LVAR
      write path + write gate in `ProsimCompanion.Sim`
- [x] Couatl Remote API v2 WebSocket client (hello/capabilities, subscribe, state mirror,
      coarse patches, engine events, readiness model, wire-trace every frame)
- [x] Service lifecycle tracker (once-per-cycle events, return-to-available rule, reconcile)
- [x] Menu intent framework (safe-fail pipeline, TOCTOU re-resolve, disabled guards) +
      rising-edge question dispatcher
- [x] Question/answer catalogue (FollowMe, crew, pushback confirm, de-ice offer + fluid
      selection, operator preference matching with [GSX choice] fallback) — every answer and
      every "left for user" decision-logged
- [x] Gate selection (arm/dispatch, single-retry ladder, SetGate readback confirmation) +
      manual arm/cancel from the /gsx page
- [x] Automation coordinator: phase mapping from the flight state engine, one-at-a-time
      departure sequencing with OFP gating, auto/manual start, autoSelectOperator per gate
      session, arrival-gate arming at flight, turnaround cycle reset
- [x] First-flight diagnostics: /gsx page (readiness, services wire-vs-mapped, menu, commands,
      decision log, gate control), unknown-key/unknown-state telemetry, command summaries —
      verified across five live sim sessions 2026-08-02; every issue found was diagnosable
      from the logs alone
- [x] Prosim2GSX-style departure status board (per-service lifecycle stage + hold/skip reason)
      on /gsx and the Home page
- [x] Timing-critical LVAR reads: fuel hose, live boarding counter
      (`NUMPASSENGERS_BOARDING_TOTAL` vs planned — live-verified), jetway-absent truth
      (`FSDT_GSX_JETWAY=2`, mirror lies). Pushback LVARs (`PushbackStatus`,
      `VehiclePushbackState`, `FSDT_GSX_BYPASS_PIN`) are consumed by the pushback sequencer;
      `FSDT_GSX_DEICING_TYPE` by the ground-ops relay. `FSDT_GSX_DEICING_STATE` is not read
      (see Open items)
- [x] Ground-prep coordinator: deterministic reposition → settle → GPU/chocks → jetway/stairs
      before any departure service (owner-specified order, live-verified)
- [x] Departure services — Prosim2GSX ordering system (`gsx.departureServices`, replacing the
      round-1 order/concurrent/boardingAfter keys via settings migration v2): ordered steps
      with per-service activation (Skip / Manual / AfterCalled / AfterRequested / AfterActive /
      AfterPrevCompleted / AfterAllCompleted) and leg constraints (always / first-leg-only /
      turnaround-only), cursor semantics, once-per-cycle re-trigger guard, reorderable editor
      on /settings. **Unverified live — round-8 smoke test evaluates**
- [x] Trigger dispatch discipline: one `service.trigger` in flight at a time, confirmed against
      the mirror before the next goes out, ~10 s timeout + retry, truthful "Called" on the
      status board (round-7 smoke-test fix: GSX silently dropped 4 of 5 simultaneous triggers
      and the board wedged on "Called"). **Unverified live**
- [x] INT/RAD force-next (the predecessor's smart button, `S_ASP(2)_INTRAD` = 0 during the
      departure phase) + "Call next service now" button on /gsx: calls the current step ahead
      of its activation rule, including Manual entries; never bypasses the OFP gate.
      **Unverified live**
- [x] Smart button configurable (2026-10-17): `gsx.smartButtonEnabled` (off for a panel or audio
      bridge that keys the interphone mic on INT), `gsx.smartButtonDataRef` + `gsx.smartButtonTriggerValue`
      bind it to any other ProSim switch; live re-subscribe on save, pure `SmartButtonRule`.
      **Unverified live**
- [x] OFP gating of departure services: NO service is called until the pilot imports the OFP in
      the ProSim EFB or loads the MCDU plan (which auto-triggers the SimBrief import with the
      predecessor's valid-ICAO detection) — live-verified 2026-08-02
- [x] SimBrief OFP import (pulled forward from Phase 3 — it is the aircraft-loading enabler):
      fetch by `efb.simbrief.id`, lbs→kg, pax clamp, booked seat map + passengerStatistics +
      planned fuel (rounded up to 100 kg fuel-order increments) + cargo written via gateway
- [x] Refuel sync — hose-gated fuel stepping toward the latched EFB target with pause/resume,
      defuel guard, completion snap; target latched once per cycle because ProSim rewrites
      `aircraft.refuel.fuelTarget` mid-refuel (live-verified). FOB save/restore per
      registration still to come
- [x] Boarding sync — seat-map progressive boarding (the predecessors' proven mechanism; zone
      `amount` datarefs are read-only): booked map from the EFB manifest or synthesized
      capacity-proportional + randomized within zones, boarded seats written to
      `aircraft.passengers.seatOccupation.string`, cargo split by hold capacity, boarding
      status flag. Deboarding writes too (`GsxBoardingSync.StartDeboarding` empties seats
      front-first as `DEBOARDING_TOTAL` rises, cargo drained by unload %, `gsx.deboardingSync`
      switch); no-show randomization delivered (see the pax-target item below)
- [x] GPU/chocks/PCA placement at preparation + removal on the beacon edge (chocks interlocked
      on park brake); ProSim native efb.gsx.* auto-flags disabled per connection (the gateway
      answered 200 — but on ProSim 1.75.1 the names do not exist and the write verdict was
      `false`; superseded 2026-10-06 by the ProSim Setup Check over `system.config.*`)
- [x] Jetway/stairs handling: LVAR-truth selection (jetway=2 ⇒ stairs), 20 s verification with
      one fallback, pre-existing-connection detection
- [x] Door automation + GSX door-message suppression: cargo doors follow boarding/deboarding
      and the per-hold loader-finished LVARs (crew-realism close delay), catering doors follow
      GSX's service toggles, entry doors open when stairs dock (L1 only at jetway-less stands),
      `DISABLE_DOORS_MSG` re-asserted across Couatl restarts — ProSim door state authoritative
      throughout. **Unverified live — first bulk test evaluates**
- [x] Beacon-orchestrated pushback sequence (pure `PushbackSequencer` + shell): beacon on →
      wait APU → close doors → retract jetway/stairs → clear ground equipment → call pushback,
      randomized crew delays, beacon-off pause, tug/bypass-pin LVAR progress decision-logged.
      **Unverified live**
- [x] Arrival: stable-parked detection (on ground, engines off, brake set, beacon off,
      stationary, held N s) → FOB saved per aircraft, GSX pax counter re-armed with the boarded
      count, Deboarding auto-called; deboarding sync empties seats front-first from
      `DEBOARDING_TOTAL` and drains cargo by unload %. **Unverified live — counters
      double-logged for semantics confirmation**
- [x] FOB save/restore per aircraft title (`gsx.fuelFobSaved` in settings.json; restore at
      preparation before any plan exists, predecessor guard)
- [x] GSX pax-target arming (`NUMPASSENGERS` ← booked manifest before services) + optional
      crew-question LVAR suppression + opt-in pax no-show/extra randomization with bag-weight
      cargo adjustment (`gsx.randomizePaxNoShows`)
- [x] Company-hub service constraints (`GsxServiceConstraint.CompanyHub` / `NonCompanyHub`
      against `gsx.companyHubs`) + per-step `minimumFlightMinutes` against the OFP enroute
      time (`DepartureSequencer`; "Company Hubs" section + per-row input on /settings/gsx)
- [x] Auto engine-start confirmation (#106): at pushback vehicle state 12 the sequencer answers
      "Confirm good engine start" once an engine runs and the park brake is set. No switch —
      see Open items
- [x] De-icing auto-request policy (2026-10-09, rc.23): pure `DeiceRequestPolicy` over the
      ProSim OAT + the origin METAR (precipitation / freezing fog / dew-point spread),
      `gsx.deice.autoRequest` off / ask / auto, the FO's question via `CaptainsQuestionDialogue` + `DeiceQuestionPhrases`,
      the de-ice step lifted to the end of the departure list; `L:FSDT_GSX_DEICING_STATE`
      read (`GsxDeiceStateMonitor`) and shown on /gsx — values unproven, holdover still arms
      from the completed edge. Walkaround skip, GSX restart on taxi-in and headless mode
      were dropped 2026-10-08 (see Open items)

## Phase 2.5 — Web UI foundation (pulled forward from Phase 7)

> **2026-09-20 — superseded look.** The Prosim2GSX design language below was replaced by the
> Superdesign "KLM navy instrument panel" restyle ([ADR-0011](decisions/ADR-0011-superdesign-restyle.md)):
> icon sidebar, glass cards, bundled fonts/icons, 13 themes. The mechanics (Blazor, theme JSON
> schema, `ThemeCssBuilder` derivation) are unchanged; only the visual language and the built-in
> theme set moved on.

Recreates the Prosim2GSX web EFB design language in Blazor before Phase 3 adds more pages, so
migrating Prosim2GSX users land in a familiar UI and every later page is built into the final
frame instead of retrofitted. Reference inventory: the Prosim2GSX `Prosim2GSX.Web` React app
(design tokens in `src/styles/theme.css`, derivation rules in `src/theme/applyTheme.ts`).

- [x] Design-token stylesheet (`wwwroot/css/app.css` in the Web RCL, copied to the App output —
      no static-web-assets pipeline in a WinExe host) with the Prosim2GSX token set and the
      default navy EFB palette
- [x] Airline JSON themes (Dark/Light/Delta/Finnair/Lufthansa/Qantas + `config/themes/*.json`
      user themes), C# port of the `applyTheme` derivation rules (input/button surface shifts,
      alpha borders, `--text-on-dark` split), live theme switch from settings — Qantas
      light-theme derivation verified against a running instance 2026-08-02
- [x] Component library: Section card, Bool/Number/Text/Select field rows, buttons, status
      pills, indicator dots, DirtyBar (save/discard), split-flap display (client-side JS custom
      element — nothing animates over the circuit), section left-rail nav
- [x] Layout: Prosim2GSX-style header (wordmark + WEB badge, split-flap FLT NO/UTC/DATE,
      connection dot) + horizontal top tab bar replacing the sidebar; responsive breakpoints
      (540/720 px); styled circuit-reconnect overlay; favicon. NOTE: no catch-all 404 page on
      purpose — a Blazor catch-all route match makes endpoint-aware `UseStaticFiles` skip every
      static file (blazor.web.js served as HTML)
- [x] Flight Status dashboard (phase card with 7-block progress bar, connection/GSX dot cards,
      per-service pills, live log box) replacing the placeholder Home page
- [x] GSX Settings page: left-rail sections in the Prosim2GSX arrangement, full `GsxOptions`
      coverage (every implemented property — ends hand-editing settings.json), draft/baseline
      dirty tracking with DirtyBar
- [x] App Settings page (ProSim connection/SDK, web server, theme picker, logging)
- [x] Restyle /gsx diagnostics + /logs with the shared components
- [x] `GsxDiagnosticsStore.Changed` event — retired the GSX polling timers (Logs still polls:
      the log buffer deliberately has no per-event fan-out)

## Phase 3 — Flight data & EFB

- [x] SimBrief OFP fetch (MCDU-triggered; identity from `efb.simbrief.id`) — delivered early in
      Phase 2. Typed OFP model (`OfpData`/`OfpStore`), fetch retry, polymorphic-alternate parse
      and the manual force-fetch button added with the loadsheet pipeline (the original
      /flight page is now /ofp + /loadsheet; the Settings-UX pass of 2026-09-19 split it)
- [x] In-house W&B/loadsheet pipeline (bit-exact ProSim formulas per
      `docs/integrations/prosim.md` §4): prelim on GSX refuel-active (via `GroundOpsSignals`),
      final after boarding-complete + 90–150 s dispatcher delay, EDNO increments/inheritance,
      REVISIONS/COMPLIANCE title with `//` flags, CG plausibility gate, JSON envelope to
      `efb.{prelim|final}Loadsheet` (3 s settle) then ACARS uplink to slots 01/02, cycle reset
      on turnaround, manual generate/resend on /loadsheet. Verified live across the
      2026-08/09 flights
- [x] FMS INIT B sync (`aircraft.fms.init.{zfw,zfwcg,block}`, tonnes conversion, source
      resolution final→prelim→live, optional auto-sync on final) — /loadsheet button. Block
      fuel now comes from the same loadsheet as the ZFW (0.6.0-rc.9 fix)
- [x] EFB INIT page (/init): per-field overrides with the predecessor's exact writable set
      (zfwKg → fms.init.zfw in tonnes, fuelRampKg → fms.init.block rounded-up/tonnes, cargoKg →
      efb.plannedCargoKg, passengerCount → re-synthesized booked seat map + statistics), set
      writes immediately, clear restores the OFP figure, overrides reset on new OFP/turnaround;
      display-only OFP reference card. **Unverified live**
- [x] Live W&B page (/wnb): live weights/CG/zones/cargo + loadsheet echo, SVG CG envelope
      (indicative A320-family outline; ZFW/GW points with fuel-travel connector, out-of-envelope
      status colour), per-tank fuel bars (5 tanks, granular `aircraft.systems.fuel.*` refs),
      collapsible passenger manifest. **Unverified live**
- [x] Takeoff/landing performance (/performance/takeoff, /performance/landing): gateway
      `/efb/calculate/*` with the predecessor's
      exact wire scales (TOW tens-of-kg, MAC ×10, Break* misspellings, LdgW tonnes, 3600 m TORA
      cap, VRB→reciprocal on landing), runway+intersection pick, METAR autofill, LDR/LDR+15%/LDA
      margin with displaced threshold, FMS PERF TO uplink (flaps/flex/V-speeds/THS sign/shift
      rounded to 100 in the cockpit's display unit). **Unverified live**
- [x] Interactive ECAM-style checklists (/checklists): Prosim2FO-compatible JSON (the 16 shipped
      checklists carried over verbatim to config/checklists, hot-reload on save), exact
      condition-evaluator semantics (epsilon equals, inclusive between, and/or trees,
      fail-closed), NEW visual semantics — strict in-order gating with auto-complete cascade,
      retreat (a regressed condition reopens its line until the checklist completes), freeze
      (per-item `freeze: true`, manual lines always, completed checklists wholesale).
      **Unverified live**
- [x] Deice holdover-time card (Flight Data page): predecessor HOT matrix verbatim (sim-immersion
      figures, not certified), armed by the GSX deice-complete edge with fluid type from
      `FSDT_GSX_DEICING_TYPE` + configured concentration, crew-entered precip/OAT, live
      countdown, expiry alarm. Passenger manifest generator (W&B page): predecessor name pools,
      deterministic per booked map. **Unverified live**

## Phase 4 — Audio control

> **Static verification passed 2026-08-06** (full code review against the claims below; build
> clean, all tests green). Three review finds fixed the same day: the ProSim native-audio
> guard's datarefs were missing from the write allow-list (the guard was dead on arrival —
> now allow-listed + regression-tested), a knob-write racing restore-on-release could leave an
> app at cockpit volume after a backend switch (now serialized behind a COM-write gate), and
> knob events could stall the shared SDK push thread behind device rescans (now lock-free via
> a route snapshot). Live verification remains for the weekend run.

- [x] ACP knob/latch → Windows per-app volume (CoreAudio via NAudio.Wasapi) with per-ACP power
      gating: shared `AcpChannelFeed` (knob analogs 0–1024 + REC latches @ 250 ms), the full
      three-bus + audio-switching gate applied to BOTH backends (the predecessor gated CoreAudio
      on DC ESS at startup only), events suppressed while unpowered with re-emit on power
      restore, per-mapping coalesced writes (latest-value-wins), session volume save/restore,
      process-handle hygiene, /audio status + /settings/audio pages. **Unverified live**
- [x] VoiceMeeter backend: runtime-loaded VoicemeeterRemote64.dll (NativeLibrary +
      GetDelegateForFunctionPointer, user-configured path), idempotent login, strips/buses with
      −60…+12 dB mapping, live backend switch (suspend-not-logout; neutral 0 dB reset runs
      BEFORE unbind — fixing the predecessor's dead-code ordering), mapping validation
      (duplicate channel per ACP / duplicate target across ACPs) with Captain-only session
      fallback that never modifies the config. **Unverified live**
- [x] Device blacklist (device-name-prefix match), elevated-process detection (MainModule probe;
      flagged on /audio with run-as-admin guidance), ProSim native audio guard
      (aircraft.communication.windows.* cleared once per connection; PA deliberately untouched,
      predecessor parity). **Unverified live**
- [x] Loudspeaker dial (2026-10-05, 0.6.0-rc.19): `system.analog.A_MIP_LOUDSPEAKER_CAPT/_FO`
      as a ninth mapping channel on the Captain / First Officer lists of both backends — no
      latch (fully down mutes), essential-bus power rule that ignores the audio-switching swap,
      no observer dial. Headset sound on the cockpit speakers is a VoiceMeeter-side VBAN loop
      (manual chapter 8, docs/integrations/audio.md). The VoiceMeeter wiring and the level
      write were verified by the owner on the sim PC with a stand-in knob (CPT CAB → Bus 8);
      the dial channel itself is **unverified live**

## Phase 5 — Voice First Officer

The Prosim2FO pillar. Its three foundations (phase engine, speech arbiter, event log) already exist
from Phase 1 — this phase adds the speech stack and features on top.

> **Phase 5 complete — static verification passed 2026-08-08** (four-agent code review of every
> claim below against the implementation; build clean, all tests green). Review finds fixed the
> same day: an enqueue-after-dispose race in the speech arbiter, TTS prewarm partial-failure
> fingerprinting + a shutdown race, heavy work on the low-level keyboard-hook thread (Windows
> silently removes slow hooks — PTT would die) plus a key-state data race, unhandled
> hold/resume phrases removed from the grammar, flight-control-check callouts no longer stall
> the 30 Hz sampler, a ProSim drop mid-check no longer logs as pilot-skipped, magnitude number
> parsing no longer counts "to"/"for" homophones as digits ("descend to three thousand" parsed
> as 5000), radio swap now honours the unable/backoff inhibit and reports verify failures, a
> box-digit no longer shadows a spoken frequency, and a tune-CTS race. Live verification is
> the weekend run.

- [x] Speech arbiter — Prosim2FO semantics carried verbatim into a pure core + pump shell:
      four strict-priority FIFO queues (Low/Normal/High/Critical), Critical-only pre-emption
      with the dequeue→render race close, pre-empted Normal restarts from the queue head
      (High/Low superseded), suppression judged at dequeue (Suppress > Defer > Allow, throwing
      rules ignored), deferred items readmitted to the tail on a 500 ms poll, TTL + validity
      predicates, per-item caller-cancel, awaitable `SpeechOutcome`, no dedup (callers own
      latches). Sterile cockpit: InitialClimb/Climb/Descent/Approach below 10,000 ft MSL only
      (cruise/ground never sterile; zero altitude = no data), Low dropped, Normal policy
      default Allow, `cabin.*` tag exemption. Every event JSONL-logged (`speech.*`).
      **Unverified live**
- [x] TTS router: Kokoro local neural → Google Chirp 3 HD (cached, usage-tracked) → WinRT →
      SAPI5, with per-provider 60 s failure cooldown (new — the predecessor re-paid a dead
      Kokoro's timeout on every phrase), hard local-only mode, per-provider/per-voice disk
      cache with the streaming-WAV header repair (incl. heal-on-read), Google monthly char
      budget now actually ENFORCED (predecessor only tracked; same usage.json format), WASAPI
      playback with intercom band-pass + client-side volume (fixes the predecessor's dead
      volume setting for Kokoro/Google), wedge-safe cancellation, /speech status page +
      /settings/speech. **Unverified live**
- [x] TTS prewarm: checklist reads + every SOP callout/advisory text synthesized into the disk
      cache at startup and on checklist reload (debounced, fingerprinted), normalized exactly
      as the render path so cache keys match; warms DIRECTLY via the first configured caching
      provider (Kokoro, else Google when not local-only) — never through the router, so a
      briefly-down Kokoro can't warm the library through paid Google; aborts after 3
      consecutive provider failures. Live-token phrases ({v1}…) skipped. **Unverified live**
- [x] Recognition + spoken checklists + flight-control check (Prosim2FO semantics, with its
      own port-notes applied — the legacy non-interpreter path deliberately dropped, input
      device selection actually wired, whisper hotword biasing sent on ≤50-phrase windows): LAN faster-whisper
      (WaveInEvent 16 kHz + Silero VAD v6 segmentation with RMS-gate fallback since 2026-09-01
      — ADR-0009, `speech.vadEngine`; multipart POST, 120 s readiness
      probe with one-way swap to offline) → System.Speech (Choices grammar + 1–6-word digit
      grammar); WinRT recognition deferred. PTT: global low-level keyboard hook (own
      message-pump thread, never swallows keys, edge evaluation off-thread) + winmm joystick
      (configured device 0–15 / button 0–31 @ 25 ms), ATC-mute
      suppression, continuous mode. Interpreter ladder: acoustic gates (command windows only)
      → exact → hybrid Levenshtein+DoubleMetaphone snap @0.7 with a [0.7,0.85) gray band →
      raw pass-through for awaiting items. Spoken checklist engine: strictly-sequential runs
      beside the visual runner, challenge → indefinite listen → AcceptedPhrases matching
      (exact/whole-word/number-extract; ExpectedResponse is display-only), verify backstop
      with "are you sure" retries + never-give-up escape line, global commands
      (skip/say again/cancel/restart/start phrases), flight-control check (captain-sweep
      monitor 30 Hz dwell 400 ms + FO sweep on the A_FC_FO_* analogs with neutral-on-cancel;
      write gate widened to the FO side ONLY). captureMinima degrades to acknowledge until
      the briefing flow lands. **Unverified live**
- [x] Flow-monitor advisories (Prosim2FO semantics): edge-triggered checks spoken once when a
      condition appears, cleared on resolve, 60 s per-key rate limit stamped on speak —
      landing lights above/below the ceiling, flaps > 3000 ft AGL, gear > 1000 ft AGL, parking
      brake with thrust, seatbelt signs, plus opt-in beacon/spoilers-armed/transponder checks
      (ship disabled). Weather: icing-conditions advisory (TAT ≤ 10 °C + visible moisture,
      engine anti-ice off), anti-ice-left-on with a 120 s sustain dwell, once-per-cruise ISA
      deviation note (re-arms on step climb). Live re-sampling validity predicates, 10 s TTLs,
      flow.advisory/flow.resolved JSONL events. Persona styling layer not ported yet — the
      deterministic texts speak directly. Benign weather defaults so a missing dataref never
      reads as icing. **Unverified live**
- [x] SOP callouts + stabilized-approach gates (Prosim2FO semantics): thrust set / one hundred / V1 (Critical) / rotate / V2(off) /
      positive climb (multi-condition), 10,000 ft crossing + optional transition-altitude
      entry, "one thousand to go" vs the FCU altitude with 200 ft re-arm hysteresis, 1000/500
      on final, "one hundred above"/"minimums" (Critical; DA/MDA→baro, DH→radio) armed ONLY by
      crew-entered minima on /speech (no DH/MDA dataref — never guessed), rollout
      spoilers/reverse green/seventy knots, flap/gear placard advisories with 15 s cooldown and
      re-sampling validity. Stabilized gates at 1000/500 ft RA: VLS band (no VAPP dataref) +
      sink + gear + flaps (+ optional thrust), "unstable, go around" Critical / "stabilized"
      on the 1000 gate, indeterminate-when-no-VLS stays silent, every gate event-logged.
      Aviation TTS normalizer ported verbatim ("FL350" ≠ Florida; niner/decimal digits),
      applied before the cache key. Config in `sop` settings section (predecessor profile
      defaults; SOP profile files may supersede later). Deliberately NO GPWS/RA-countdown
      calls — those remain ProSim's own. The crossing refs (IAS/altitude/RA/VS) were promoted
      to the 100 ms tier; the genuinely new callout fields sample at 250 ms and slower per
      volatility. **Unverified live**
- [x] Voice FCU actions + radio management + PF/PM roles (Prosim2FO gate semantics): keyword
      classification in the proven order (QNH excluded, conditionals relayed-never-actioned,
      engagements, managed/selected, value fields), hard range checks that ask instead of
      clamping, spoken numbers (digits for heading/FL, magnitude for alt/speed/VS,
      homophone-tolerant) + the Arabic-numeral backstop the predecessor never closed. Gates:
      FO-is-PF (voice handover; take-back instant and ungated), announce → 3 s cancel window
      ("negative/disregard/cancel/belay that") → knob-movement back-off → write+verify with
      one retry → advisory-only inhibit until next handover. Values written to the A_FCU_*
      analogs + knob pulled; altitude value-only (vertical mode stays an explicit command,
      now voice-reachable — "open descent"/"managed descent" fixed from dead phrases). V/S
      managed-verify bug fixed (no heading indicator read). Radios: standby-then-swap only,
      deterministic 118–136.99 parser with 8.33/25 kHz channel validation, backoff/unable
      inhibits. MCDU voice actions delivered later in 2026-08: `McduReader` ("read the
      MCDU", settled-read de-flicker via `WaitSettledAsync`), `McduRadNavTuner` ("tune the
      ILS"), `McduArrivalChanger`, `McduActuator`; "MCDU" section on /settings/speech.
      **Unverified live**
- [x] Briefings: departure/arrival composed from FMS-first procedure resolution
      (aircraft.fms.flightPlanXml, manual-settings fallback), Navigraph DFD facts (both
      schema generations auto-detected, per-field defensive queries, user-supplied db —
      SQLitePCLRaw pinned per GHSA-2m69-gcr7-jv3q), FMS V-speeds, gateway METAR wind/QNH,
      crew-entered minima echoed last. Optional OpenAI-compatible LLM behind the
      predecessor's number verifier (significant tokens vs facts within 0.06, one re-ask
      with the allowed set, template on any failure) — the deterministic template (exact
      predecessor clause structure) is always the floor. Voice: "brief the departure/
      arrival". Interactive minima capture (`MinimaCaptureDialogue`: prompt, capture, read
      back, confirm; `MinimaQueryVoiceFeature`) and the missed-approach re-brief
      (`MissedApproachRebrief` startup module on the go-around gate) delivered later in
      2026-08 — "Minima Capture" / "Missed-Approach Re-brief" sections on /settings/speech.
      LLM output streams sentence by sentence since #147. **Unverified live**
- [x] ECAM abnormals + memory drills (detect-and-report only): the 30 Prosim2FO definitions
      carried verbatim (config/abnormals/*.json, user-editable) — E/WD text primary trigger,
      per-system dataref corroborating/fallback, optional master/ECAM light gate, ≥0.5 s
      debounce, fired-latch until cleared, phase gating; warnings/drills Critical (pre-empt),
      cautions High, "Master warning/caution." prefix when the light is lit. The four memory
      drills (stall, EGPWS pull-up, windshear, TCAS RA) auto-fire from their system.audio.*
      refs and are voice-invocable as rehearsals; rapid items at 350 ms, spoken verbatim.
      Interactive per-line ECAM dialogue delivered later in 2026-08 (`EcamDialogueCore`: each
      line waits for the pilot's confirm, verifies against a dataref, handles branch /
      standby / say again / skip; the FO never actuates). Its timeouts are constants — no
      `abnormals` options class or settings card exists yet (see Open items). The ECAM
      dialogue trap of 2026-08-15 (#56–#58) is fixed. **Unverified live**
- [x] SayIntentions: flight.json polled 1 Hz for the active-flight context, data-driven ATC
      requests (config/atc-requests.json carried verbatim, {callsign}/{gate}/{runway}
      templating, ICAO/FAA phraseology) spoken via sayAs on COM1 (255-char cap), optional
      getWX comms auto-tune via setFreq, departure-comms gate (SI copilot owns comms on the
      ground; ≤0.3 nm to the runway takes them back + tunes Tower; the takeoff request
      restores). SIAI L:var radio-clear gate replaced by the predecessor's own no-SimVars
      400 ms fallback for now. Radio management delivered in slice 7. Disabled by default.
      **Unverified live**
- [x] Phase 5 leftovers delivered 2026-08/09 (audit 2026-10-08 against the code): gray-band
      confirm sub-dialogue (`UtteranceRouter` asks "did you mean …?" for 0.70–0.85 scores,
      `speech.confirmBelowScore`), hold/resume checklist commands
      (`SpokenChecklistEngine.HoldUntilResumedAsync`), interactive minima capture +
      missed-approach re-brief, interactive per-line ECAM dialogue, MCDU voice actions
      (all noted on their bullets above), persona styling + config/phrases.json (Phase 7),
      Purser/Company voices + chimes (Phase 6), web settings UI for sop / briefing /
      sayIntentions / recognition & PTT bindings (/settings/speech sections), LLM
      wake-on-LAN (`WakeOnLan` + `LlmWakeOnLanStartup`, "LLM Wake-on-LAN" card)
- [x] Phase 5 leftovers closed 2026-10-08 (0.6.0-rc.22): SIAI L:var radio-clear gate via
      `ISimVars` (`RadioClearGate` over `L:SIAI_COM1_RECEIVING` / `L:SIAI_RADIO_PTT`, 400 ms
      quiet, 8 s cap, 400 ms fallback without a sim); wake-on-LAN for any number of PCs
      (`wakeOnLan.targets`, Setup page — replaces the LLM-only block). Dropped by owner
      decision 2026-10-08: WinRT recognition engine, per-checklist FlightMonitor key/joystick
      prompts (see feature-inventory "Deliberately not carried forward")

## Phase 6 — Immersion & remaining integrations

> **Phase 6 complete 2026-08-08** (every item below delivered; all **Unverified live** until
> the next sim session). Same-day completion batch: speaker-role voices (purser af_heart /
> company am_onyx via per-request voice override through Kokoro/Google with per-voice cache
> isolation; per-role intercom-filter decision), LLM debrief styling behind the shared
> NumberVerifier (one strict re-ask, template floor, per-call timeout budgets), tech-log
> raise/rectify voice dialogues + post-abnormal shutdown offer over a new mic-ownership seam
> (routing stands down while a guided dialogue owns the mic), company day mode (multi-leg
> duty tracking with per-leg session rotation, planned rotations, turnaround + end-of-day
> summaries, /day page; off by default then, on by default since #216 in 1.0.0-rc.2), GSX per-service commands through the single-writer
> trigger path + voice control ("cockpit to ground", "request boarding", …) + GET /api/status,
> and the ProsimCompanion Elgato Stream Deck plugin (streamdeck/, five actions, REST poll,
> built with Node 22). Web polish: two-tier nav (FLIGHT/EFB/GSX/FO/AUDIO/SYSTEM), GSX
> annunciator lamps, Home log card retired in favour of /logs, Recognition & PTT settings
> card (dedicated FO PTT vs ATC-mute key for network flying).

- [x] Cabin crew simulation + company/ACARS channel + chimes (Prosim2FO "Prompt F" semantics,
      predecessor bugs fixed in the port): purser reports (cabin secure on doors+beacon at
      pushback/taxi-out; cabin ready below 10,000 ft with signs ON in descent/approach) gated
      on ANY of the three ACP CAB receive latches (predecessor watched only the captain's) with
      chime + 25 s grace, "CABIN CALLING" banner on /speech (the real CAB-CALL light is
      SDK-read-only), FO acknowledgements, once-per-flight latches re-armed at ColdAndDark AND
      turnaround Preflight (predecessor missed turnarounds), opt-in ambient boarding-delay
      call. Company channel: spoken loadsheet from live ZFW/GW/FOB/CG/zone datarefs
      (invariant-culture tonnes; persisted beside the session JSONL with the raw EFB
      loadsheet), "request loadsheet"/"read last company message" voice commands, opt-in
      deterministic cruise message (template floor — predecessor was LLM-only-or-silent).
      Chimes are programmatic WAV (interphone ding-dong E5→C5, ACARS double-beep C6, exact
      predecessor tone specs), played chime-then-speech in one arbiter slot, never
      intercom-filtered; one chime toggle per channel (collapses the predecessor's dead
      voices.*Chime keys). Purser/company distinct voices delivered in the completion batch
      (`VoicesOptions` purser/company/ground + `RoleVoiceResolver`, "Crew Voices" card).
      The pax-scaled cabin-secure wait (#134, 0.5.0-rc.5) and the "cockpit to cabin" hail
      (`CrewHailService`) arrived in September. The purser cruise query + reply window
      (`CabinCruiseQueryDialogue` over `IMicOwnership`) and the cabin-call auto-answer (#11,
      `CabinAutoAnswer`, one `S_ASP*_CAB_REC_LATCH` write) landed 2026-10-09 (rc.23).
      **Unverified live**
- [x] Tech log & MEL + pilot logbook + post-flight debrief (Prosim2FO semantics):
      file-backed stores in %LOCALAPPDATA%\ProsimCompanion (atomic
      temp-then-move, corrupt-aside-and-rebuild, idempotent by id/session), MEL categories
      A–D with representative due dates, /techlog page (raise/rectify/remove, OVERDUE badge,
      sectors carried), voice tech-log brief + once-per-flight Preflight auto-brief, opt-in
      random wear from the shipped benign pool; logbook folds each flight at shutdown
      (meaningful-flight rule, aggregates computed on read, fastest/slowest touchdown-GS
      semantics FIXED from the predecessor's inversion) with Backfill(); deterministic spoken
      debrief at shutdown from the session JSONL (single-pass extractor with the real event
      map, first-wins Shutdown fixes the predecessor's block-time stretch) + "debrief" voice
      phrases + .debrief.txt persistence + the "landing number N into X" line. The
      predecessor's fragile 750/1200/1500 ms shutdown delay chain replaced by ONE ordered
      SessionFinalizer (debrief → logbook → techlog → day, failure-isolated). The completion
      batch delivered the raise/rectify voice dialogues, the post-abnormal offer, LLM debrief
      styling and company day mode (see the Phase 6 banner). Logbook voice queries delivered
      (`LogbookVoiceService`); the Logbook page, touchdown recorder and fuel stamps came with
      #146 / #155 (Phase 8). Tech-log procedural hooks (`TechLogConsultation`: briefing
      clause, checklist `system` tag note) landed 2026-10-09 (rc.23). **Unverified live**
- [x] Named-command registry + HTTP command API — the single command seam for
      web/API/StreamDeck (docs/integrations/command-api.md): typed CommandRegistry
      (duplicate-registration throws; no WPF marshalling), 18 commands over existing seams
      (gsx start/force-next/gate, checklists select/check/skip/restart/advanceNext, loadsheet
      prelim/final/reset, fms.syncInit, ofp.fetch, minima set/clear, speech.speakTest), every
      response outcome+reason (Success/AlreadySatisfied→200, PhaseMismatch/Precondition→409,
      Unavailable→503, Failed→500), `GET /api/commands` + `POST /api/command/{name}`. Opt-in
      (`commandApi.enabled`, default off) and token-gated EVEN on loopback — it is a write
      surface. Absent pillars answer "unavailable" so the API shape is stable. The completion
      batch added 11 per-service GSX commands (single-writer trigger path), GET /api/status
      and the Elgato plugin in streamdeck/ (docs/integrations/streamdeck.md).
      **Unverified live**
- [x] SayIntentions extras + ActiveSky weather provider: Core weather seam (WxFacts, full
      deterministic MetarParser port — metric/statute visibility, lowest ceiling, precip
      priority, Q/A QNH, RMK confinement — ATIS-letter extraction with the phonetic table),
      ActiveSky provider (current_wx_snapshot.txt with FileShare.ReadWrite + '*' sentinel +
      4-path HiFi auto-probe, then the local HTTP API on :19285 which returns raw METAR with
      an empty Content-Type — live-verified in the predecessor), composite chain ActiveSky →
      gateway METAR → SayIntentions cache (first real METAR wins; ATIS/runway backfilled from
      cache only; briefings now consume the composite). SI weather: getWX multi-ICAO batch
      (ATIS/METAR/TAF/active runway/winds) + getCurrentFrequencies CPDLC station, gated on
      the API key only (weather needs no active flight — predecessor-documented), 10 min
      TTL / 30 s debounce / semaphore dedupe. The /weather page was folded into the Flight
      Status hero weather cards and the Flight Monitor tiles (2026-09-22). SI's
      `assigned_gate` is read for `{gate}` templating only — it is NOT a GSX arrival-gate
      source (see Open items). The `weather` settings section (ActiveSky paths) has no web
      card (see Open items). **Unverified live**

## Phase 7 — Distribution & polish

> **Phase 7 delivered 2026-08-08** (all items below; the installer has shipped with every
> release since 0.3.0 — the 2026-08-15 config-clobber bug #55 is fixed). Same batch: program icon (generated
> multi-resolution .ico), versioning pattern (docs/VERSIONING.md — `<Version>` in
> Directory.Build.props is the single source; tag v<Version> + GitHub release feeds the
> update banner), and the FO persona (Phase 5 leftover — persona styling + phrases.json).

- [x] Installer (Inno Setup) — `installer/ProsimCompanion.iss` + `build-installer.ps1`:
      prompts for ProSimSDK.dll / VoiceMeeter DLL / Virtuali directory, writes them into
      `config/settings.json` (surgical on update), installs the GSX aircraft profiles
      (kept-unless-overwrite) AND the ported gsx_handler.py (always refreshed; the app now
      serves /api/gsxmenu events + flight-info for it and syncs its port line at startup).
      The build script FAILS if ProSimSDK.dll ever appears in the payload. Unset paths
      degrade the subsystem with guidance.
- [x] System tray icon + minimize-to-tray; single-instance mutex (named mutex + show-window
      event — a second launch activates the running instance, fixing the predecessor's
      process-name-count check)
- [x] Themes (airline JSON themes in the web UI), light/dark — delivered in Phase 2.5
- [x] Config migration importers from Prosim2GSX `AppConfig.json` and Prosim2FO
      `settings.json` (marker-guarded first-run; PredecessorConfigImporter)
- [x] Docs site / user manual — `docs/manual/` (installation, using the app, voice FO,
      settings reference, troubleshooting)

## Phase 7.5 — Flight-test hardening, August–September 2026 (0.3.0 → 0.5.0)

Added 2026-10-08 (roadmap audit). This work shipped between Phase 7 and the October batch
but was never recorded here. Details per build are in GitHub issues #44–#144 and the
memory of each flight test; from 0.5.0-rc.2 onward in `CHANGELOG.md`.

- [x] **Voice-gated ground ops** ([ADR-0006](decisions/ADR-0006-voice-gated-ground-ops.md),
      #50–#53, 0.3.0-beta.1): prep gate (`gsx.groundPrepActivation`), per-step Voice
      activation, crew hail dialogues ("cockpit to ground" → "go ahead, captain"), ground-crew
      upcalls on INT with MECH call, SayIntentions FO ack, airport-accent ground voices
      (`accents.*`). Verified across the 2026-08/09 flights
- [x] **Flight verification workflow** (#94, 0.3.0-beta.10): probe catalog
      `docs/agents/verification-probes.json`, telemetry API, `docs/agents/flight-verification.md`;
      every behavioural fix ships with a probe. **Diagnostics bundle** (0.5.0-rc.3): version
      stamps, `log.*` mirror into the session, "Export diagnostics" zip, `tools/ProsimCompanion.Reduce`
      (`docs/agents/support-bundle.md`)
- [x] **Phase-engine hardening** (#98–#101, #103–#109, #113, #118–#121, #123–#124): Option C
      detection, rule table + replay ([ADR-0008](decisions/ADR-0008-phase-rule-table-and-replay.md)),
      pushback enum semantics (3 = idle, 0 = pushing), cruise-entry flapping, turnaround
      time-only rule, flight-live arming gate (`IsLive`, #114), `Departure` phase
      ([ADR-0012](decisions/ADR-0012-departure-phase.md)), A322 flap/gear placards (#125),
      chrono (#126), Flight Status pill/text change log (#110), OOOI stamps (`FlightTimesTracker`,
      2026-09-23)
- [x] **Fuel**: FOB clobber fix (#59), EffectiveBlockFuel rule + `gsx.refuelCall` SOP hold +
      CONFIRM FUEL (button / voice / API) + top-up (0.3.0-beta.30, Nico's INIT FUEL RAMP
      report), tankering pre-skip (#117, #143), `{fuel}` token alias (#129), engine-start
      (#131)
- [x] **Speech stack**: Silero VAD v6 ([ADR-0009](decisions/ADR-0009-silero-vad.md),
      2026-09-01), whisper.cpp ASR flavour (`speech.asrApi`, #115), LLM flavour
      `llmApi openAi|ollama` + `llmEnableThinking` (0.3.0-beta.16), Voice Pause ear-off latch
      (Stream Deck, 0.3.0-beta.20), phrase pack (#127) + clarifier TTL (#128), grammar race
      fix + whisper/Kokoro re-probe + Reconnect button + footer ASR/TTS dots, PTT joystick
      heap-overrun crash fix (0.4.0-rc.2), exact-phrase precedence (#137, 0.5.0-rc.7),
      Approach Gates card (0.5.0-rc.12 — stable gates no longer settings.json only),
      ElevenLabs TTS provider (0.5.0-rc.10/rc.12, `docs/manual/06-elevenlabs.md`)
- [x] **Web UI**: Settings hub / Setup page / advanced fold
      ([ADR-0010](decisions/ADR-0010-settings-hub.md), 0.4.0-beta.1), Superdesign "KLM navy
      instrument panel" restyle ([ADR-0011](decisions/ADR-0011-superdesign-restyle.md),
      0.4.0-beta.2), Appearance page + pilot-uploaded airline logos, header NEXT SERVICE button
      (#133), Voice Reference drawer (#136, 0.5.0-rc.6), header mic pill READY / LISTENING /
      PAUSED (0.5.0-rc.8), live GSX menu card (#135), hero weather cards + gate monitor strip
      (0.5.0-beta.2), pop-out Flight Monitor board `/monitor` (0.5.0-rc.1), user-editable
      content seeded into `%LOCALAPPDATA%` with keep-user-edits hashes
      ([ADR-0007](decisions/ADR-0007-user-config-in-localappdata.md))
- [x] **Secrets**: DPAPI protection of keys / token in `settings.json` (`SecretProtector`,
      0.5.0-beta.1)
- [x] **GSX arrival**: in-flight "Select airport" pick + send-as-typed (0.4.0-rc.4), our own
      Reposition menu no longer read as "unknown parking" (0.4.0-rc.3), gate strip shows the
      stand GSX reports, GPU cold-and-dark falling-edge latch (0.5.0-rc.2), sim-clock
      Local-kind crash fix (0.5.0-rc.4), pax-scaled cabin-secure wait (#134)
- ~~Tablet EFB surface~~ (`feature/tablet-efb-surface`, 3 commits, 2026-08-30: `/efb` shell,
      nine modules, six-pane settings). Never merged; **dropped by owner decision 2026-10-08**
      — the PWA (#150), the restyle and the Flight Monitor made it redundant. Branch deleted;
      the commits stay reachable from the local tag `v0.4.0-beta.1`

## Phase 8 — October 2026 batch

Seven packages, one GitHub issue and one branch each. New behaviour is **Unverified live**
until a flight confirms it; the manual test steps are on each issue.

- [x] **Aircraft position and distance-based progress** (#145, `feature/aircraft-position`):
      `aircraft.latitude` / `aircraft.longitude` / `aircraft.track.true` at the 500 ms tier on
      `FlightDataSnapshot` (stale, NaN or exactly (0, 0) = no position; never phase evidence),
      `lat` / `lon` on the flight sample (4 dp, omitted when absent — older recordings parse
      unchanged), pure `GreatCircle` maths, airport coordinates through ordered
      `IAirportCoordinateSource` tiers (ProSim gateway runway list, then the Navigraph DFD
      reference point; resolved once per OFP), `FlightProgressStore` (distance flown / to go,
      fraction, ground-speed ETA, each with its basis: position or the time-based fallback),
      top of descent by the 3:1 rule with a once-per-flight `tod-approaching` session event
      (`flightStatus.todLeadMinutes`, default 10), the route strip on the Flight Monitor board
      (inline SVG) and the distance row on Flight Status. Distances are great-circle direct.
      `debug.vnav.distance.remaining` and `aircraft.fms.TimeToDest` are recorded raw for
      calibration, not used. **Unverified live** — the gateway's runway-coordinate wire shape
      in particular.
- [x] **Logbook page and landing analysis** (#146, `feature/logbook-page`): pure
      `TouchdownRecorderCore` fed at 100 ms — on the committed ground-contact edge after at
      least 5 s airborne it captures the most negative vertical speed of the second before
      first wheel contact, IAS, ground speed, pitch, bank and the bounce count (ground contact
      lost and regained within 5 s), and writes ONE `touchdown` session event once the landing
      has settled; a touch followed by more than 5 s airborne is reported as a go-around and
      the real landing reports separately. `aircraft.acceleration.Y` is recorded raw (max, min,
      pre-contact baseline) — unit unconfirmed, never converted, never shown. The flight
      stamps ride in the session log as `flight-times`. `LogbookFlight` gains touchdown V/S,
      IAS, pitch, bounces and the four stamps (additive JSON; old files load; backfill
      tolerates sessions without the event). `/logbook` page: totals, touchdown-rate trend
      (inline SVG), sortable table, detail drawer, two-click delete with a tombstone so a
      backfill cannot resurrect the flight, CSV export (`GET /api/logbook/export.csv`,
      token-gated on LAN, invariant culture, UTC ISO). The debrief template and LLM fact sheet
      gain the touchdown rate line, rounded to 10 fpm, under the number verifier.
      **Unverified live** — pitch sign convention and the acceleration unit in particular.
- [x] **Streaming LLM output with sentence-chunked speech** (#147, `feature/llm-streaming`):
      `OpenAiChatClient.StreamAsync` (SSE for the OpenAI shape, NDJSON for Ollama; one budget
      for the first text delta and every gap after it; health reported on both paths), pure
      `SentenceChunker` (no cut inside decimals / frequencies / after abbreviations or single
      letters / before a lower-case word; fragments join; 320-character safety cut),
      `SpokenNumberText` (spelled-out digit runs and magnitudes back to digits so the number
      verifier sees them — owner decision D4), `NarrationCore` (speak a sentence only after
      it verifies; first failure drops it and the rest and the template finishes with the
      sections not yet heard, recognised by their numbers / key words / runway — D1-A), one
      `StreamedUtterance` queue item per narration (High callouts between sentences — D3; a
      Critical ends the stream for good, never restarted — D2), LLM sentences outside the TTS
      disk cache, `briefing.streamLlm` (default on) on the LLM Styling card, `llm.stream`
      session event (first-token / first-audio latency, sentences spoken, takeover reason).
      Briefings and the debrief use it; `StyledSpeechService` one-liners and `CompleteAsync`
      callers are unchanged. **Unverified live** — first-token / first-audio figures on a real
      model are what the feature is judged by.
- [x] **In-flight FO monitoring** (#148, `feature/fo-monitoring`, built on #145): four
      modules under `sop.monitoring`, each with its own switch (all off by default) on the
      Callouts & Placards page, each armed by `IsLive`, each a pure clock-passed-in core with
      a thin shell. `FuelCheckCore` — SimBrief navlog now parsed (`OfpData.Navlog`, positions,
      planned FOB, time); "last fix passed" = the leg the aircraft is on within a 30 nm
      corridor, else the nearest fix behind; planned FOB interpolated along the leg; estimated
      landing = planned landing + difference; fallback burn × time-to-ETA; periodic from one
      interval after cruise entry; `fuel.check` event. `GrossErrorCheckCore` — live
      `aircraft.weight.zfw` / FOB vs the final loadsheet (INIT B is write-only in the SDK) and
      FMS PERF TO vs the new `TakeoffPerfStore` (filled by the Takeoff page); once per
      loadsheet edition; `fo.gross-error-check` event. `DestinationWeatherWatchCore` — edge
      detection over the hero weather store's destination card (visibility, ceiling, ATIS
      letter, tailwind on the OFP's `plan_rwy`), per-trigger rate limit, baseline rule,
      alternate line when below a limit; `fo.destination-weather` event. `ReadbackCore` —
      altimeter / V-speeds / runway / minimums lead-ins with a figure, registered ahead of the
      Radio/FCU executors, bare lead-ins left to their owners; `NumberExtractor.ExtractAll`
      (every figure in order, hundred/thousand, 3-digit grouping); `fo.readback` event.
      **Unverified live** — every module.
- [x] **Free-form FO questions** (#149, `feature/fo-questions`, built on #145 and #147):
      `FoFactSheetBuilder` in Core (pure; labelled lines from the phase source, progress,
      flight times, OFP, loadsheet, live FOB/ZFW/GW via `ILiveAircraftFacts`, hero weather,
      minima, open tech-log items — every printed number plus its spoken forms is the allowed
      set), `IFreeFormQuestionHandler` consulted by the router immediately before the idle-miss
      line on both paths with the RAW transcription, gated by the new
      `IRecognitionWindow.FreeFormCapable` (LAN engine only) and by every known phrase first;
      `FoQuestionService` streams the answer through `StreamingNarrator` with an empty
      template (new `NarrationPlan.OnFirstSpeech`; a plan with nothing to say speaks nothing),
      one strict non-streamed re-ask when verification failed before any speech, the fixed
      line otherwise; time budget to first spoken word (6 s) with "Stand by" at 2 s; sterile
      cockpit = heard, recorded, not answered; LLM unhealthy = the offline advisory; one
      question at a time. Read-only by construction: the only exit is the arbiter. Session
      events `fo.query` / `fo.answer`. `speech.foQuestions` card "Ask the First Officer" on
      Briefings & LLM; a Voice Reference group with example questions. **Unverified live** —
      especially the LAN ASR's transcription of a full sentence and the model's latency.
- [x] **Installable web app, screen keep-awake, optional HTTPS listener** (#150,
      `feature/pwa-wake-lock`, ADR-0013, design A): `manifest.webmanifest` + committed PNG
      icons rendered from `favicon.svg` (180 / 192 / 512, apple-touch-icon) + the Apple
      web-app meta tags, no service worker; `LanTokenMiddleware.IsPublicInstallAsset` allow-lists
      exactly the manifest, favicon and icon PNGs (GET only). `WebListenerPlan` (Core, pure):
      HTTP always, HTTPS when `webUi.https.enabled` and the PFX loads with a private key —
      missing / unreadable / wrong password / no key / bad port = HTTP only + `ConfigProblemStore`
      banner (`webUi.https`); expired or not-yet-valid = listens anyway + warning (owner
      decision); the HTTPS port is bind-probed first because one failed endpoint fails the
      whole Kestrel host. `WebListenerStatus` snapshot (HTTP / HTTPS urls, problem) feeds the
      WPF status line and QR (HTTPS when up) and the Setup page's status pill. `pfxPassword` is
      a registered DPAPI secret. Wake lock in app.js (`prosimCompanion.wakeLock`): localStorage
      preference, request on load, re-acquire on visibilitychange, release on pagehide, state
      pushed to the Appearance page's "Screen & Install" card (ACTIVE / OFF / NEEDS HTTPS /
      NOT SUPPORTED / REQUESTING, INSTALLED / IN BROWSER, "this device" line). Manual chapter 7.
      **Unverified live** — the wake lock on a real iPad over mkcert HTTPS, and the QR sign-in
      on the HTTPS origin.
- [x] **Outbound event notifications** (#151, `feature/notifications`, design A): Core
      `NotificationOptions` (master off, top-level `targets` list; per-target kind webhook /
      ntfy / discord, url, token, ten boolean event switches — a nested list default is barred),
      `NotificationFormatters` (versioned webhook JSON `prosimcompanion.notification/1`, ntfy
      text + Title/Tags/Priority headers, Discord `content`), `NotificationDispatcher`
      (bounded channel of 32 in Wait mode so `TryWrite` reports a full queue, one background
      sender, 5 s per send, per-target failure cooldown 60 s, `notify.sent` / `notify.failed`
      events, "Send test" ignores the master switch), `NotificationSignalSource` (startup
      module; once-per-cycle latch, re-armed on flight-cycle reset; a revised final loadsheet
      fires again; holdover warning once per deice). New `GroundOpsSignals`:
      `RefuelCompleted` (GSX relay), `DepartureServicesCompleted` (GSX sequencer),
      `CabinSecured` (cabin crew), `TodApproaching` (flight progress). Secrets:
      `notifications:targets:*:url` / `:token` with a new `*` list wildcard in
      `SecretProtector` (+ `ExpandSecretKeys` for the provider); the bundle redactor masks
      every property named exactly `url`. `/settings/notifications` page: one card per target,
      status pill, events grid, Send test + result line. `docs/integrations/notifications.md`.
      **Unverified live** — every raise site on a real turnaround, and ntfy / Discord end to end.
- [x] **Airport parking catalogue + per-flight pushback direction** (#156, 2026-10-04,
      `fix/debrief-fuel-and-arrival-gate`, 0.6.0-rc.14): `Core/Airports/Parking` — scenery
      identity (`ParkingName` enum = SDK NAME = GSX SetGate_Name map, number, suffix),
      `AirportParkingCatalog` merging ordered `IAirportParkingSource` tiers (GSX profile 10:
      `.ini` stands + `.py` name templates from `%APPDATA%\Virtuali\GSX\MSFS` and the scenery
      package; facility 20: SimConnect `AIRPORT → TAXI_PARKING → JETWAY` rows, streamed default
      airports included), pure `ParkingTokenResolver` ("W40" → GATE_W 40 → tokens number →
      GSX gate name → full name → default name → typed text), `ParkingDescription` for the OFP
      page's live "GSX knows it as …" line, the arrival `gate.select` ladder sending the
      integer number first (`gsx-gate-resolved`). Pushback: `PushbackChoiceStore` (per flight;
      resets on flight cycle / new OFP), pure `PushbackAdvisor` (options from ini slots or live
      lines; release headings from the profile, a compass word in the label, or ±90° of the
      stand heading; ranked against stand → runway-threshold bearing; < 30° apart = Low),
      `PushbackSuggestionService` (stand = GSX gate context or nearest stand within 80 m;
      runway = FMS via `IDepartureRunwaySource` else OFP; geometry via `RunwayLocator` tiers
      gateway → DFD), Gsx `PushbackDirectionDecider` (pilot choice → fixed legacy mode →
      confident suggestion → ask / leave), Speech `PushbackDirectionVoiceFeature` ("push back
      facing north", "tail left/right", "straight back", "which way is the pushback") and
      `CaptainsQuestionDialogue` + `PushbackQuestionPhrases` ("Pushback — tail left or tail right?"), OFP Korry buttons per
      flight + Auto, `gsx.pushbackPreference` default `auto` (+ `pushbackAskWhenUnsure`),
      `gsx.resolveGatesFromProfiles` / `gsxProfileFolder` / `sceneryPackageFolders`.
      `docs/integrations/gsx-profiles.md`. **Unverified live** — the facility field list, the
      BIAS_X/BIAS_Z axis convention (catalogue logs the ini-vs-facility median offset) and
      whether the suggested direction matches ATC's clearance.

## Phase 9 — October 2026 follow-ups (0.6.0-rc.2 → rc.23)

Owner requests and flight-test fixes after the batch. One line each; the full text is in
`CHANGELOG.md`. Everything is **Unverified live** unless the changelog says otherwise.

- [x] iPad home-screen app fixes — wake-lock re-request on first tap + Lock diagnostics
      (rc.2), standalone-mode viewport band (rc.3–rc.5), Viewport line on Appearance (rc.4)
- [x] Ask the First Officer: **small talk** (#152, rc.7) and **"what are we flying over?"**
      (#153, rc.11 — offline Natural Earth / GeoNames atlas, optional Wikipedia facts)
- [x] Flight Monitor round three (rc.8): split-flap clock, airliner outline marker (pinned
      toward the destination since rc.10, kept on the route line since rc.16), text-on-page
      colour family, live ATIS letter, "updated n min ago"
- [x] FMS block fuel from the loadsheet the ZFW comes from; W&B LIVE labels (rc.9)
- [x] **Fuel Log** tab `/fuellog` (#154, rc.12): plan vs actual per navlog fix, burn chart,
      FO fuel-check strip, shared "where are we on the navlog" rule; sim-clock stamps (rc.16)
- [x] Debrief fuel from the OOOI stamps (#155, rc.13); `gsx-gate-not-found` diagnostics +
      opt-in Select-Position answer (#156, rc.13)
- [x] Snyk Code clean-up (rc.15): reducer path confinement, CR/LF stripping, key-name renames
- [x] SayIntentions **wrong-frequency report** (rc.16, probe `si-wrong-frequency-report`)
- [x] Arrival fixes from EFHK→LKPR (#157, rc.17): assigned-gate menu not read as unknown
      parking, in-flight airport pick on the root "Select airport" page, Confirm fuel calls the
      truck once, 20 s departure hold before the parking warning
- [x] **GSX parking wake** (#141, rc.18): the app opens and closes the GSX menu once so GSX
      names the stand; second menu-open path. Startup case verified live 2026-10-05
- [x] **Loudspeaker dial** as a ninth mapping channel + VBAN loop manual chapter (rc.19 — see
      Phase 4)
- [x] ProSim 1.74 SDK constructor by reflection (#158) + rc-aware update check (#159) +
      SDK-mismatch reasons on the ProSim dot (rc.20). Verified with 1.74b8 and 1.75.1
- [x] **ProSim Setup Check** card over `system.config.*` (Setup page) + honest gateway write
      verdicts; **Flight Status tile order** with drag/swap edit mode (#160) (rc.21)
- [x] **Roadmap-audit batch** (2026-10-08, rc.22, owner approved as one build): every
      settings section has a web card — new Voice FO sections **FO Persona**, **Company &
      Debrief** (company / debrief / day), **Tech Log & Logbook**, **Abnormals & Drills** (new
      `abnormals` section: switch, interactive dialogue, timeouts — the ECAM dialogue ran on
      constants), Setup cards **Weather Sources** (ActiveSky), **Updates**, **Wake-on-LAN**;
      recognition thresholds (snap / confirm / confidence) on Listening & PTT; GSX **Confirm
      good engine start** switch (`gsx.confirmEngineStart`); a guard test now fails the build
      when an `IOptionSection` class is bound by no `.razor` file. **Wake-on-LAN for any
      number of PCs** (`wakeOnLan.targets`, owner idea — Send now per row, the legacy
      `briefing.llmWakeOnLan` migrated on the page's first visit, "Wake PCs" on the FO status
      section). **SayIntentions arrival gate → GSX** (`sayIntentions.arrivalGateFromAtc`, off:
      `AtcAssignedGateRule` remembers the departure stand, a changed gate from the climb on
      queues for GSX, the pilot's own gate wins, after landing it fires at once; probe
      `si-arrival-gate-from-atc`). **SIAI radio-clear gate** (`RadioClearGate`; probe
      `si-radio-clear-gate`). Tablet EFB branch dropped. **Unverified live** — every item.
- [x] **Last-open-items batch** (2026-10-09, rc.23, owner decision "build all of it"; five
      branches merged): **cabin-call auto-answer** (#11, off — one latch write,
      `S_ASP*_CAB_REC_LATCH`, ground = pushback/start/taxi-out, air = descent/approach);
      **region facts in cruise** (#122, off — `speech.regionFacts`, model first then the
      seeded `region-facts.json`); **purser cruise query + reply window** (off —
      `cabin.cruiseQuery`, `IMicOwnership` window, offline grammar fallback);
      **heard-but-not-understood** (#112, on — `voice.unmatched`, Voice status page section,
      reducer `voiceUnmatched`); **tech-log hooks** (on — briefing clause, checklist `system`
      tag, `techlog.consulted`); **arrival gate survives a restart + fires past cruise**
      (#102); **ground-ops milestones once per cycle** (#90, `GroundOpsSignalRelayCore`);
      **de-icing policy** (`gsx.deice.autoRequest` off/ask/auto, `L:FSDT_GSX_DEICING_STATE`
      read and shown, values unproven); **GSX SimBrief reload for the VDGS**
      (`gsx.reloadSimbriefOnNewOfp` off, `gsx.reloadSimbrief` command); **EFB soft/full
      reset** (`efb.resetFlight` / `efb.unloadOfp`). **Unverified live** — every item.

- [x] **Sign-off flight fixes** (2026-10-11, 0.7.0-rc.5; flight EFHK→EGCC→EFHK on rc.3/rc.4,
      issues #166–#177 + #123/#148/#151/#156/#75/#140 reopened or commented; seven branches
      merged): de-icing asked when the step is next, silence keeps the question open, GSX's
      offer obeys the answer, fluid/concentration menus answered, holdover from the real fluid,
      opt-in packs/ditching procedure, pack-fault hold during de-icing; an MSFS pause is not a
      session end (phase + latches held, no state-check re-run, "disregard" voice command,
      EGCC→EFHK recording); gate monitor re-arms on the turnaround leg; `voiceThenAuto`
      ground-prep activation + hail/command arms the pax target first + start source logged;
      ground-power hail phrases + hail aliases; **flight-state snapshot** across an in-flight
      restart (OFP, OOOI stamps, minima, fuel log, chrono, latches; plan-only fetch; takeoff
      unknown instead of seeded); notifications once per cycle; self-echo guard spares the
      pilot's replies; read-back prefix + standard; Stand by + question shape; V-speed token
      split + sterile FMA acceptance; SimBrief-row menu walk; airport-list paging +
      `no_airport` pending; suffix-split gate settlement (W36 → 36A/36B); SayIntentions comms
      hand-over by phase (legacy distance gate kept); SI stand fallback; event-flood dedupe.
      **Unverified live** — every item.

## Phase 10 — November 2026 airline-ops batch

Ten packages, one GitHub issue and one branch each, written against `feature/remote-mixer-agents`
at 0.7.0-rc.12. The theme: what a line pilot does that the app did not yet model — the emergency
half of the takeoff briefing, last-minute changes, wind and runway-condition limits, the fuel
decision, a diversion, movement messages, turbulence and PAs, RTO/EFATO, the FO's own-side
duties. New features default **off** and are **Unverified live** until a flight confirms them.

- [x] **Threat-based takeoff briefing and approach-briefing additions** (#180,
      `feature/takeoff-threat-briefing`): `EmergencyBriefFacts` / `GoAroundBriefFacts` on the
      briefing fact record (null = switch off = template byte-identical); the departure tail
      `rto-split` → `efato` → `accel-alt` → `msa` → `return` → `threats` from
      `BriefingComposer.EmergencySections`, the arrival `missed-approach-altitude` → `msa` →
      `go-around` after the minimums; pure `ThreatListBuilder` (surface, thunderstorms, low
      visibility / ceiling, ground icing, tech-log count, terrain by MSA margin) and Core
      `MetarConditions` (surface from precipitation, ground-icing predicate with the de-icing
      policy's thresholds); DFD `AirportMsaFt` (highest published sector of
      `tbl_ps_airport_msa` / `tbl_airport_msa`) and `EngineOutProcedure` (SID `route_type` 0,
      runway transition, first procedure, missed-approach leg wording); `TakeoffPerfStore`
      fallback for FLEX/TOGA and V-speeds; `briefing.accelerationAltitudeFt` /
      `thrustReductionAltitudeFt` (1500 AAL, MSL when the elevation is known, rounded to 100 ft);
      `ThreatsQuestionStore` (`briefingThreats`, free-text answer noted, #166 rules) +
      `ThreatsQuestionPhrases` over the shared dialogue, raised only after the briefing's
      utterance has played; `MissedApproachRebrief` speaks the legs through the shared
      `MissedApproachLegsText`. Events `briefing.emergency`, `briefing.threats`; probe
      `briefing-takeoff-emergency`. **Unverified live** — the DFD MSA / EOSID tables on a real
      database and the free-text answer on the LAN engine in particular.
- [x] **Last-minute changes on the loadsheet** (#181, `feature/loadsheet-lmc`): pure
      `LmcEvaluator` (final `LoadsheetData` vs the live W&B's `CalculateFinal` at the check —
      no second model; verdicts `NoChange` / `WithinTolerance` / `RevisedLoadsheetRequired`
      against `flightData.lmcMaxPax` / `lmcMaxWeightKg` (ZFW and TOW) / `lmcMaxMacShift`; LAW
      from the final's trip fuel), `LoadsheetFormatter.FormatLmc` (the airline block, optional
      CGO/FUEL deltas and the captain's-authority caption) and a `REVISION` line on a revised
      final, `LoadsheetLmc` + `LmcDisposition` on the loadsheet snapshot, `LoadsheetService.Lmc`
      (once per cycle at boarding-complete when a final exists, on demand via `loadsheet.lmc` /
      the CHECK LMC button / "last minute change"; ACARS slot 03, never 01/02; revised final =
      EDNO +1 through the existing final path), `LmcRevisionStore` (`loadsheetRevision`, #166
      rules) + `LmcRevisionPhrases`, `LmcAnnouncer` (Speech; the within-tolerance reading under
      the number verifier; the beyond-tolerance figures ride in the question prompt so nothing
      talks over the question). Not modelled: adults vs children, a TRIM figure. Events
      `loadsheet.lmc`, `loadsheet.lmc.spoken`; probe `loadsheet-lmc`. **Unverified live** — a
      real no-show count against a manually issued early final in particular.
- [x] **Wind limits and runway condition** (#182, `feature/wind-limits-runway-condition`):
      Core `WindMath` / `WindComponents` (head/tail + crosswind, gust as a second pair, 360/000
      wrap, variable wind as the worst case; the destination weather watch's tailwind trigger
      consumes it), `AircraftLimitsOptions` (`aircraftLimits`: A320 demonstrated defaults —
      tailwind 15, crosswind 38, wet 33, RWYCC 5…1 = 25/20/15/10/5), `RunwayCondition` +
      `RunwayConditionStore` (Dry / Wet / RWYCC 5…1, per flight; Wet = calculator code 5 with
      the wet limit; no factor table because the ProSim LDR calculator takes the code),
      `WindLimitCheck` (gust-included, 5 kt amber band, spoken / summary / numbers), the
      `WindLimitRow` on the Takeoff and Landing pages, `WindLimitsVoiceFeature` ("wind check" /
      "runway condition", precedence 175), `WindLimitAdvisoryCore` + `WindLimitAdvisory`
      (once per approach, re-armed on a go-around), `BriefingFacts.WindLimits` + the
      `wind-limits` clause after the wind clause. Events `wind.check`, `wind.runway-condition`,
      `wind.limit-advisory`; probe `wind-limits-callout`. **Unverified live** — the gateway's
      `HdgDegT` as the true heading and the ProSim LDR response per condition code in particular.
- [x] **Fuel decision and holding-time advice** (#183, `feature/fuel-decision-holding`):
      `OfpData` fuel breakdown (`FuelTripKg` … `FuelDiscretionaryKg` from the SimBrief `fuel`
      node), `WxFacts.RawTaf` (SayIntentions cache + ActiveSky snapshot), Core `TafParser`
      (base / FM / BECMG applied, TEMPO / PROB worst case, SM and CAVOK), `FuelDecisionAdvisor`
      (`ArrivalOutlook` TAF-at-ETA else METAR; `LandingMinima` = briefed DH else cat 1; TS /
      marginal / below-minima minutes from `FuelOptions`; legality line), `HoldingTimeCalculator`
      + `HoldingEstimate`, `FuelOptions` (`fuel`: `decisionAdvice` off, `holdingBurnKgPerHour`
      2200, the three minutes), `FuelDecisionStore` (captain's question, once per cycle,
      `MarkApplied`) + `HoldingTimeStore`, Speech `FuelDecisionService` (precedence 15: the
      dispatch question after the OFP import on the ground, "fuel decision", "extra fuel {n}
      minutes | hundred | tonnes", "how long can we hold"; the yes raises the INIT override via
      `IEfbInitOverrides`, rounded up to 100) + `FuelDecisionPhrases`; `FuelCheckMonitor` records
      the holding estimate on each in-flight check; the Fuel page breakdown + holding + advice,
      the hero `Holding` item, the fact sheet lines. Events `fuel.decision`, `fuel.extraApplied`,
      `fuel.holdingAvailableMinutes`; probe `fuel-holding-time`. **Unverified live** — the TAF
      text the SI cache / ActiveSky snapshot really carry, and the override → refuel-target chain.
- [x] **Diversion workflow** (#184, `feature/diversion`): Core `DiversionStore` (active, new
      destination + name, reason, declared-at, the original destination, the FO's offers) whose
      Declare overlays `OfpStore` — `Current` = the plan with the new destination
      (`OfpDiversion.WithDiversion`: navlog, planned arrival runway, planned landing fuel and
      alternate dropped), `Planned` = as fetched; every destination consumer follows through the
      `Changed` edge it already observes (progress key, weather-card planner, weather watch
      baseline, briefing OFP tier, arrival-gate chain, fuel-check fallback, monitor strip).
      `FlightOptions` (`flight.diversionEnabled`), `FlightCommandHandlers` (`flight.divert`
      {icao, reason} / `flight.cancelDiversion`) over `IDiversionControl`, `IAcarsUplink` Core
      seam (Prosim), `DebriefFacts.Diverted/PlannedDestination/DiversionReason` from
      `flight.diverted` / `flight.diversionCancelled`, `LogbookFlight` fields + CSV columns, the
      `{diversion}` ATC template value + the "request diversion" catalogue entry; Speech
      `DiversionService` (precedence 145: phonetic / "alternate" / reason parse, the spoken
      offers, gate cancel, ACARS downlink slot 05 + the company's spoken reply); the
      `DiversionCard` on the OFP page and Flight Status. Events `flight.diverted`,
      `flight.diversionCancelled`, `company.diversion`; probe `flight-diversion`. **Unverified
      live** — the GSX gate chain's behaviour at the new airport and the restart case (the
      snapshot persists the effective OFP; the card is empty after a restart) in particular.
Ten packages, one branch and one GitHub issue each, branched from `feature/remote-mixer-agents`
(0.7.0-rc.12) because that branch was not yet on `main`. Every item is off by default and
**Unverified live** until flown; details in `CHANGELOG.md` under *0.8.0-rc.1* and *0.8.0-rc.2* (the two cross-package wires).

- [x] **ACARS movement messages, delay codes and on-time performance** (#185, package 6,
      `feature/acars-movement-messages`) — MVT AD/AA telex in RCVD MSGS slots 06/07, the
      `flight.punctuality` verdict against the OFP STD, the delay-code captain's question over
      `delay-codes.json` (99 on silence), DL line on the MVT, Logbook On time % + Delay column +
      five CSV columns, day-summary OTP sentence. Probes `acars-movement-message`,
      `delay-code-prompt`. Unverified live.
- [x] **Turbulence, cabin management and captain's PA prompts** (#186, package 7,
      `feature/turbulence-cabin-pa`) — pure `TurbulenceDetector` over acceleration.Y with the
      unit auto-calibrated at rest, Flight Status chip, seat-belt advice, purser "secure the
      cabin?" captain's question + secured/severe/back-to-normal reports, "captain, your PA"
      prompts with the script card, purser PAs (arm doors / doors to manual / prepare for
      landing). Probes `turbulence-seatbelt-advice`, `captain-pa-prompt`. Unverified live;
      the first flight's `turbulence.calibrated` event confirms the unit.
- [x] **Rejected takeoff and engine failure after V1** (#187, package 8, `feature/rto-efato`) —
      pure `RejectedTakeoffCore` (word or levers, the PM calls, the ECAM offer, "we're flying"
      refusal, logbook count), the `drill-engine-failure-after-v1` drill with the new trigger
      `window` and drill `sequencer` (`EfatoCore`: rudder / rotate / V2 / gear up / ECAM actions
      at 400 ft → ENG FAIL hand-over). Probes `takeoff-rto`, `takeoff-efato`. Unverified live.
- [x] **FO-side cockpit duties** (#188, package 9, `feature/fo-side-duties`, design-first) — baro
      follow (the FO follows the captain's STD / QNH, FCU flow), "QNH …" / "your side standard" /
      "your range forty" / "ND to arc" by voice, the read-only ADIRS / FMGC cross-check, all behind
      the four-name `FoSideDutiesGate`. Probes `fo-baro-follow`, `fo-efis-command`,
      `fo-cross-check`. Unverified live; the first flight proves the baro value input.
- [x] **Small wins** (#189, package 10, `feature/small-wins-nov`) — NOTAM highlights on the OFP
      page from SimBrief's JSON (`OfpNotam` / `NotamHighlighter`), step-climb advice from the
      navlog's altitude per fix (`StepClimbPlan` / `StepClimbAdvisor`, "request climb" with
      `{stepLevel}`), the FDP warning against the EASA ORO.FTL.205 table as data
      (`FtlTable` / `FdpCalculator`, Day page line + turnaround sentence). Probes
      `notam-highlights`, `step-climb-advice`, `fdp-warning`. Unverified live.


## Phase 11 — Cockpit switches and the vJoy relay (ADR-0015)

A Stream Deck on another PC asks the app for the things only the sim PC can do. Built on
`feature/cockpit-switches` on top of the November batch (0.8.0-rc.3 … rc.7; two-axis review
in rc.6, leak-valve lamp correction in rc.7), merged to `main` at 0.8.0-rc.8. **Unverified
live** until a flight confirms it.

- [x] **Cockpit switches** — Settings → Cockpit Switches: one row per `system.switches.S_*`
      dataref from ProSim's own catalogue (look, press mode, legends, lamp datarefs, colours,
      `showUnlitLegend`, `lowerLitAtZero`), the leak-measurement-valve preset, commands
      `cockpit.press` / `cockpit.set` (row ids only), `GET /api/controls`, `switches[]` on
      `/api/status`, the `ProsimWriteGate.ConfiguredSwitchAllowed` hook bounded to configured +
      catalogued `S_` names. Plugin **Cockpit Switch** key with Korry / toggle / knob / guarded
      faces. Probe `cockpit-press`. Unverified live.
- [x] **vJoy relay** — `inputRelay` (Settings → Setup), `VJoyInputRelay` in Sim,
      `input.pressView {name}` over named view rows, the Setup card with Check / Press; plugin
      **Camera View** key. Probe `input-vjoy` (watch). Unverified live.
- [x] Manual chapter 12, integration note `docs/integrations/cockpit-switches.md`, seven
      language packs.

## Phase 12 — November 2026 immersion batch

Six packages (#194–#199), one GitHub issue each, built sequentially on `release/0.8.0-rc.24` (the branch
checked out on the dev machine, per the branching rule). The theme: the First Officer as a
person — who they are today, what they say in the cruise, the walkaround, and the rare
non-normal that gives the ECAM dialogue a cause. New features default **off** and are
**Unverified live** until a flight confirms them.

- [x] **FO roster — a different First Officer each duty day** (#194, package 1): Core
      `FoRosterEntry` / `FoRosterFile` (parse of `fo-roster.json`, six seeded FOs),
      `FoRosterDraw` (never the previous id when the pool allows), `FoRosterService` +
      `IFoRosterService` (last-write-time reload, `Current` / `Draw` / `Pin` / `Release`,
      `fo-roster-state.json` beside `daystate.json` so a restart keeps the draw),
      `FoRosterTriggerCore` (the duty day id with day mode on, else the sim's local calendar
      day — `ISimLocalTime.LocalDate` from the new `LOCAL YEAR` / `LOCAL DAY OF YEAR` SimVars —
      at the first Preflight), `FoRosterChangeStore` (the "change First Officer now?" captain's
      question); `PersonaOptions.Confidence` + `PersonaRosterOptions` (`persona.roster.mode`
      off | daily | pinned, `gateIntro`); Speech `PersonaService.Effective` / `Fragment` with the
      confidence clause, `FoRosterVoiceFeature` (precedence 305: the triggers, the gate intro
      at Low priority, "who's flying with me today", "new first officer"), the FO voice through
      `RoleVoiceResolver`'s FirstOfficer branch (the roster FO's `provider:id` rides the
      voice-override slot so its provider is promoted); the Roster card on the FO Persona page
      with the four person fields greyed "overridden by the roster"; `FoName` on
      `DebriefFacts`, the logbook flight (+ CSV), the day leg (Duty Day pill). Events
      `persona.rosterDraw`, `persona.foOnDuty`, `persona.gateIntro`; probe
      `fo-roster-daily-draw`. **Unverified live** — the sim date SimVars, the voice promotion
      and the LLM-styled intro in particular.
- [x] **Cruise small talk (sterile-cockpit aware)** (#195, package 2,
      `feature/cruise-small-talk`): Speech `SmallTalkCore` (pure: cruise, above the sterile
      ceiling, no abnormal, no open captain's question, the quiet gap since any speech, three
      minutes clear of the next region fact, Moderate turbulence holds it; count =
      min(`smallTalk.maxPerFlight`, chattiness); the kind sequence drawn without repeats; one
      follow-up per exchange), `SmallTalkBank` (the floor lines and the four prompt families),
      `CruiseSmallTalkService` (30 s tick; model tier streamed through `StreamingNarrator`
      with the bank line as the takeover floor and the fact sheet as the allowed set, else the
      bank line restyled; Low priority `smalltalk.{kind}`; the Layover listen on the borrowed
      mic; the Offer through `SmallTalkOfferStore` + `SmallTalkOfferPhrases` and the purser's
      coffee line through `CabinCrewService.AnnounceAsync`), `RegionFactService.NextDueUtc`,
      Core `SolarPosition` + `ISimLocalTime.ZuluTimeOfDay` (`ZULU TIME`), `SmallTalkOptions`
      (`smallTalk`: enabled off, maxPerFlight 3, minQuietMinutes 8, kinds offer / view /
      layover / crew). Events `smalltalk.spoken`, `smalltalk.reply`; probe `cruise-small-talk`.
      **Unverified live** — the sun line's side and the layover listen on the LAN engine in
      particular.
- [x] **FO exterior walkaround** (#196, package 3, `feature/fo-walkaround`): Speech
      `WalkaroundCore` (pure: Idle → Departed → Reported / Abandoned → Done; arms on the EDGE
      into live + at the gate + parked + engines off + prep Complete, baselined on first
      observation; a refuel Called / Requested / Active or the aircraft no longer ready
      abandons; once per cycle, re-armed by the flight-cycle reset), `WalkaroundService`
      (1 s tick; "I'll do the walkaround" Low in the cockpit; `FoAvailabilityStore` away; the
      report through the upcalls' delivery — MECH press, INT latch or grace — in the new
      `SpeechRole.FirstOfficerOnInterphone`; the finding's outcome: deice → `DeiceRequestStore`
      Ask, ask → `WalkaroundRaiseStore` + `TechLogDialogueService.RaisePrefilledAsync`
      (confirmation kept), raise → the item directly), `WalkaroundRaisePhrases`; Core
      `FoAvailabilityStore` (the router skips features not declared
      `AvailableWhileFoAway` and answers the away line; the departure pump's refuel
      `PreHold`), `WalkaroundFinding` / `WalkaroundFindingsFile` / `WalkaroundFindingDraw` /
      `WalkaroundFindingBank` over `walkaround-findings.json` (fifteen seeded),
      `WalkaroundOptions` under `groundCrew.walkaround` (enabled off, 6–10 min, chance 0.15,
      allowNoGo off, onInterphone on). Events `walkaround.started` / `reported` / `abandoned`
      / `finding` / `techLogRaised`; probe `fo-walkaround`. **Unverified live** — the INT
      delivery in the FO voice, the refuel hold on the service board and the de-ice hand-off in
      particular.
- [x] **Scenario mode: scheduled non-normals** (#197, package 4, design-first, ADR-0018,
      `feature/scenario-mode`): the write path is the ProSim SDK failure API — the A322
      catalogue has no per-failure dataref, only the random-failure switches that stay
      untouched. Prosim `ProsimFailureGate` (failure NAMES: the catalogue's verified entries ∩
      `getFailures()`; no dataref path) + `SdkFailureInjector` (`ArmedFailure.Create` /
      `Reset` / `getArmedFailures`, on the live `SdkConnection`), Core `IFailureInjector`,
      `ScenarioOptions` (`scenario`: enabled off, perFlightChance 0.10, allowMajor off,
      takeoffScenarios off, minAltitudeFt 1500, showPlanned off), `ScenarioCatalogueBank` over
      `scenarios.json` (19 seeded, every one mapped to a shipped abnormal, all `verified:
      false` until the rig confirms the names), `ScenarioScheduler` (pure: the chance, the
      weighted pick — an open wear item doubles its entry — the phase and the moment, the
      safety floor), `ScenarioStateFile` (only Planned survives; Armed / Fired at load → one
      clear-all), `ScenarioStore` (STATUS row), `ScenarioDecisionStore` (continue / return /
      divert) + Speech `ScenarioDecisionPhrases`, `ScenarioService` (the one serialised
      `IScenarioControl`: announce → 3 s cancel window → write → verify; the fired edge from
      `FailureMonitor.FailureDetected`; the decision turn on the new `AbnormalEnded`; clear at
      the flight-cycle reset and at exit; "clear all failures" / "any failures planned"),
      commands `scenario.arm` / `clear` / `clearAll` / `listFailures`, the Scenarios card, the
      STATUS page SCENARIO row with CLEAR ALL, `DebriefFacts.Scenario`. Events `scenario.*`;
      probes `scenario-fires-and-detects`, `scenario-clear-on-exit`. **Unverified live** —
      the failure names, the SDK arm/verify semantics and the E/WD detection of an SDK-armed
      failure in particular.
- [x] **FO altitude from the PFD + transition reminders** (#198, package 5,
      `feature/fo-indicated-altitude`, owner request 2026-11-01): Core
      `ProsimDataRefNames.AltitudeIndicatedCaptain` / `AltitudeIndicatedFo`
      (`aircraft.altitude.captain` / `.FO`), `FlightDataSnapshot.IndicatedAltitude{Capt,Fo}Ft`
      + seat-mapped `IndicatedAltitudeFt` + `SpokenAltitudeFt` (the PFD, else the true altitude
      while the refs are unread); every spoken altitude (fact sheet, SI report, callouts,
      one-thousand-to-go, DA/MDA minima, cabin and purser gates) reads `SpokenAltitudeFt`;
      phase detection keeps `AltitudeFt`. Speech `TransitionReminderCore` (pure: climb past the
      DFD transition altitude on QNH → "Transition altitude. Standard, please."; descent past
      the DFD transition level on STD → "Transition level. QNH ‹digits›, please." from the
      destination card's METAR; one per crossing after the patience delay, disarmed when set in
      time, re-armed by the other side), `TransitionReminderService` (1 Hz; `DfdNavDataProvider`
      per OFP origin/destination pair; `Efis1BaroStdGate` seat-mapped; Normal priority
      `transition.reminder`), `TransitionReminderOptions` under `sop.transition` (enabled off,
      delaySeconds 30). Event `transition.reminder`; probe `transition-reminders`.
      **Unverified live** — the indicated refs' presence on 1.74b8 / 1.75.1 and the DFD's
      transition figures per airport in particular.

- [x] **Settings hub usability** (#199, package 6, `feature/settings-hub-usability`, owner
      request 2026-11-01, ADR-0010 amended): the rail and the content column are two scroll
      areas (`.settings-panel` at `.main`'s height, no more `position: sticky` without a cap);
      Web `SettingsSearch` (pure: the language pack's second-level blocks as cards, a titled
      third-level block as its own card, `BlockSections` for blocks not named after their
      section, `Locate` / `Build` / `Find` ranking rail labels then titles) +
      `SettingsSearchService` (per-language index, English overlaid by the language) behind a
      search box at the top of the rail; `SettingsNav` splits the one `settings/speech` route
      over three groups (`speech` / `flightDeck` / `crew`, `GroupFor` prefers the group that
      lists the item, `SpeechSections` is the union, `IsSpeechGroup` for the pillar notice);
      `SectionFoldStore` (scoped, the per-browser card folds via
      `prosimCompanion.settingsFolds` in localStorage) behind a chevron on every `Section`
      (`DefaultFolded`, `Id`) and *Collapse all / Expand all* in the heading; the Setup page
      reordered with its rarely used cards folded; twenty numeric knobs marked `Advanced`;
      breadcrumb links. Tests: `SettingsHubTests` (the group split, the index, the source
      scan of every sectioned page against the block table, the fold store). **Unverified
      live** — the rail's own scrolling on the sim PC's browser and the tablet in particular.
## Phase 11.5 — October 2026: radios, diagnostics, hardware, screen (0.8.0-rc.9 → rc.26)

Built between the public rc.8 and the November immersion batch, each on its own feature
branch, merged to `main` as 0.8.0-rc.23 (2026-10-31) and flown LKPR→EGLL on rc.24
(`CHANGELOG.md` holds the per-rc detail).

- [x] **Radios tile and the FO on the radios** (rc.9): the Radios tile on Flight Status
      (COM/NAV actives and standbys from ProSim, drag-ordered like the other tiles); **FO works
      the radios** (Voice First Officer → SayIntentions, off by default): the FO transmits
      requests, reads ATC back with the callsign, says stands and SID/STAR names as a crew
      would; courtesy words ("please", "thank you") no longer cost a "did you mean"; anti-ice
      calls answered; "runway in sight" acknowledged; one reminder on a silent checklist line.
- [x] **ECAM-style diagnostics pages** (ADR-0016, rc.10 → rc.14, owner design
      `docs/design/diagnostics/`): VOICE, SIM, GSX, REMOTE and STATUS pages drawn from one
      immutable `DiagnosticsSnapshot` (Core `DiagnosticsSnapshotService`, one
      `IDiagnosticsCollector` per pillar, `LatencyRegistry` / `RateRegistry`); the GSX page's
      aircraft is the owner's own A320 three-view with service lines that land on the doors
      and boxes that show the live GSX state; the GPU box is ProSim's external-power truth and
      a switch; the same snapshot is `GET /api/diagnostics/snapshot` and rides the support
      bundle. Manual chapter 13.
- [x] **Skalarki PANELS page** (ADR-0017, rc.15 → rc.17): the SkalarkiIO Profiler's SDK server
      (port 53000) read through `ProsimCompanion.Skalarki.Sdk`, the one assembly that
      references the user's SDK files, loaded in its own context; Settings → Hardware →
      Skalarki Panels (switch, SDK folder with the found-version line, Profiler address),
      board presence per zone, the hardware check that walks one control per board, LAMP TEST
      and HW RESET; the link is rebuilt only when a value it depends on changes.
- [x] **Catering door learned from GSX** (rc.18): `gsx.cateringDoor` = `auto` learns which
      door the caterer serves from the `SERVICE_n` toggles of the first catering, one value,
      not per airline.
- [x] **Screen & FOV** (rc.19 → rc.21, owner design 2026-10-28,
      `docs/plans/2026-10-28-fov-tool-design.md`): Settings → Screen & FOV takes the physical
      screens' size and distance, shows the life-size field of view they imply
      (`FovCalculator`), writes it into MSFS 2024's own saved pilot view with one button
      (`CamerasCfgEditor`, backup first; the Ctrl+Alt+1 custom camera, not VFRPilot), Multi
      Window rotations for side and overhead screens, a Developer Mode check and the ChasePlane
      caveat (ChasePlane overrides the camera). Manual chapter 14.
- [x] **Probe coverage** (rc.22): every open issue carries a probe in
      `docs/agents/verification-probes.json` (eight matched by text, not issue number).
- [x] **Main merge and the screenshot refresh** (rc.23): `main` fast-forwarded, every picture
      retaken by the rewritten CDP screenshot scripts (real waits, no virtual time).
- [x] **LKPR→EGLL flight fixes** (rc.25 / rc.26, #190–#193, #177, #139, #138, #172): V-speeds
      spoken as letters, taxi read-backs spelling every taxiway, the facility-prefixed arrival
      gate never selected at EGLL, "for FL70" on final, the minima confirm answer dropped as
      self-echo, the empty `daystate.json` at every start, the LLM briefing falling back to the
      template on its own numbers, the gate-monitor STD on the wrong sim date, taxi-out
      flipping during a tug push, "minimum safe altitude 40 feet" (MSA units).

## Phase 13 — The duty day and the leg boundary (1.0.0-rc.2, ADR-0019)

The owner's duty-day interview of 2026-11-02 wrote the expected process down
(`docs/decisions/ADR-0019-duty-day-and-leg-boundary.md`: one duty day = many legs; between two
legs the app shows TURNAROUND → AWAITING PLAN → PREFLIGHT; a leg begins when its OFP is loaded;
the day ends only by the pilot); `docs/testing/2026-11-02-duty-day-flow-audit.md` measured the
code and the EHAM turnaround recordings against it and filed #210–#223. All fourteen shipped in
1.0.0-rc.2, **none flown yet**:

- [x] The leg boundary beside the phase (#210): `LegBoundaryService` / `LegBoundaryStore`,
      `ILegBoundaryEvents.LegBegan`, the chip under the phase, the arrival monitor's big word,
      `leg.boundary` events; the FMS-cleared watcher (#211, `fms.cleared`).
- [x] A leg begins on its OFP (#212); Duty Day **on by default** (#216); one First Officer per
      sim calendar day (#219); the FO offers to end the day after ten minutes cold and dark
      (#217); the idle backstop counts from deboarding complete, default 300 min (#217);
      `DutyDaySignals.DayEnded` clears the snapshot, the departure cycle and the roster pin
      (#218); the debrief names the fuel and the tech-log entries and is exempt from the
      dialogue hold (#222).
- [x] A different plan at the stand resets everything the arrival resets
      (`FlightCycleReset` kind `NewPlan`, #213 / #221 / #223); the gate monitor's restart
      reset; the FMGC cross-check disarmed after deboarding; a leg's block time survives an
      in-flight restart; the GSX SimBrief reload never re-runs for the plan just flown.
- [x] A restart in a turnaround is visible (#220): the boundary state is the one snapshot part
      that persists across legs; the walkaround survives a restart; "Cabin's empty, captain."
      (#214); "the FMS still holds the previous flight plan" (#215).

## Phase 14 — Code review fix batch (1.0.0-rc.3)

A full read of the codebase on 2026-11-03 (`docs/reviews/2026-11-03/README.md`: eight area
reports, pathway maps per pillar, the state-store table, twenty redundancy families, the
improvement plan) found no dead subsystem, no layering violation and no write-safety gap, but
twelve defects. Tracking issue #224; one sub-issue each, fixed on `fix/code-review-2026-11-03`:

- [x] #225 trigger-slot NoConfirm duplicate race (a second jetway retract re-connected it);
      #230 the new-plan tracking-LVAR clear lost while MSFS is down; #226 the Home page's
      tune-note timer leak; #228 `FailureMonitor`'s silent bare catch; #229 "Good morning" from
      midnight in the cruise small talk; #231 `PushbackSuggestionService`'s loop dying silently;
      #232 the unread `speech.listeningTone` knob (deleted, migrated); #234 settings row editors
      that painted invalid cells but never blocked Save; #236 ninety-four UI texts shipped as
      English in the six other packs (translated; the pack guard now checks content);
      #227 / #233 / #235 the probe catalog (a probe on an event name no code emits, forty-three
      probes open on closed issues, `watch` probes never machine-evaluated, a catalog guard
      test).
- [x] Docs: this roadmap's missing phases, `ARCHITECTURE.md` (eleven projects, all nineteen
      ADRs, the HTTPS / Skalarki / mixer ports), `CONTEXT.md` glossary terms for every pillar
      added since October, the feature inventory, `parity-backlog.md` retired, the two design
      notes that lived in an untracked folder moved under `docs/`, every screenshot retaken.

## Phase 15 — Branch review fix batch (1.0.0-rc.4)

A two-axis review of the whole November branch on 2026-11-05 (`docs/reviews/2026-11-05/README.md`:
four standards reports, three spec reports, a services-and-loops model and a twelve-pathway
model) proposed seven fix packages; all seven are in rc.4, on `fix/branch-review-2026-11-05`:

- [x] P1 scenario mode runs on every leg and only where the catalogue allows (one roll per leg,
      the new-plan reset keeps a Planned plan, a refused arm spends the plan, the exit clear
      survives the module host's dispose, the startup clear-all waits for ProSim, the roll hold
      and the floor in every phase, `afterEvent` in `scenarios.json`).
- [x] P2 duty-day edges (ADR-0019 amendments): no day re-opens after the end of duty, the end
      keeps the plan id, boarding is the bar for the new-plan reset, the cross-check starts
      disarmed in a turnaround, End duty day on the Flight Status hero, the roster pins the FO
      from the moment they are the day's FO.
- [x] P3 one definition each: the reset kind travels with the event, GSX takes "new leg" from
      the leg boundary, the snapshot compares the plan identity, boarding evidence is one Core
      store, "flight live" is one helper.
- [x] P4 speech hygiene (first sentence, walkaround abandon reasons and outcome enum, named
      dialogue-hold exemptions, the radios' transmit gate, tokens and observed faults).
- [x] P5 standards sweep, P6 shared shapes (`JsonStateFile<T>`, `UserConfigFileBank<T>`, the
      interphone ring, the GSX departure reset, `ScenarioDecisionService`,
      `SmallTalkContextSource`), P7 verification debt (probes, the per-language pack guard, the
      mic clock seam, the transition reminder shell test, fifteen backfilled changelog sections).
- [ ] Still owed: shell tests for `CruiseSmallTalkService` and `GsxAutomationService`; a live
      recording of a restart after boarding; the owner's decision on the `fixed-unverified`
      probe state; the whole batch is **unflown**.

## Phase 16 — Voice package and the first-plan pushback fix (1.0.0-rc.5 – rc.6)

The owner's EGLL leg on rc.4 (2026-11-06) and the plan
`docs/plans/2026-11-07-voice-vocabulary-and-ground-crew.md`, all on `fix/branch-review-2026-11-05`:

- [x] The first plan of a departure cycle is adopted, never a new-leg reset — "commence ground
      services" before the OFP no longer clears the ground prep and flags a turnaround, so the
      beacon-orchestrated pushback arms (`NewPlanCycleReset.Decide`, `BeginNewLegCycle`,
      probe `gsx-first-plan-adopted`).
- [x] V1 every natural wording of a ground-service request (the verb × name grid, address
      stripping, every boarding wording relays to the cabin; probe `gsx-voice-phrase-grid`).
- [x] O2 free wording through the language model (`speech.intentTier` off | confirm | auto,
      the pick checked against the live vocabulary; probe `voice-intent-tier`).
- [x] V2 the pushback crew speaks (Core `PushbackStage`, the GSX tick's LVAR edges, the
      interphone script from the bridge to the hand signal, "brakes released" / "ready for
      pushback"; probe `pushback-crew-dialogue`).
- [x] V3 the fueller, the de-ice crew and the purser's boarding-complete line (probe
      `crew-lines-2026-11`).
- [ ] Rig steps (owner): ramp crew off in SayIntentions, GSX's own crew audio off; confirm
      `VEHICLE_PUSHBACK_STATE` 11 means "push complete" from the decision log. **Unflown.**

- [x] rc.6: the FO reads ATC back after its own calls again (#237) — SayIntentions fills the
      pilot's comms-history record with ATC's text 2–3 s late and `since_id` skipped it; the
      tracker holds the marker below a pending record and the monitor polls on the falling
      edge of `L:SIAI_COM1_RECEIVING` (probe `si-comms-history-cursor`).
- [x] rc.6: the beacon-orchestrated pushback asks ATC for push and start before it calls the
      GSX tug and hands ATC's direction to the pushback menu (Core `IPushClearanceRadio`,
      Speech `PushClearanceRadio`, sequencer step `AwaitingPushClearance`; probe
      `gsx-beacon-push-clearance`).

## Open items (after the code review, 2026-11-03)

Nothing on this roadmap is open as code. What remains:

**Verification** — one full sim-verified pass of every "Unverified live" marker: the whole of
Phase 13 (duty day, leg boundary), the Phase 12 features, the Phase 14 fixes (#225 and #230 in
particular), evaluated against the probe catalog per `docs/agents/flight-verification.md`.
Then the release per `docs/VERSIONING.md`.

**Review follow-ups** (the plan in `docs/reviews/2026-11-03/README.md` §9, in payoff order):
consolidate the test fakes (one dataref fake, one GSX API fake — **done 2026-12-08**:
`tests/ProsimCompanion.Core.Tests/Gsx/Fakes/FakeGsxRemoteApi.cs` replaced the ten private
`FakeGsxApi` copies, same tests, same names —, the existing
`FixedOptionsMonitor<T>`, a manual clock); Core `JsonStateFile<T>` for the seven copied
state-file savers and a Speech `GuardedTimer` for the twenty-one copied tick shells; the GSX
and Web small sets (one parked-at-stand predicate, one decision-log helper, one transient-note
timer, one weather-card tile); one sterile-cockpit predicate and one spoken-number parser;
pure cores for `LoadsheetService`, `FailureMonitor`, `GsxGateSelectionService`,
`SayIntentionsService`; moving the Speech-only engines (Day, Scenarios, Crew, Persona, Debrief,
Geo) out of Core; the five competing sources of truth (OFP diversion flag, cycle reset,
"boarding started", block times, sim session) each reduced to one.

**Settings coverage** — every section has a card (guard test
`EveryOptionSectionClass_IsBoundOnSomeRazorPage`). Property-level residue, each named in a
visible hint on its page: `speech.vadMinSpeechMs` / `vadPreRollMs` / `vadMaxUtteranceMs`;
the individual `sop` callout texts and thresholds, the other flow-monitor reminders and the
weather advisories; `commandApi.requireTokenOnLoopback`; `accents.overrides` (dictionary).
Twenty-two properties are still exempted in `OptionFieldCompletenessTests` as "no control yet"
and fifteen legacy fields have no `SettingsMigrator` step (listed in #232).

**Dropped 2026-10-08 (owner decision; listed in feature-inventory "Deliberately not carried
forward")**: WinRT speech recognition, per-checklist key/joystick prompts, walkaround skip
keystroke, GSX/Couatl restart on taxi-in, headless remote-control mode, the tablet EFB branch.
