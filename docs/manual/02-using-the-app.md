# Using the app

## Desktop shell & tray

The desktop window shows subsystem connection states and the web-server card (port, LAN
binding, access token, QR). Minimizing hides the window to the **system tray**; double-click
the tray icon (or *Show Window*) to bring it back, *Open Web UI* to jump to the browser,
*Exit* to quit. Closing the window exits the app. Starting the app twice just brings the
running instance's window to the front.

## Web UI tour

The web UI is laid out like an electronic flight bag. The **header** carries the aircraft type
and registration (from the OFP), the flight number and the SIM/UTC clock on split-flap
displays, and the logo of your theme if you added one (Settings → Setup → Appearance & Units). Home cockpits
that never touch the
INT/RAD switch can add a **NEXT SERVICE** button to the header (Settings → Setup → Appearance & Units): it
names the next departure service, why it is holding, and calls it on a click — on every page.
The cockpit switch itself is the **Hardware next-service button** (Settings → Ground Services → Departure Services): turn it off when your panel or audio bridge keys the interphone mic on
INT, or pick another switch with **Trigger switch** — see [chapter 20](20-gsx-settings.md).

![Header with the NEXT SERVICE button](../img/header-next-service.png)

The **mic pill** in the header (READY, LISTENING with a pulsing dot, or PAUSED) opens the
**Voice Reference** on any page: every phrase
the First Officer, the ground crew, the purser and SayIntentions ATC understand, on five tabs
(FO · Ground · Cabin · ATC · Lists). Each row shows the phrase and its alternatives, what
happens and what the crew says back; badges mark phrases that need the FO as pilot flying,
INT or CAB on the audio panel, a flight phase, a value, or that open a dialogue. The head shows
whether the FO is listening and which PTT key or button is bound; the search box filters every
tab. The list is built from what the recognizer actually listens for right now, so a
switched-off feature shows dimmed with the setting that turns it on.

![Voice Reference drawer](../img/voice-reference.png)

The **sidebar** on the left lists the
flight pages in flight order with Settings and, under it, Diagnostics pinned at the bottom;
on a phone it becomes a scrolling icon strip. The **footer** shows the ProSim, SimConnect and
GSX connections, the two voice services (ASR is the speech recognition, TTS the voice), a
Mixer and a Skalarki dot when those are switched on, the licence link and the running version.

