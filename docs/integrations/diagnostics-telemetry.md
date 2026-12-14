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
| `view.pressed` *log* | about 1.2 s after an `input.pressView` press that vJoy accepted | `requested`, `before`, `after` (MSFS `CAMERA STATE`), `changed`, `status`, `paused`, `source`. Limit: `CAMERA STATE` tells cockpit from external from drone; a press between two views of the same kind reads `changed: false`. |
| `sim.frozen-suspect` *log* | raise and cleared edge, per reason | `state` (`raised` / `cleared`), `reason`, `seconds`, `phase`, `fobKg`, `apuRunning`, `enginesRunning`, `paused` (MSFS pause flag), `simRate` (MSFS `SIMULATION RATE`). Reasons: `fuel-static` = APU or an engine running 5 min and the fuel on board did not move at all; `state-static` = powered and the whole flight-data sample bit-identical for 2 min. `state-static` can show at a quiet stand: read it beside `paused` and the fuel. |
| `asr.input-level` | once a minute while the capture device is open | `rmsDb`, `peakDb` (dBFS, -90 = silence), `frames`, `seconds`, `device`. Measured before the self-echo gate. |
| `asr.no-input` *log* | raise and cleared edge | `state`, `reason` (`no-frames` = the device delivered nothing; `digital-silence` = frames of zeros), `seconds`, `device`. Raised after 60 s of open capture with no signal at all; cleared by the first frame with signal. A closed microphone (paused, push-to-talk released) is not counted. |
| `voice.listening` *log* | the pilot's pause latch changed | `paused`, `source` (`streamdeck`, `api`, `web`, `voice-reset`, `command`, or the caller's `X-Source`). |
| `controlcheck.callout` | each callout of the captain's control check | `axis`, `zone` (`full+` / `full-` / `neutral`), `callout`, `dataref`, `normalised`, `raw` (the analog 0..1024 of the monitored side), `rawDataref`. |
| `controlcheck.sweep-step` | each step of the First Officer's own sweep | `dataref` (as authored), `written` (after the seat map), `target` (-1..+1), `raw` (0..1024), `rampMs`, `holdMs`, `inputDataref`, `inputBefore`, `inputAfter` — ProSim's normalised input of the written side, read back after the step. This is the evidence for which analog end is which direction. |
| `controlcheck.fctl-page` | the ECAM F/CTL page for the flight control check (`speech.fctlPageForControlCheck`) | `moment` (start / end), `action` (pressed / already-lit / not-lit / light-unknown / failed), `litBefore`, `litAfter` |
| `voice.question-unheard` | the FO asked a question and cannot hear the answer (`speech.questionHearingNote`) | `topic` (the question topic, or `techlog.confirm` / `techlog.rectify`), `reason` (paused / no-input), `said` (the line, or null when the microphone line was already said in this episode) |
| `cabin.seatbelt-answer` | the captain's seat-belt words were taken | `kind` (declined / stated-on), `heard`, `said`, `sinceAdviceSec` (declined only) |
| `departure-airport-by-position` | on the ground the aircraft is not at the plan's origin but at another airport of the plan (once per change) | `planned` (the plan's origin), `used`, `plannedDistanceKm`, `distanceKm`, `phase` |
| `sayintentions.taxi-route-cleared` | SayIntentions sent a reading with no route points after a route was held (beside the `sayintentions.taxi-route` event with 0 points) | `previousRoute`, `previousPoints`, `gate`, `phase` |
| `loadsheet.revised-final` | a revised FINAL was sent | `edno`, `towKg`, `taxiFuelKg` (taken off now), `previousTaxiFuelKg`, `standBurnKg` (the part of the taxi fuel taken as burnt at the stand), `fuelKg`, `previousFuelKg`, `towBasis` |
| `company.loadsheet` (new fields) | the company's spoken loadsheet | `towKg`, `towBasis` (final-loadsheet / ramp-minus-taxi / ramp) beside `text`, `manual` |
| `subsystem-change` | one entry of the status store changed state | `name`, `from`, `to`, `reason`, `reconnects` (times this subsystem came back to Connected this run), `prosimReconnects`. The existing `subsystem-status` event (the whole map) is unchanged. |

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
