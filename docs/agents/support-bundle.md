# User diagnostics bundle and the support reducer

One button on the Logs page ("Export diagnostics") gives the user a zip that is complete,
consistent and safe to attach to a GitHub issue. One CLI (`reduce`) turns that zip into the
JSON the support pipeline feeds to an LLM step — using the **same** `DebriefFactExtractor`
the in-app debrief uses, so the two can never disagree.

## What the bundle contains

`ProsimCompanion-diagnostics-<utc yyyyMMdd-HHmmss>/` (one top-level folder):

| Path | Content |
|---|---|
| `manifest.json` | `{ bundleVersion: 1, createdUtc, appVersion, informationalVersion, commit, runtime, os, architecture, files: [{ path, bytes, sha256 }], truncated: [{ path, bytes, reason }] }`. The hash list is what `reduce` checks first — a mismatch means the file was edited or cut short. |
| `sessions/session-*.jsonl` | The newest N session event logs (`diagnostics.bundleSessionCount`, default 5, 1–20). Since 0.5.0 the first line of every file is `session-started` (or `session-rotated`) with `appVersion`, `commit`, `runtime`, `os`, `architecture`, `sessionFile`, `sampleIntervalSeconds`, `activeProfile`. Warning-and-above log events are mirrored in as `log.warning` / `log.error` / `log.fatal` (`logging.mirrorToSession`). |
| `logs/ProsimCompanion-<yyyyMMdd>.log` | The newest D daily CMTrace app logs (`diagnostics.bundleLogDays`, default 3, 1–14), every size-roll part of those days included. Each day's file carries the banner `ProsimCompanion <version> (<commit>) starting on <os> / <runtime>; session log <file>` at startup and on every session rotation. |
| `logs/ProsimCompanion-wire-<yyyyMMdd>.log` | Only when `diagnostics.includeWireTrace` (default off) — the GSX/gateway wire trace is large. One CMTrace line per frame: component = the channel (`GsxRemoteApi`, `Gateway`), message = `"<<" "<frame>"` (received) or `">>" "<frame>"` (sent) with every quote of the frame written `\"`; `"<<" (previous frame repeated N more times)` where repeats were folded. Since 2026-12-08 the GSX channel carries no base64: each `data:<mime>;base64,…` URI GSX inlines (menu icons, command icons, the SVGs in `statusHtml`) is written `data:<mime>(<n> bytes)` — in the trace only, the app parses the frame as received. The reducer reads the GSX channel into the report's `gsx` section. |
| `config/settings.json` | A **redacted** copy: any string property whose name contains `token`, `apiKey`, `api_key`, `secret`, `password`, `credential` or `bearer`, and any string value that looks like a credential (bearer header, JWT, 32+ hex, DPAPI blob, long opaque token) is replaced with `***REDACTED***`. Structure, booleans and numbers stay, so support can see which features were on. |
| `versions.txt` | The version banner plus which optional dependencies were present (the subsystem status store: ProSim / SimConnect / GSX …). |
| `diagnostics-snapshot.json` | Since 0.8.0-rc.10: the ECAM diagnostics snapshot at export time (`DiagnosticsSnapshot`: memo, the four pages with their nodes / links / gauges / readouts, the STATUS lists `cautions`, `inopSystems`, `degraded`, and `recent`). Enums are names (`"Caution"`), camelCase, nulls omitted. What the user saw on `/diagnostics` when they pressed Export. |
| `diagnostics-events.jsonl` | Since 0.8.0-rc.10: the STATUS page RECENT ring, one `{ atUtc, text, state }` per line, oldest first, at most 50. A change log (state edges), never a heartbeat. Not a session file although it is JSON lines; the reducer routes it by name. |
| `prosim-failures.json` | Since 1.0.0-rc.6 (issue #197), only when scenario mode has read ProSim's live failure list on this PC: a copy of `%LOCALAPPDATA%\ProsimCompanion\prosim-failures.json`, which the app overwrites on every successful read of the list (`getFailures()` — at ProSim connect and on `scenario.listFailures` / `GET /api/scenarios/failures`). `{ listedUtc, prosimVersion?, count, failures: [{ name, description?, domain?, groupName?, groupMember?, failureClass? }] }`, in ProSim's order, nulls omitted; `prosimVersion` is ProSim's `system.version` when the setup check had read it. It is the list the catalogue's `failureName`s in `config/scenarios.json` must be mapped against (the `scenario.failuresListed` event carries only the count and the unknown catalogue names). The reducer does not interpret it: one `bundle.notes` line says how many failures it holds. |

Never included: the web access token (it lives in settings.json and is redacted), the
user-editable content under `%LOCALAPPDATA%\ProsimCompanion\config\`, anything outside the
sessions/logs directories and the app settings file.

Size cap: 200 MB of source bytes. Over it, the oldest sessions are dropped first (the newest
is kept as long as possible), then the oldest logs; every drop is listed in
`manifest.truncated`.

The endpoint is `GET /api/diagnostics/bundle?sessions=5&days=3&wire=false`, gated exactly
like the telemetry API (`telemetryApi.enabled`; bearer token or the web-UI cookie), so the
page links to it directly with no token in the URL. The "Copy version" button beside it puts
the banner on the clipboard for the issue text.

## GSX capture (`tools/GsxProbe`)

Not part of a bundle: a separate, **read-only** console the owner runs on the sim PC for about a
minute, with MSFS, GSX and the aircraft loaded at a stand (see `tools/README.md` for the publish
and run lines). It answers "what does this GSX really send?" before a feature is built on it.
It writes two files beside the exe, `gsxprobe.log` (the timeline) and `gsxprobe.json`:

`{ tool, readOnly: true, sends: ["subscribe","state.get"], startedUtc, endedUtc, seconds, port, gsx, lvars, aircraft }`

- `gsx` (the Couatl Remote API; `{ connected: false, uri }` when GSX was not reachable):
  - `hello`: `protocol`, `engine`, `sim`, `gsxRunning`, `authRequired`, `capabilities` — these six and nothing else from the hello.
  - `snapshot`: `{ "<entry>": { type, shape? } }` for every top-level state entry. `shape` is the member tree two levels deep with JSON types (`"string"`, `"number"`, `"object{n}"`, `{ "$array": n, "$of": <shape of the first element> }`). Only `simbrief`, `startup`, `billing`, `operators` and `airline` keep their numbers and booleans. **Kept in full** (`value` in place of `shape`, data URIs shortened), since 2026-12-09: `parking`, `airport`, `gateProperties`, `menu`, `menuShown`, `message`, `state`, `stateText` — where GSX thinks the aircraft is and what it is showing; a parked aircraft may cause no patch, so the snapshot is the only place they appear. No other entry keeps text. `simbrief` (reload status) and `simBrief` (plan summary) are two entries.
  - `settings[]`: one row per GSX settings field — `tab`, `subtab`, `field` (GSX's key), `type`, `label`, the numeric bounds, `choices` for a choice, and `value` **only** for `toggle`, `range` and `choice`. Any other field that has a value says `valueKept: false` and its JSON type.
  - `handlerData`: per member (`aircraft`, `handler`, `airport`, `gate`, `simbrief`, …) the field names with their types, and `values` only for `aircraft.icaoType / handlerName / refueling / maxPassengers / isCargo`, `simbrief.callsign / icao_airline / flight_number / originICAO / destinationICAO / passengers` and of the gate its identity (`uiName`, `uiGateName`, `bglName`, `number`) and, since 2026-12-09, `activeMarsId` (the MARS sub-position, "L" / "R" or null), `lat`, `lon`, `heading`, `index`, `type`, `parkingSystem`, `radiusLeft`, `radiusRight` (manual p.207-208) — whichever of them GSX sends.
  - `startupSids[]`: `{ value, jsonType, source }` — the JSON type of `startup.sid` (audit finding GSX-A01).
  - `patchCounts`: `{ "<entry>": n }` for the listening time; `firstPatches`: the first patch of each entry, in full with every data URI written `data:<mime>(<n> bytes)` — except `settings` and `handlerData`, which are described as above.
  - `engineEvents[]`, `otherEvents` (count per topic).
  - `stateGet` (with `--state-get`): `{ answered, equalsSnapshotPlusPatches, differingEntries[] }` — names only.
  - `summary`: `documentedButMissing[]`, `notInTheManual[]`, `sidJsonType`, `settingsFields`, `settingsFieldsByType`; and for issue #44 ("GSX does not recognise our stand") `parkingRecognised` (the `parking` entry is a non-empty name AND `handlerData.gate` is there), `positionMenuShown` (`menuShown` is true and the menu title contains "Position"), `aircraft { lat, lon, hdg }`, `gate { lat, lon, hdg, activeMarsId, uiName }`, `distanceM` (great-circle metres between the two; GSX recognises a stand within its Distance Threshold, 25 m by default, manual p.50) and `headingDiffDeg`. The log has the same as `distance to GSX gate: N.N m, heading diff N°`.
- `lvars` (SimConnect; `simConnect: false` when MSFS was not running): `first` and `last` `{ "<LVAR>": value }`, `changes[]` `{ atUtc, lvar, from, to }`, `notDelivered[]`. The list is GSX's `SETTINGS_*` read-backs (manual p.108), every LVAR in `GsxLvarNames`, both de-ice state names and the cargo exit pairs. An LVAR GSX never wrote reads 0. The `SET_*` LVARs are inputs and are not read.
- `aircraft` (SimConnect, since 2026-12-09): `first` and `last` of `PLANE LATITUDE`, `PLANE LONGITUDE` (degrees), `PLANE HEADING DEGREES TRUE`, `SIM ON GROUND`, `GROUND VELOCITY` (knots) — read once a second in the same read-only loop, changes in `lvars.changes[]`.

**Safe to share.** The tool cannot change GSX: its send path knows two frames (`subscribe`,
`state.get` — GSX manual 4.1.2 p.270 §7, p.280 §10) and refuses any other, and its SimConnect
side only requests values. The capture holds no text-type setting value (so no SimBrief
username and no path), no free text from the flight plan or the aircraft (route, titles, names),
no token and nothing about pairing. It does hold: GSX's setting names, labels, switch / number /
choice values and option lists (the audio device choosers are choices, so device names are in
it), the callsign, airline, flight number, origin, destination and passenger count GSX has
loaded, the gate's name, position and heading, the airport, the aircraft's own position, and menu / message text that was on screen (in the snapshot, and while it listened). Tests:
`tests/ProsimCompanion.Core.Tests/GsxProbe/GsxProbeTests.cs`.

## Running the reducer

```
dotnet run --project tools/ProsimCompanion.Reduce -- --bundle <zip|folder> [--out report.json] [--probes <catalog.json>] [--max-kb 60]
```

Publish for the n8n host with `dotnet publish tools/ProsimCompanion.Reduce -r linux-x64`
(Core is plain net10.0; the app itself stays Windows-only). Exit codes: `0` report written,
`1` usage error, `2` bundle refused with the reason on stderr — SHA-256 mismatch, an entry
escaping the extraction root, an extension other than `.jsonl/.log/.json/.txt`, a single
entry over 512 MB, or more than 500 entries. A bare folder (no manifest) is scanned instead
and `bundle.hashesVerified` is `false`.

Every path (`--bundle`, `--out`, `--probes`) must be below the working folder or the system
temp folder; any other path is a usage error (exit `1`, "path refused"). The command line is
outside input on the support host, so the tool does not follow it to an arbitrary file. Run
the tool from the folder that holds the bundle — with `dotnet run`, give `--project` the full
path of `tools/ProsimCompanion.Reduce`. The bundle, the probe catalog and the folder for
`--out` must exist: the tool finds each on disk from the allowed folder down and uses that
entry, never the typed text. Line breaks are removed from all text the tool echoes to the
console.

The probe catalog is embedded in the build; `--probes` points at a newer copy of
`docs/agents/verification-probes.json` when the pipeline is ahead of the release.

## Report JSON

Compact JSON, camelCase. Top level: `{ bundle, sessions, restarts, unattributedLogClusters, probes, forLlm }`, plus `health` and `gsx` when the bundle carries their files.

- `bundle`: `{ source: "zip"|"folder", folder, createdUtc, appVersion, commit, fileCount, sessionFileCount, logFileCount, hashesVerified, truncated[], notes[] }`. `notes` records every trim step applied.
- `sessions[]` (oldest first):
  - `file`, `firstEvent`, `lastEvent`, `eventCount`, `endedCleanly` (a `session-ended` was seen).
  - `header`: `{ status: "session-started"|"session-rotated"|"unversioned", appVersion, commit, runtime, os, architecture, sampleIntervalSeconds, activeProfile }` — the build canary; `unversioned` means a pre-0.5.0 build.
  - `facts`: the `DebriefFacts` record exactly as the app extracts it (block/flight minutes, lift-off IAS, touchdown GS, gates, callouts, checklists, abnormals, route …).
  - `phaseTimeline[]`: `{ at, from, to, rule, reason }` per `phase-changed`.
  - `samples`: `{ rawSamples, points[{ t, ph, alt, ias, vs, ra, gs }], alt|ias|vs|ra: { min, minAt, max, maxAt } }`. One point per 30 s while airborne, per 5 s in TakeoffRoll / InitialClimb / Approach / LandingRollout, none otherwise. Raw samples are never emitted.
  - `eventsByType`: `{ "<type>": count }`; `eventsByTypePerPhase`: `{ "<phase>": { "<type>": count } }`.
  - `logEvents[]` (from the mirrored `log.*` events) and `cmTraceEvents[]` (from the CMTrace files, attributed by time range — the fallback, filled ONLY when the session carries no mirrored events: mirroring off or a build that predates it; never both, so a warning is listed once): `{ level, component, pattern, count, firstSeen, lastSeen, phase, example, exceptionType }`. `pattern` is the message with digits, GUIDs and opaque ids (Blazor circuit ids, Kestrel connection/request ids) replaced by `#`, so one fault is one row with a count. `logSource` says which stream filled them (`session`, `cmtrace`, `none`).
  - `gaps[]`: `{ from, to, seconds, beforeType, afterType }` — more than 30 s between consecutive events while the flight was live (between the first and last `flight-sample`).
  - `voiceUnmatched`: `{ total, suppressed, candidates[{ text, count, contexts[], lastHeard }] }` — the `voice.unmatched` events (issue #112) folded into command candidates: phrases heard 2+ times, most frequent first, at most 10; `suppressed` counts the sterile-phase absorptions, which are never listed. `total` 0 with the feature on means the FO understood everything (or `speech.trackUnmatched` is off).
- `health` (absent when the bundle predates 0.8.0-rc.10, which the LLM step reads as "unknown", not "healthy"): `{ cautions[{ system, title, severity, actions[], raisedUtc }], inop[], degraded[], lastSnapshotUtc, abnormalNodes: { "<page>.<node>": "<State> <value> (<detail>)" }, recent[{ atUtc, text, state }], notes[] }` from `diagnostics-snapshot.json` and `diagnostics-events.jsonl`. `abnormalNodes` lists every node that was not green or "- - -" so "which box was amber" is one lookup; `recent` is the newest 24 lines, oldest first. An unreadable file is a note, never a refusal.
- `gsx` (since 2026-12-08; **absent** when the bundle has no wire trace — it is off by default — or the trace has no GSX frame, which the LLM step reads as "no evidence", not "nothing happened"): the GSX channel of `logs/ProsimCompanion-wire-*.log` reduced by `GsxWireReducer`. All times UTC. Frame shapes are the Couatl Remote API v2's (GSX manual 4.1.2 pp. 269–282).
  - `firstFrame`, `lastFrame`, `framesSent`, `framesReceived`, `repeatedFramesFolded` (frames the trace writer folded into "repeated N more times").
  - `hellos[]`: `{ at, protocol, gsxRunning, authRequired, capabilities[] }` — one per connection (the newest 20).
  - `verbs`: `{ "<verb>": { sent, results: { "<code>": count } } }` — every command the app sent, answers by result code (`ok`, or the error code: `not_found`, `disabled`, `unknown_verb` …). `sent` minus the sum of `results` = unanswered.
  - `commandsWithoutResult[]`: `{ at, id, verb, args }` — a command the trace never shows a result for (client timeout, socket dropped, or the trace ended first); the first 20.
  - `snapshots` (count) and `patchesByStateEntry`: `{ "<entry>": count }` — how often GSX replaced each top-level state entry (`services`, `menu`, `menuShown` …).
  - `unknownStateEntries`: `{ "<entry>": count }` — state entries in a snapshot or patch that the manual does not document (p.270-271 §8, p.273 §8.6). Empty is the normal case; anything here is GSX sending something new. Case matters: `simbrief` and `simBrief` are both documented.
  - `engineEvents[]`: `{ at, gsxRunning, restarting }` (the first 20), `startupEvents` (count), `otherEvents`: `{ "<topic>": count }`.
  - `startupSids[]`: `{ at, value, jsonType: "number"|"string"|…, source: "snapshot"|"patch"|"event" }` — one row per CHANGE of `startup.sid`, with the JSON type GSX used. This is the direct answer to audit finding GSX-A01 (is the sid a number?) and shows every engine restart the trace covers.
  - `gateSelectWarnings[]`: `{ at, args, gate, warnings[] }` — an accepted `gate.select` whose payload carried warnings, e.g. `too_small` (p.276 §8.14).
  - `notes[]`: frames that did not parse (a line cut at a size roll), results for commands sent before the trace began, list caps applied.
  The section is small (counts and capped lists) and is never trimmed. Probes do not evaluate it by machine — a probe that names `wire` among its sources says in its checks which `gsx` field answers it.
- `restarts[]`: `{ previousFile, file, previousLastEvent, previousLastType, startedAt }` — a session that began while the previous one never recorded `session-ended`.
- `unattributedLogClusters[]`: CMTrace warnings/errors that fall in no session's time range.
- `probes`: `{ "<probe id>": { kind, issue, state, verdict: "pass"|"fail"|"untested"|"watch", evidence[], matches?, violations? } }` for every assert-present, assert-absent or watch probe with a `machine` block (see the catalog's `machine` field for the four kinds: `signature`, `required-fields`, `duplicate-within`, `consecutive-duplicates`). Evidence quotes the matching lines (at most 5). A **watch** probe is counted, never judged (issue #235; before it, its block was skipped and the probe handed to the LLM step as if it had none): verdict `watch`, `matches` = the events or log hits the block selected, `violations` = those missing a required field or repeating within the window; the evidence is one summary line (`watch: 3 'cockpit.press' event(s), 1 violation(s)`) followed by the violations, or by the quoted hits for a signature; zero events is `matches: 0`, not `untested`. `matches`/`violations` are omitted on pass/fail probes. `required-fields` takes two optional refinements: `where` (`{ "<path>": "<text>" }` — only events whose payload reads that text at the path are checked; none matching = `untested`) and `fieldsWhenPresent` (`{ "<path>": ["<field>", …] }` — the fields are required only on events that carry a non-null value at the path, for events that fill in edge by edge such as `flight-times`). Since 2026-10-10 `where` is honoured by every session-event kind — `duplicate-within`, `consecutive-duplicates`, and a `signature` with `source: session` (`contains` may then be `""`: the filter alone selects the events, e.g. a `phase-changed` with `previous`/`current`/`snapshot.pushback`). Booleans and numbers compare as their JSON text (`"true"`). Every evidence stamp is printed in **UTC** (`…Z`): session events are UTC already, CMTrace lines carry the sim PC's local offset (`+660`) and are converted, as are the `cmTraceEvents[]`/`unattributedLogClusters[]` timestamps — before this the two streams read eleven hours apart (ticket t-20261010-0726).
- Both `probes` entries and `forLlm[]` entries carry `alsoIssues: [n, …]` when the catalog probe decides more than one GitHub issue (omitted otherwise).
- `forLlm[]`: every other probe, text untouched: `{ id, issue, state, kind, sources, checks[], notes }`. The LLM step evaluates these.

### Size budget

`--max-kb` (default 60) trims in this order: `eventsByTypePerPhase` removed, `eventsByType`
cut to the 20 most frequent types, sample points thinned by half repeatedly. The probe text
under `forLlm` is never trimmed (by contract) and with the full catalog is about 80 KB on
its own — so a whole document under 60 KB needs `--probes` pointed at a reduced catalog
(e.g. only `open` probes), or a larger `--max-kb`; the final `bundle.notes` entry says how
much of the document is static probe text when that happens.