| Page | What it does |
|---|---|
| **Flight Status** | Route hero with two weather cards (local weather / weather at destination: sky graphic, wind, visibility, ceiling, temperature, QNH, ATIS letter, METAR time), a LIGHT / MODERATE / SEVERE TURBULENCE chip beside the phase while the ride is rough, a TURNAROUND / AWAITING PLAN chip beside the phase during a turnaround (deboarding complete, then the FMS cleared; it goes when the next OFP lands — the leg boundary, a separate state from the flight phase) and the **Captain's PA** script card when the FO has prompted your announcement (both under Settings → Voice & Crew → Cabin Crew), the **End duty day** button beside the phase while a duty day is open (at the gate and after on-blocks; not from the pushback to the taxi in), the gate monitor strip (Gate Closed → Gate Open → Boarding → Final Call → Gate Closed, with the passenger count and the STD countdown) and its **Pop out** button, the live ground speed / altitude / vertical speed / heading / fuel figures, the distance row (to go, flown, ETA, top of descent — direct distances, see the Flight Monitor notes below), the **Radios** tile (COM1 active and standby beside the frequency SayIntentions ATC expects — ON FREQUENCY / WRONG FREQUENCY, and a grey NEW FREQUENCY for the first 60 s after ATC gave a new frequency — with a Tune button and the local airport's stations as tap-to-tune chips, standby-then-swap through ProSim datarefs; the last ATC line underneath) and the **Diversion** card (when Diversion is switched on), the flight sequence with the phase-engine controls, then the Sim/App/GSX/Services cards with state pills. **Edit layout** lets you drag the tiles into your own order (see below). Final-call thresholds, the weather refresh cadence and the top-of-descent notice live under Settings → Setup → Appearance & Units → Flight Status card |
| **Flight Monitor** (pop-out) | A second-monitor board opened from the gate strip's Pop out button (or at `/monitor`) — see below |
| **INIT** | MCDU-style OFP display: fetch the SimBrief OFP, per-field overrides (ZFW, fuel, pax, cargo) with **CLEAR OVERRIDES**, SYNC TO FMS, confirm fuel (orders the fuel truck — unless the fuel on board already meets the figure, then it answers "Refueling is not needed" and no truck comes), two resets: **RESET FLIGHT (SOFT)** restarts the leg on the same OFP (overrides and loadsheet cycle only), **UNLOAD OFP (FULL)** clears the plan from the ProSim EFB — seat map, pax, planned fuel and cargo, loadsheets — and resets the flight cycle so nothing is called until you fetch a new OFP; both need a second press within 3 s; the **MCDU CHECK** card: the FO opens each MCDU page, compares it with the plan and reports (voice: *"check the box"*; shown while the FO's MCDU work is on, Settings → Flight Deck → MCDU & FO Duties) |
| **OFP** | Flight-plan hero, arrival-gate assignment, weather (METAR/TAF/ATIS), **NOTAM highlights** (runway / taxiway closures, ILS, lighting, PAPI and displaced-threshold NOTAMs from the plan — the full list stays on your SimBrief briefing), pushback-direction Korry buttons, de-ice holdover card; the **Diversion** card (Settings → Before Flight → Flight Plan (OFP) → Diversion, off by default): "Divert to {alternate}" or an ICAO and a reason, then the new destination, the FO's offers and Cancel — the whole app follows the new destination |
| **Loadsheet** | Prelim/final loadsheets with per-weight MAC envelope brackets, manual STD, resend/reset; the **last-minute change** block under the final (Settings → Before Flight → Loadsheet & Fuel → Last-Minute Changes, off by default): the load aboard against the final, checked once per departure when the doors close or the pushback begins (or when boarding completes, if the final was issued before boarding ended), applied by hand within the tolerances, a revised final (EDNO +1) or "flown on captain's authority" beyond them; **CHECK LMC** checks at any time |
| **W&B** | Aircraft silhouette with doors and pax/cargo totals, weight summary bars, the CG envelope chart with valid MAC ranges, loading breakdown, passenger manifest, SIMULATE |
| **Fuel** | Fuel summary with capacity bar and delta, tank breakdown; the **Fuel Plan & Holding** card: the SimBrief breakdown (taxi, trip, contingency, alternate, final reserve, holding, extra, discretionary, block), the **holding available** after the last fuel check, and the FO's fuel decision with what was added to the block |
| **Fuel Log** | The paper OFP's fuel column: plan vs actual at your point on the navlog, estimated landing fuel, a burn chart, the waypoint table that fills in as you pass each fix, and the First Officer's spoken fuel checks — see below |
| **Performance** | Takeoff and Landing switch — airport/runway card with runway chips, runway diagram and wind components, weather, aircraft config, FMGC figures, FMS PERF uplink; a **wind row** on both pages judges the components (gust included) against your aircraft limits (Settings → Flight Deck → Placards, Limits & Approach Gates → Wind and Runway Limits) — green within limits, amber within 5 kt, red beyond; the Landing page's condition strip (Dry / Wet / RWYCC 5…1) feeds the calculator, picks the crosswind limit and is remembered for the flight |
| **Checklists** | ECAM-style interactive checklists with a completion bar and the checklist sequence rail (visual runner; the voice FO runs beside it) |
| **Tech Log** | The MEL & tech log: the open defects of your aircraft — see [chapter 21](21-duty-day-logbook-company.md) |
| **Logbook** | Your flights: totals (flights, block hours, landings, stable-approach rate, average touchdown rate), the touchdown-rate trend, a table you can sort by any column, the detail of one flight (times, runways, touchdown rate / speed / pitch, bounces, abnormals), delete (two clicks) and **Export CSV** — see below |
| **Duty Day** | The multi-leg company day with its legs timeline — see [chapter 21](21-duty-day-logbook-company.md) |
| **Settings** | Everything you configure, on one rail (below) |
| **Diagnostics** | The ECAM-style system pages: what the app is doing and which link is unhappy; a badge on the sidebar entry counts the cautions — see [chapter 13](13-diagnostics.md) |

### Arranging the Flight Status tiles

The seven tiles on Flight Status (the route hero, Radios, Flight sequence, Sim, App, GSX, Services)
can be put in any order. Click **Edit layout** at the top right of the page: every tile gets
a grip (⠿) and two arrows. Drag a tile — grab it anywhere with the mouse, or press and hold it
with a finger, then move — and drop it on another tile: the tile under it lights up, and the
two trade places. Or use the arrows
to move it one place. **Reset layout** puts the default order back; **Done** locks the page
again. Outside edit mode nothing moves, so a touch on a tablet never rearranges the page by
accident. The order is saved the moment you drop and is the same on every device that opens
the app. Tiles that
share a row stretch to fill it, so a reordered row never leaves a gap; on a narrow screen
the tiles stack in the same order. Settings → Setup → Appearance & Units → Flight Status card
shows the saved order and has the same Reset.

### The Flight Monitor window

**Pop out** on the Flight Status gate strip opens the Flight Monitor in its own browser window
(drag it to a second monitor, or open `/monitor` on the iPad). It is one fixed 1920×1080
picture that scales as a whole to the window, so nothing ever overlaps whatever the size or
shape. It changes face with the flight:

| Mode | When | What it shows |
|---|---|---|
| **Gate monitor** | at the stand | your airline logo (Settings → Setup → Appearance & Units → Airline logos, matched to the OFP's airline code), flight number, route with airport names, the gate, the big state word (GATE CLOSED / GATE OPEN / BOARDING / FINAL CALL / GATE CLOSED), the passenger bar, EET / fuel / STD countdown / ETA, the doors (1L, the catering door 1R or 4R as set in Settings → Ground Services → Doors, Jetway & Equipment → **Catering door**, the forward, aft and bulk cargo doors, and each other door that is open), jetway and GPU, the ground-services lamps, the local and destination weather cards, the flight sequence strip |
| **Flight monitor** | pushback → landing | the phase as the big word (PUSHBACK AND START, CLIMB, CRUISE…), the cruise level, the route strip (below), elapsed time, distance to go, off-blocks time and ETA, minutes to top of descent, ground speed / altitude / vertical speed / heading, gear / flaps / seat-belt signs / beacon (the GEAR lamp is as the A320 gear indication: dark with the gear up and locked, red while a leg is in transit or not locked, green with all three legs down and locked); the local weather card follows the aircraft (destination from descent, the alternate on the second card) |
| **Arrival monitor** | taxi-in → shutdown | TAXI IN / ON BLOCKS / DEBOARDING / TURNAROUND / AWAITING PLAN (ARRIVED only while the leg state is not known), the arrival gate, the deboarding bar, block-in time, block and flight times, doors, GPU and the arrival services |

The header clock is sim time. The footer dots are the real ProSim / SimConnect / GSX connections.
A radio line shows COM1 against the frequency SayIntentions ATC expects, with **ON FREQ** or
**WRONG FREQ**. After a hand-off it shows a grey **NEW FREQ** until you tune, and **WRONG
FREQ** only when the wait of the First Officer's wrong-frequency report has passed (60 s as
shipped). After a diversion the caption under the route strip adds **DIVERSION — was**
and the planned destination.

**The route strip and the distance figures.** In flight the bar becomes a route strip: a
straight line from the origin (left dot) to the destination (right dot), with the aircraft
marker on it. The line is the great circle — the shortest way between the two airports. The
marker always rides the line and points at the destination, however far the real route is
from the direct one; the gold **T/D EST** tick is the estimated top of descent. Beside it:

- **TO GO … NM DIRECT** — the straight-line distance to the destination. It is *not* the
  distance along your route, so it reads short when the route has a dog-leg.
- **ETA … GS** — when you reach the destination at the present ground speed. **ETA … PLAN**
  means the planned time instead (takeoff plus the OFP enroute time) — the app shows that on
  the ground and whenever it has no position.
- **T/D … MIN EST** — minutes to the top of descent, estimated with the 3:1 rule (three miles
  for every thousand feet between your cruise level and the destination elevation). It is an
  estimate and it errs early; your FMS is the authority.

The caption under the strip says where the figures come from: *Great-circle direct · from
position*, or *Time-based* when the app has no aircraft position or could not locate the
airports. Airport positions come from ProSim's own airport data, or from your Navigraph
database (Settings → Setup → Connections, card **Nav Data**) when ProSim has none. With neither, everything still works on the
time-based values. The same figures are on a small row under the telemetry on Flight Status.


The aircraft on the strip is a plain top-down outline that turns with your track. The clock
top-right is a split-flap display like the header's (amber on black in every theme; it flips
only if **Split-flap animation** is on in Settings → Setup → Appearance & Units). Each weather tile shows
the METAR observation time, the ATIS letter and "updated n min ago", so you can see the cards
are live — the METAR is re-read every ten minutes and the ATIS letter is re-read with it.
![Flight Monitor](../img/flight-monitor.png)

