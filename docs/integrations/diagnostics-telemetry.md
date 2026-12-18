# Diagnostics telemetry (session events)

Events added in 1.0.0-rc.19 (2026-12-15) after the two EFRO flights of 2026-12-14, where four
faults outside the app left nothing in the session log. They are **logging only**: no option,
no spoken line, no write to the aircraft. All are in the session JSONL (telemetry API,
diagnostics bundle); the two marked *log* also write an Information line to the app log.

| Event | When | Fields |
|---|---|---|
| `flight-sample` (new field) | every sample | `drs`: the open doors, e.g. `"1L 4L FWD-CGO"`; `""` = all closed; omitted while no door is known. The phase engine does not read it. |
| `door.changed` *log* | a ProSim door changed (all 11 doors, 1 s poll) | `door`, `open`, `source`: `app:GsxDoorService` when the app wrote that door to that state in the last 2.5 s, else `external` (pilot, ProSim pages, MCDU, GSX, another add-on). |
| `door.write` *log* | the app writes a door | `door`, `open`, `reason`, `ok` (the gateway accepted it), `service`. A write that is not followed by a `door.changed` did not take. |
| `jetway.state` | anything the app reads about the jetway or stairs changed | `state` (`connected` / `moving` / `disconnected`, from the two GSX service states), `jetway`, `stairs` (GSX service states), `jetwayLvar`, `stairsLvar`, `operateJetwaysLvar`, `operateStairsLvar`, `lastCommand` (`connect` / `retract`), `lastCommandService`, `lastCommandSource`, `lastCommandAtUtc`, `secondsSinceCommand`. |
| `view.pressed` *log* | about 1.2 s after an `input.pressView` press that vJoy accepted | `requested`, `before`, `after` (MSFS `CAMERA STATE`), `changed`, `status`, `paused`, `source`. Since 2026-12-19 also the sub-view, before and after: `subStateBefore` / `subStateAfter` (MSFS `CAMERA SUBSTATE`: 1 locked, 2 unlocked, 3 quickview, 4 smart, 5 instrument), `viewTypeBefore` / `viewTypeAfter` (`CAMERA VIEW TYPE AND INDEX:0`: 1 pilot, 2 instruments, 3 quickview, 4 quickview external, 5 view), `viewIndexBefore` / `viewIndexAfter` (`CAMERA VIEW TYPE AND INDEX:1`), `pitchBefore` / `pitchAfter` / `yawBefore` / `yawAfter` (`CAMERA GAMEPLAY PITCH YAW`, radians) and `lookChanged` (pitch or yaw moved more than 0.05 rad). `changed` is true when the camera state, the sub-state, the view type or the view index differs; a field MSFS gave no value for is left out and does not count. `lookChanged` is apart: a camera tool (ChasePlane) moves the camera without a change of the MSFS view, and a head tracker moves it without a press. Unverified live: which field moves on a given rig. |
| `si.com1-receiving` *log* | each edge of `L:SIAI_COM1_RECEIVING` or `L:SIAI_RADIO_PTT` (clear ↔ busy, fresh ↔ stale) | `lvar`, `value`, `stale`, `msSinceAtcText` (ms since the comms-history poll last saw a new ATC text; the time the poll saw it, not ATC's own time; omitted before the first one). |
| `si.radio-lvars-unreadable` *log* | once for each episode: SayIntentions on, a flight live, and one of the two L:vars has no trusted reading (the log has a WARN) | `receiving`, `ptt` (`ok` / `stale` / `no value yet` / `no subscription`). In this state the radio-clear gate holds nothing. |
| `sayintentions.request` / `readback` / `checkin` (new fields) | a transmission that went through the radio-clear gate | `receivingAtGateStart` (COM1_RECEIVING read 1 as the gate started), `receivingStale` (the gate had no trusted reading), `msSinceAtcText`, `gateWaitedForEdge` (the frequency was busy and the gate held until it cleared), beside `radioWaitMs` and `radioBusyAtTx`. Rows that did not transmit (`sent: false`, kind `none` / `dropped`) do not have them. |
| `speech.expired` (new fields) | a queued line ran out of time | `queuedMs`, `heldBy` (`rule:<name>` = the suppression rule that deferred it; `speech:<tag>` = the line that was spoken before the queue reached it), `started` (true when it was started and pre-empted), beside `reason`. Each deferral is its own `speech.deferred` event with the rule name in `reason`. |
| `speech.atc-wait` | a line that waited for ATC is let go (`sayIntentions.waitForAtcBeforeSpeaking`) | `priority`, `tag`, `text`, `waitedMs`, `outcome` (`released` = ATC finished; `max-wait` = 20 s ran out and the line was spoken over a busy frequency, the log has a WARN), `basis` (why it first waited: `lvar` = a signal read 1, `settle` = it read 1 less than 0.4 s before, `rise-window` = a new ATC text and the audio had not started, `text-estimate` = no readable signal, the text's length was the wait). Each deferral is also a `speech.deferred` with reason `atc-transmitting`. |
| `sayintentions.readback` (new field) | a read-back with the option on | `gatePreWait`: `rise-window` or `text-estimate` when the gate first waited for ATC's audio; omitted when it did not. `gateWaitedForEdge` false with `gatePreWait` `rise-window` = no audio came in 3 s. |
| `llm.model-check` *log* | each time the LLM endpoint becomes healthy (`trigger` `startup` the first time, `recovery` after) | `api`, `configured` (the model in the settings), `served` (the server's list: `/v1/models`, or `/api/tags` for Ollama), `isServed` (omitted when the list could not be read), `error`. One WARN for each configured name that is not in the list; the Diagnostics VOICE page shows `LLM MODEL NOT SERVED`. |
| `ofp.loaded` / `gsx-service` (new field) | as before | `dutyDayOpen`: a duty day was open at that moment. Omitted when no day exists at all (read it as "not open"). An `ofp.loaded` at start-up can be written before the day file is restored. |
| `sim.frozen-suspect` *log* | raise and cleared edge, per reason | `state` (`raised` / `cleared`), `reason`, `seconds`, `phase`, `fobKg`, `apuRunning`, `enginesRunning`, `paused` (MSFS pause flag), `simRate` (MSFS `SIMULATION RATE`). Reasons: `fuel-static` = APU or an engine running 5 min and the fuel on board did not move at all; `state-static` = powered and the whole flight-data sample bit-identical for 2 min. `state-static` can show at a quiet stand: read it beside `paused` and the fuel. |
| `asr.input-level` | once a minute while the capture device is open | `rmsDb`, `peakDb` (dBFS, -90 = silence), `frames`, `seconds`, `device`. Measured before the self-echo gate. |
| `asr.no-input` *log* | raise and cleared edge | `state`, `reason` (`no-frames` = the device delivered nothing; `digital-silence` = frames of zeros), `seconds`, `device`. Raised after 60 s of open capture with no signal at all; cleared by the first frame with signal. A closed microphone (paused, push-to-talk released) is not counted. |
| `voice.listening` *log* | the pilot's pause latch changed | `paused`, `source` (`streamdeck`, `api`, `web`, `voice-reset`, `command`, or the caller's `X-Source`). |
| `controlcheck.callout` | each callout of the captain's control check | `axis`, `zone` (`full+` / `full-` / `neutral`), `callout`, `dataref`, `normalised`, `raw` (the analog 0..1024 of the monitored side), `rawDataref`. |
| `controlcheck.sweep-step` | each step of the First Officer's own sweep | `dataref` (as authored), `written` (after the seat map), `target` (-1..+1), `raw` (0..1024), `rampMs`, `holdMs`, `inputDataref`, `inputBefore`, `inputAfter` — ProSim's normalised input of the written side, read back after the step. This is the evidence for which analog end is which direction. `targetInput` (2026-12-19) is the normalised input the step aims at: `target` has the sign of the raw analog, and ProSim reads the pitch analog the other way round (raw 1024 = input −1), so for pitch `targetInput` = −`target`; roll and rudder keep the sign. Compare `inputAfter` with `targetInput`. |
| `controlcheck.fctl-page` | the ECAM F/CTL page for the flight control check (`speech.fctlPageForControlCheck`) | `moment` (start / end), `action` (pressed / already-lit / not-lit / light-unknown / failed), `litBefore`, `litAfter` |
| `voice.question-unheard` | the FO asked a question and cannot hear the answer (`speech.questionHearingNote`) | `topic` (the question topic, or `techlog.confirm` / `techlog.rectify` / `ecam.confirm` / `minima.confirm`), `reason` (paused / no-input), `said` (the line; absent when nothing was said then), `noteDeferred` (true: listening is paused, the paused line waits 20 s), `delayed` + `waitedMs` (on the second event of a question: the paused line said after the wait, with no press of the listening toggle) |
| `voice.idle-absorbed` | idle words taken silently: courtesy or acknowledgement words within 30 s after the First Officer spoke or acted, or a one-word filler with a low speech probability | `text`, `kind` (courtesy / filler), `peakSpeechProb` (absent on an engine with no voice detector), `msSinceFoSpoke` |
| `fo.tune-correct-frequency` | the captain said "set the correct frequency" / "tune it" / "tune ground" | `heard`, `namedStation` (absent when no station was named), `station` + `assignedKhz` (the assignment; absent when none), `com1Khz` (before), `outcome` (Tuned / NotConnected / OutOfBand / Failed / Unverified / no-assignment / station-not-assigned), `said` |
| `cabin.cruise-query-unspoken` | the purser cruise query was not spoken (expired in the speech queue, or the cruise ended): no answer window, no acknowledgement | `outcome` (Expired / Dropped / Suppressed / ...), `phase` |
| `speech.stream-held` | a streamed narration waited between two sentences while a dialogue listened for the captain (written when it goes on) | `tag`, `heldMs`, `by` (dialogue-listening) |
| `gsx-deice-policy` *more values* | the captain put the de-icing question off ("de-icing later") | `verdict` = `deferred`, `source` = `voice`; `briefing.threats` gains `deiceLater` (true) on the answer that did it |
| `cabin.seatbelt-answer` | the captain's seat-belt words were taken | `kind` (declined / stated-on), `heard`, `said`, `sinceAdviceSec` (declined only) |
| `departure-airport-by-position` | on the ground the aircraft is not at the plan's origin but at another airport of the plan (once per change) | `planned` (the plan's origin), `used`, `plannedDistanceKm`, `distanceKm`, `phase` |
| `sayintentions.taxi-route-cleared` | SayIntentions sent a reading with no route points after a route was held (beside the `sayintentions.taxi-route` event with 0 points) | `previousRoute`, `previousPoints`, `gate`, `phase` |
| `loadsheet.revised-final` | a revised FINAL was sent | `edno`, `towKg`, `taxiFuelKg` (taken off now), `previousTaxiFuelKg`, `standBurnKg` (the part of the taxi fuel taken as burnt at the stand), `fuelKg`, `previousFuelKg`, `towBasis` |
| `company.loadsheet` (new fields) | the company's spoken loadsheet | `towKg`, `towBasis` (final-loadsheet / ramp-minus-taxi / ramp) beside `text`, `manual` |
| `subsystem-change` | one entry of the status store changed state | `name`, `from`, `to`, `reason`, `reconnects` (times this subsystem came back to Connected this run), `prosimReconnects`. The existing `subsystem-status` event (the whole map) is unchanged. |
| `arrival-gate-atc-match` | SayIntentions ATC named a gate while the pilot's own gate is queued, that gate has more than one stand at the destination, and ATC's gate is one of them | `pilotGate`, `atcGate`, `pilotStand`, `atcStand`, `phase`, `outcome` (`same-stand` = nothing to do, `asked` = the pilot is asked with both gates, `atc-preferred` = ATC's gate taken at once, `question-busy` = another gate question was open); after the question: `outcome` `answered-atc` / `answered-pilot` with `source` (`web`, `voice`, `default at taxi-in`). No event = the pilot's gate has one stand, or ATC's gate is none of its stands |
| `company.message` (new field) | the cruise company message | `gate` (the confirmed arrival gate the message named; absent when it said "Gate will be advised on arrival") beside `text` |
| `gsx-question` (new reason) | GSX's "Ice warning" offer with the app's de-icing question ended by timeout | `action` `de-icing offer`, `reason` starts with `left for the user` and has `timeout`. The captain's own no still gives `answered: No … the captain declined de-icing` |
| `setup.warning` | a set-up warning changed, was spoken or offered (option `prosim.warnMissingSetup`, off by default) | `kind` (`noSimbriefPilotId` / `noDutyDay`), `active`; by case `spoken` (the First Officer said the pilot-ID line), `offered` (the duty day question was raised), `dayStarted` + `source` (an accepted offer), `ofpLoaded`, `boarding`, `fmsPlan` |
| `day.start-offer` | the First Officer's "Shall I start the duty day?" was raised, answered or left | the captain's-question payloads: `prompt` when raised; `outcome` (`accepted` / `declined` / `unanswered`), `heard` |
| `tod-approaching` (new fields) | the top-of-descent moment | `fmsDistanceToGoNm` (ProSim's route distance when it is valid: not below 0.95 × the direct distance, not above 2 × + 60 nm), `minutesToTodOnFmsDistance` (the estimate on that distance, for comparison only). `method` and every other field are unchanged: the estimate stays on the direct distance |
| `controlcheck.neutral-check` | a First Officer sweep step returned a control to the centre | `dataref`, `written`, `inputDataref`, `inputAtWrite`, `inputFinal`, `waitedMs`, `rewritten`, `tolerance` (0.05), `result` (`neutral`, `neutral-after-wait`, `neutral-after-rewrite`, `not-neutral`, `no-reading`) |
| `fo.readback-left-to-checklist` | a stand-alone read-back ("minimums 187", "runway 27 right") was said while a checklist line waited and the line did not accept it; the read-back feature left it to the line (issue #205) | `kind` (altimeter / vspeeds / runway / minimums), `said`. No `fo.readback` follows; the line's `voice.unmatched` with `not-an-answer` does |

## What they answer

- **A door reopened** (2026-12-14, door 1L after the pushback sequence closed it): `door.write`
  shows every write of the app; a `door.changed … open: true, source: external` after it was
  not the app.
- **The jetway came back**: `jetway.state` after a `retract` shows whether GSX left
  `connected`, and `secondsSinceCommand` shows whether a second command went out. The app sends
  `OperateJetways` only while GSX reads the jetway connected and never twice inside the
  retraction latch; it cannot see a retraction someone else started while GSX still reads
  `connected`.
- **A view key did nothing**: `view.pressed … changed: false` with `paused: true` or a
  `sim.frozen-suspect` near it points at the sim, not the relay.
- **The First Officer stopped hearing**: `asr.no-input` (device), `voice.listening` (the
  pilot's latch) or neither (recognition server — see `asr.utterance`).
- **Panels or ProSim dropped out**: `subsystem-change` with `reconnects`. A Skalarki link the
  app is not part of (cockpit PC to sim PC) still does not show here.
- **GSX went to another stand than ATC said**: `gsx-gate-resolved` shows the stand and its
  `sources`; `arrival-gate-atc-match` shows whether ATC's gate was one of the stands of the
  pilot's gate and what was done.
- **A leg is not in the logbook**: no `day.started` before the `ofp.loaded` (its
  `dutyDayOpen` is false). With the warning option on, `setup.warning` kind `noDutyDay` and
  `day.start-offer` show that the pilot was told. `day.enabled` false in settings.json means
  no day opens by itself.
- **The control did not come back to the centre**: `controlcheck.neutral-check`. Every result
  `neutral-after-wait` means ProSim only reads the input a moment after the write.
- **Was the top-of-descent moment early or late**: compare `minutesToTod` and
  `minutesToTodOnFmsDistance` on `tod-approaching` with the time to the `phase-changed`
  Cruise → Descent. With SayIntentions ATC the descent began about 50 nm before the 3:1 point
  on 2026-10-31 and 2026-12-18, so the moment on the direct distance was the better one.