### The Fuel Log page

**Fuel Log** in the sidebar is the fuel column of a paper OFP, kept for you. It needs an OFP
with a navlog (SimBrief); without one it says so.

![Fuel Log](../img/fuel-log.png)

- **Plan vs actual** — fuel on board now against the OFP's fuel at your exact point on the
  navlog (between the last fix and the next), the delta, and the **estimated landing fuel**
  (the planned landing fuel moved by that delta — the same rule the First Officer's fuel
  check uses). The pill says **holding**, **gaining** or **losing** from the last three
  fixes. **Fuel check now** makes the First Officer speak a fuel check (the same as saying
  *"fuel check"*); **Open OFP** jumps to the plan.
- **Burn** — the planned fuel line across the route, your actual fuel as dots, the planned
  landing fuel as a gold dashed line and, dashed in cyan, where you land at the present delta.
- **Fuel log** — one row per navlog fix: planned and actual time, minutes early or late,
  planned and actual fuel, and the difference. Rows fill in as each fix is passed; the ones
  ahead show the plan in grey. Nothing is stamped before takeoff: the first row is the
  takeoff fuel at the takeoff time. A new OFP starts a fresh log. When you restart the app in
  the same flight, the rows already stamped come back.
- **FO fuel checks** — every fuel check the First Officer spoke this session, newest first,
  with the exact words.

### The Logbook page

**Logbook** in the sidebar shows every flight the app has recorded. A flight is added when
you shut down at the gate.

![Logbook](../img/logbook.png)

- **Totals** — flights, block hours, landings, how many approaches the gates judged stable,
  **On time** (the share of scheduled departures that left the gate within the on-time
  tolerance, see [chapter 21](21-duty-day-logbook-company.md); a dash until a flight with a
  SimBrief schedule is in the book), and your average touchdown rate.
- **Touchdown rate trend** — the small chart shows your last landings, oldest on the left.
  Higher is softer. The bright dot is your latest landing; the faint dashed line is the
  average. Hover a dot to read the flight and the figure.
- **The table** — click a column heading to sort by it; click again to turn the order round.
  Flights with no value in that column stay at the bottom.
- **The Delay column** — minutes against the scheduled departure and the delay code you gave
  the FO: *+22 · 15* is twenty-two minutes late, code 15 Boarding; *+7 on time* is late but
  inside the tolerance; *−4* left early; a dash means the flight had no schedule. Hover the
  cell for the code's name.
- **The detail** — click a row. The panel on the right shows the off-blocks, takeoff, landing
  and on-blocks times (sim time, UTC), runways, lift-off speed, and the landing: touchdown
  rate, IAS, ground speed, pitch and bounces. Click the row again, or the ✕, to close it.
- **Delete flight** — in the detail panel. Press it once and it reads CONFIRM DELETE; press
  again within three seconds to delete. A deleted flight does not come back.
- **Export CSV** — downloads every flight as a spreadsheet file. Times are UTC
  (`2026-10-03T08:11:05Z`), numbers use a decimal point whatever your Windows region is, and
  an unknown value is an empty cell. The last five columns are the schedule and the delay
  (`scheduledOutUtc`, `scheduledInUtc`, `delayCode`, `delayMinutes`, `onTime`).
- **Read saved sessions** — adds any flight that is still in the app's session files but not
  in the logbook (for example flights flown while the logbook was switched off).

**What the touchdown rate is.** It is the vertical speed, in feet per minute, at which the
aircraft arrived: the lowest reading in the second before the wheels touched, not the reading
at the instant of contact (the flare has already arrested that one). Minus 100 to minus 250
is a normal airline landing. A **bounce** is counted when the wheels leave the ground and
touch again within five seconds. If you touch down and go around, that touch is not your
landing — the logbook records the landing that ended the flight. The FO also reads the figure
in the debrief ("touchdown at minus one eighty feet per minute").

### The Settings hub

The **Settings** entry (near the bottom of the sidebar, above Diagnostics) opens a rail of nine groups, in the order of a flight day. Only the group you are in is open; click a group name to open another. Every section has
its own address, so a refresh or a link from a warning banner lands on the right cards.

![The Settings overview: one tile for each of the nine groups](../img/settings-hub.png)

| Rail entry | What it holds |
|---|---|
| **Setup** | **Connections**: the three master switches (GSX ground services, voice First Officer, audio control), the ProSim host/SDK path, the **ProSim Setup Check** card (below), nav data, updates. **Web Interface & Remote Access**: web port/LAN access with the optional HTTPS block ([chapter 7](07-tablet-install.md)), the Stream Deck command API, **Wake-on-LAN** (one row per PC the app should power on at startup — the language-model box, the speech server, any other — each with a Send now button). **Appearance & Units**: language, theme swatches, the header NEXT SERVICE button toggle, **Screen & Install** (keep the screen awake, install as an app), your theme logos and airline logos, and — saved with the Save bar — the weight unit, the split-flap animation and the Flight Status card. **Aircraft Profiles**: per-aircraft settings profiles with automatic matching. **Notifications**: ntfy / Discord / webhook targets and the per-event switches ([below](#notifications-on-your-phone)) |
| **Before Flight** | **Flight Plan (OFP)** (SimBrief and VDGS, **After a restart in flight**, **Diversion**) and **Loadsheet & Fuel** (loadsheet automation, **Last-Minute Changes**, **Fuel decision**, fuel memory) — see [chapter 25](25-app-pages.md); **Duty Day & Company** and **Tech Log & Logbook** — see [chapter 21](21-duty-day-logbook-company.md) |
| **Ground Services** | **GSX Link & Operators** (the status board with hold/skip reasons, the decision log in the card **Automation Decisions**, gate control, the live GSX menu card, operators & hubs, connection & timeouts) and all GSX behaviour: departure services, refuel & boarding, doors, jetway & equipment, de-icing & GSX questions, pushback, arrival, ground voices — see [chapter 20](20-gsx-settings.md) |
| **Flight Deck** | What the FO does at the controls: **Callouts**, **Placards, Limits & Approach Gates** (with the wind and runway limits), **Flow Monitor**, **Checklists**, **Briefings**, **Abnormals & Drills**, **MCDU & FO Duties**, **Sterile Cockpit** — see [chapter 26](26-flight-deck-options.md). **Steering** has the MSFS high-speed steering setting (chapter 26); its grey fields are planned and do nothing yet |
| **Radio & ATC** | Online ATC with SayIntentions: **SayIntentions Link** (the API key, radio requests, the frequency monitor), **Hand-over & Check-in**, **First Officer on the Radio**, **Weather** (the weather sources) — see [chapter 17](17-sayintentions.md) |
| **Voice & Crew** | **First Officer** (status with provider tests, minima card, speak test, Wake PCs; general; FO persona), **Listening & Push-to-Talk**, **Voices** (the four voices and the provider tabs ElevenLabs, Kokoro, Google, Windows), **Cabin Crew**, **Cabin Wording**, **Ground Crew** |
| **Language Model (LLM)** | One page: the server and the model, then one card for each feature that uses the model — see [chapter 15](15-language-model.md) |
| **Audio, Screen & Hardware** | **Audio Control** (status, backend choice, CoreAudio mappings, VoiceMeeter mappings with the ACP knobs and the loudspeaker dial — [chapter 8](08-loudspeaker-dial.md), Remote Mixer through VoicemeeterBridge agents — [chapter 9](09-remote-mixer.md), the two-headset layout in [chapter 11](11-two-headsets.md), housekeeping). **Screen & FOV** (your physical screens and the life-size field of view; **Apply FOV**; Multi Window and the ChasePlane caveat — [chapter 14](14-screen-fov.md)). **Cockpit Switches & Camera Views** (the ProSim switches for the Stream Deck's Cockpit Switch keys — [chapter 24](24-cockpit-switches.md) — and the **vJoy relay** for Camera View keys — [chapter 12](12-remote-streamdeck.md)). **Skalarki Panels** (the SkalarkiIO Profiler's SDK server address and your own SDK folder — [chapter 23](23-skalarki.md)) |
| **Diagnostics & Logs** | **Logs & Export** (the live log viewer with capture settings, **Export diagnostics**), **Diagnostics Pages** (the pages' two settings), **Flight Phase Engine** (thresholds) |

**Show advanced settings** (top of the rail) reveals the tuning fields — timeouts, intervals,
thresholds — that most users never touch. Greyed-out fields belong to a switch that is off.
**Finding a setting.** The box at the top of the rail searches every setting, card and page — type *transition* or *coffee* and the hits are listed with their place in the rail; Enter opens the first one. A hit on a setting opens its page and its card and puts a frame around the field for some seconds; when the field is an advanced one, **Show advanced settings** is switched on for you. A name from an older version works too (*Briefings & LLM*, *FO works the radios*). The heading above the cards is a breadcrumb: click *Settings* or
the group name to go back up. Every card folds on the small chevron beside its title, and
*Collapse all* / *Expand all* in the heading does the whole page; what you fold stays folded
in that browser only. The rarely used cards (ProSim Setup Check, Updates, Stream Deck & External Tools) and the live status cards start folded.

### ProSim Setup Check

A few options in ProSim System's own settings (the IOS pages) decide who moves the doors,
connects the GPU and loads the aircraft. When both ProSim and this app do it, they fight.
The **ProSim Setup Check** card on Setup reads those options every time ProSim connects and
shows one row per option:

| Pill | Meaning |
|---|---|
| **OK** (green) | ProSim already has the value this app wants. |
| **CHANGE** (amber) | ProSim has a different value. The detail says *is … · want …*. |
| **N/A** | This ProSim build has no such option. Nothing to do. |
| **KEPT** | You ticked **keep** on that row: it stays as it is and is never written. |

The rows: **Door logic** off, **Automatic ground power** off, **Load Cargo/PAX** and **Load
Fuel** (Datalink) off, **Refuelling rate** Realistic. Rows for a feature you switched off
above (GSX ground services, door automation) are not shown. The card also shows the ProSim
version and when it last read.

The check **never changes anything by itself**. With amber rows you have three buttons:

- **Apply recommended** writes the wanted value to every amber row, then reads them back and
  tells you what ProSim accepted. It takes effect at once; no ProSim restart.
- **Show me how** lists the same changes as steps for ProSim System's Config pages, if you
  would rather do it by hand.
- **Read again** re-reads the options after you changed them in ProSim.

Tick **keep** on a row to tell the app you want that option as it is (then **Save**): the
row turns grey and Apply leaves it alone. The Flight Status page's *Getting Started* card
points here while amber rows exist. **Check ProSim's options on connect** turns the whole
card off.

**Warn about missing set-up (SimBrief pilot ID, duty day)** is in the same card. It is off by
default. Tick it and the app warns you about two things that are easy to miss:

| Warning | When | What you get |
|---|---|---|
| **No SimBrief pilot ID in ProSim.** | ProSim is connected and its EFB has no SimBrief pilot ID (a ProSim reinstall clears it). | A banner on Flight Status and on the GSX Status board. The First Officer says it once when you have a plan in the MCDU and no OFP came. Set the ID in the ProSim EFB. |
| **No duty day is open.** | A flight plan is loaded, or the boarding runs, and no duty day is open. The flight then does not go into the logbook. | The same banner, with the button **Start duty day**. The First Officer asks one time: *"Captain, no duty day is open. Shall I start the duty day?"* Say *"yes"* or *"no"*. |

The app waits 20 seconds before it shows a warning. There is no duty day warning after you
ended the duty day, while the plan of the last flight is still loaded.

## A typical flight

1. **Cold & dark at the gate.** Ground prep runs automatically: reposition → GPU + chocks
   (+PCA per settings) → jetway or stairs. Nothing else happens until a flight plan exists.
   GSX only looks for your stand once its menu is opened, so the app opens the GSX menu for a
   moment by itself and closes it again — you do not have to click it first. If the menu
   will not open for the app, the FO asks you to open it once from the MSFS toolbar.
2. **Load the plan.** Enter the route in the MCDU (or press FETCH OFP on INIT). The SimBrief
   import writes the booked seat map, planned fuel and cargo into the ProSim EFB.
3. **Departure services** run in your configured order (default: cleaning/lavatory on
   turnarounds, refuel + catering in parallel, water, then boarding last). The INT/RAD
   switch (or the switch you bind under *Hardware next-service button*; turn it off if your
   audio bridge keys the interphone mic on INT), the header's NEXT SERVICE button (opt-in) or
   the GSX page's button force-calls the next service. Refuel steps the ProSim
   fuel while the GSX hose is connected; boarding fills seats as GSX counts pax aboard.
   You can also hold everything until you say *"commence ground services"* or press Start,
   on every leg or on a cold start only, with a turnaround starting by itself once the next
   plan is loaded (**Ground preparation start**) — see
   [chapter 20](20-gsx-settings.md). Hailing the ground crew for boarding or fuel before you
   have commenced also starts the sequence.
   **A new plan is a new leg.** Load the next flight's SimBrief plan at the stand (MCDU or EFB,
   engines off) and the departure services start over for it, catering and boarding included.
   Only a boarding already under way keeps the old leg, and a re-import of the same plan
   never resets anything. The legs of a day are in
   [chapter 21](21-duty-day-logbook-company.md).
4. **Loadsheets.** The preliminary loadsheet arrives when refuel starts; the final one after
   boarding completes (dispatcher delay). With the default settings everything then runs
   off the beacon: APU up → doors → jetway → ground equipment → the FO asks ATC for push and
   start (with SayIntentions and a filed flight) → pushback, with random delays between the
   steps. With the beacon sequence switched off (Settings → Ground Services → Pushback), the
   doors close and the jetway retracts on the final loadsheet.
5. **Pushback.** The cabin crew report "cabin secure" a random while after the doors are
   closed and the beacon is on — a minimum wait plus up to a second per passenger, so a full
   cabin can still be securing at the holding point (Settings → Voice & Crew → Cabin Crew). Until then a "cockpit to cabin" hail gets "still securing".
   **Pushback direction** is decided per flight, not by a saved setting: tell the FO what ATC
   said — *"push back facing north"*, *"tail left"*, *"tail right"*, *"straight back"* — or
   press a Korry button on the OFP page. With nothing said, the default mode (Settings → Ground Services →
   Pushback → Pushback Direction) applies: **Auto** works out which push faces the departure runway from
   the stand's GSX profile routes, the stand heading and the runway position (the OFP page
   shows *Suggested: TAIL RIGHT … for runway 22L*) and applies it when confident; when it is
   not sure the FO asks *"Pushback — tail left or tail right?"* and GSX's menu waits for your
   answer (with **Ask when unsure** on, the default; off, GSX's menu is left open quietly).
   **Ask** always asks. Ask *"which way is the pushback"* any time.
   When the stand has its own lines, the FO names them (*"GSX offers Drop point K1, or Drop
   point K2"*) and you answer with the name of a line: *"drop point kilo one"* or only
   *"kilo one"*. When ATC gives a facing that no line of the stand has, the FO says so and
   names the closest line first.
   **De-icing** can be the app's call too (Settings → Ground Services → De-icing & GSX Questions, off
   by default): in icing weather the FO asks *"Captain, conditions call for de-icing —
   request it?"* and you answer *yes* or *negative*, or the app requests it by itself. Any
   menu GSX leaves for you (an addon airport's named pushback directions, for instance)
   shows as buttons in the **GSX menu** card on Flight Status, the OFP page and Ground
   Services: pick a line there instead of opening the GSX window. See
   [chapter 20](20-gsx-settings.md).
6. **Flight.** The arrival gate you confirmed on the OFP page is sent to GSX (and
   SayIntentions ATC) at cruise — or at once when you confirm it later in the flight. A
   confirmed gate survives an app restart (an update in the descent, say): the next run
   shows it on the OFP page as *restored from the last session* and sends it on its own
   once the flight is past the cruise entry, even with no OFP loaded; Cancel there drops
   it. Type the gate the way ATC or the OFP names it ("W40", "313",
   "34B"): as you type, the line under the box shows what GSX calls that stand — *GSX knows
   it as Gate 40 (Apron 1W (Gates W34-W48)) · jetway · max span 65 m · VDGS* — and the app
   sends the name GSX knows. When the scenery has your gate only as variants (W36 is 36A and
   36B) and the app cannot tell which, it asks you, on the OFP page and through the FO. If
   the Status section says *"menu did not appear"*, open the GSX menu from the MSFS toolbar
   once after takeoff; the next attempt, a few minutes later, goes through. The switches for
   all of this are on Settings → Ground Services → Arrival — see
   [chapter 20](20-gsx-settings.md).
   The voice FO runs callouts, monitors flows, and briefs on request.
7. **Arrival.** Once stably parked (engines off, brake set, beacon off): fuel is remembered
   for next session, chocks go in after a crew-realistic delay, jetway/stairs connect,
   deboarding is called and the cabin empties front-first. At shutdown the FO debriefs, the
   logbook folds the flight and the tech log carries its sectors.

**After a restart in flight.** If the app is closed or crashes while you are flying and you
start it again, it picks the leg up where it left off: the OFP, the off-blocks and takeoff
times, the Fuel Log rows already stamped and the arrival minima you entered. Nothing is
written to the EFB again. A restart in a turnaround comes back as TURNAROUND / AWAITING PLAN.
When the app has no saved flight, the debrief and the logbook say *takeoff time unknown (app
started in flight)* and the Fuel Log marks the fixes already behind you as *not recorded*.
The switch and the age limit (18 hours) are on Settings → Before Flight → Flight Plan (OFP), card **After a restart in flight** — see [chapter 25](25-app-pages.md).

## Notifications on your phone

Away from the flight deck during a long turnaround? **Settings → Setup → Notifications** pushes a
short message at the milestones: refuel complete, boarding complete, final loadsheet sent,
ready for pushback, cabin secure, deice holdover expiring, top of descent approaching,
landed, on blocks, deboarding complete. Each fires once per flight.

![Notifications settings](../img/notifications.png)

Turn on **Send notifications**, then **Add target**. A target is one place to notify:

- **ntfy** — the easiest phone route. Install the ntfy app, subscribe to a topic with an
  unguessable name, paste `https://ntfy.sh/<your topic>` as the URL. Treat the topic name as a
  password — anyone with it can read your messages.
- **Discord** — a channel's webhook URL (channel settings → Integrations → Webhooks).
- **Webhook** — any https address that takes a JSON POST (Home Assistant, Node-RED, your own
  script). The body is documented in `docs/integrations/notifications.md`.

Tick the events the target should get, add a **Bearer token** if the service needs one, save,
then **Send test** — the result line says `Sent · 200 OK` or why not. URLs and tokens are
stored encrypted on the sim PC and never written to the log; the log and the diagnostics bundle
name the target and the HTTP status only.

A slow or dead target never slows the ground automation or the First Officer: messages go
out in the background with a five-second limit, and a target that fails is left alone for a
minute (its status pill reads `FAILED` until the next good send).

## Themes & units

Thirteen built-in themes — KLM Royal Dutch (the default), Lufthansa, Swiss International,
British Airways, Air France, Singapore Airlines, Emirates, Qatar Airways, United Airlines,
Qantas, Finnair, Light and Dark — switch live on Settings → Setup → Appearance & Units.
Your own JSON themes go in `%LOCALAPPDATA%\ProsimCompanion\config\themes`
(see [chapter 25](25-app-pages.md)). Weight displays follow the app unit setting or the aircraft's own unit
selection (kg/lb); settings entry fields stay in kg.

Logos are yours, never shipped: Settings → Setup → Appearance & Units takes a **theme logo** (shown in the
header while that theme is active) and **airline logos keyed by ICAO airline code** (KLM, BAW,
DLH…), which the Flight Monitor shows for the flight plan's airline. Both live under
`%LOCALAPPDATA%\ProsimCompanion\config\themes\logos`.

---

**Next:** [Ground Services: the GSX settings](20-gsx-settings.md) · **See also:** [Voice First Officer](03-voice-fo.md), [Diagnostics](13-diagnostics.md) · [Manual contents](README.md)
