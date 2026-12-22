# Flight deck options: weather, fuel, briefings, cabin crew, small talk, checklists and abnormals

This chapter is the short guide to seven groups of settings: where each switch is, what it is
set to after installation, and what you should change. What the First Officer (FO) says in
detail is in [Voice First Officer](03-voice-fo.md). Everything here costs nothing. Some
switches need another feature; each section says which.

In every version since **0.3.0-beta.30**. Many of the optional switches arrived later; the
**Small Talk** card arrived in **1.0.0-rc.1**.

![Briefings settings](../img/briefings.png)

## Before you start

**Where the seven topics are.** They are not on one page.

| Topic | Where in the menu | Address after `http://localhost:5320/` |
|---|---|---|
| Weather | **Settings → Radio & ATC → Weather**, card **Weather Sources** | `settings/radio/weather` |
| Fuel | **Settings → Before Flight → Loadsheet & Fuel**, card **Fuel decision**; **Settings → Flight Deck → Flow Monitor**, card **In-flight monitoring** | `settings/before-flight/loadsheet`, `settings/flight-deck/flow` |
| Briefings | **Settings → Flight Deck → Briefings**; the database path is on **Settings → Setup → Connections**, card **Nav Data** | `settings/flight-deck/briefings`, `settings/setup/connections` |
| Cabin crew | **Settings → Voice & Crew → Cabin Crew** | `settings/crew/cabin` |
| Small talk | **Settings → Language Model (LLM)**, card **Used by: Small Talk** | `settings/llm/model` |
| Checklists | **Settings → Flight Deck → Checklists**, card **Checklists**; **Settings → Voice & Crew → First Officer** | `settings/flight-deck/checklists`, `settings/crew/first-officer` |
| Abnormals | **Settings → Flight Deck → Abnormals & Drills** | `settings/flight-deck/abnormals` |

**What needs what.**

| You want | What must be there |
|---|---|
| SIDs, STARs, approaches, the MSA and the engine-out routing in a briefing | A Navigraph DFD database (your own; the app does not include one) |
| The weather that is really in the sim | ActiveSky on the sim PC |
| ATIS and TAF without ActiveSky | SayIntentions: see [chapter 17](17-sayintentions.md) |
| The fuel check against the plan, step climbs | A SimBrief OFP with a navlog |
| To answer the FO or the purser in your own words | A speech recognition server: see [chapter 16](16-speech-recognition-server.md) |
| Briefings in natural wording, "Ask the First Officer", small talk composed by the FO | A language model: see [chapter 15](15-language-model.md) |

Without these the app still works: the briefing gets shorter and the FO uses fixed sentences.
Press **Save** in the bar at the bottom before you leave a page. A field stays locked until
the switch above it is ticked. Most optional features are off after installation.

## Weather

**What it does.** The app reads METAR, ATIS and TAF for the airports of your flight. The
weather cards on the Flight Status page, the briefings, the fuel decision and the destination
weather watch all use them. There are three sources. ActiveSky has the weather that is really
in the sim, so it wins over the ProSim gateway and SayIntentions when it is present.

**Where.** **Settings → Radio & ATC → Weather**, card **Weather Sources**. The card is folded; click to open.

| Field | After installation | What to set |
|---|---|---|
| **ActiveSky snapshot file** | empty | Leave empty: the app looks in the known HiFi install folders. Fill it in only when ActiveSky is installed in another place. When you set a path, the app uses only that path. |
| **Also try the ActiveSky API** | on | Leave on. |
| **API host**, **API port**, **API timeout** | `localhost`, `19285`, `3` s | Change **API host** only when ActiveSky runs on another PC, for example `192.0.2.50`. |

You do not have ActiveSky? Leave the card as it is. The app goes on to the next source. The
SayIntentions weather switch is in [chapter 17](17-sayintentions.md).

**Destination weather watch** (off) is on **Settings → Flight Deck → Flow Monitor**, card **In-flight monitoring**. Tick it and, from the cruise on, the FO tells you when the
destination goes below your limits: **Visibility limit** (`1500` m), **Ceiling limit**
(`500` ft) and **Tailwind limit** (`5` kt). **Announce ATIS letter changes** is on.

**Repeat ATIS changes from ATC** (off) is on the same card. It does not need the weather watch.
When ATC broadcasts *"information Kilo is now current, QNH 991"*, the weather card shows the
new letter at once, and the FO uses it for the check-in and the briefings. Tick the option
and the FO also says it once: *"Information Kilo is now current, QNH niner niner one."* If
your altimeter is on another QNH, the FO adds *"Our altimeter shows one zero one three."*

The FO does not say a new ATIS letter when you are busy with the landing: after ATC gave the
landing clearance, and below 1,000 ft above the ground on the approach. This is so for the two
options above. The weather card still shows the new letter. A visibility, ceiling or tailwind
limit is still said.

| Option | Default | What it does |
|---|---|---|
| **Repeat ATIS changes from ATC** | off | The FO says each new ATIS letter that ATC broadcasts, once, with the QNH. |
| **Icing reminder before takeoff** | off | In icing conditions with engine anti-ice off: one reminder at the line-up, and a note on the "Anti Ice" checklist line. |
| **Icing advisory: lowest SAT** | `-40` °C | In flight, no icing advisory when the SAT is below this value. Not used on the ground. |
| **Icing advisory: time before it comes** | `10` s | Icing conditions must stay this long before the FO gives the advisory. |
| **Icing advisory: time before it ends** | `30` s | Icing conditions must be gone this long before the advisory is closed. |

**Icing reminder before takeoff** (off) is on the same card. The FO already tells you once,
when the taxi starts, that there are icing conditions and engine anti-ice is off. Tick the
option and the FO tells you one more time before takeoff: *"Icing conditions, engine anti-ice
is off."* This comes when ATC lines you up or clears you for takeoff (SayIntentions), or when
you start the line-up checklist — whichever is first. It does not come if you switched engine
anti-ice on, or if you answered the first advisory with *"no anti-ice"* or *"negative"*.

With the option on, the **Anti Ice** line of the After Start checklist also checks the
switches. If you answer *"as required"* in icing conditions with both engine anti-ice switches
off, the FO says *"Engine anti-ice is off."* in place of *"Anti ice, as required"*. The
checklist continues: the answer is your decision.

**When the icing advisory comes.** The FO says *"Icing conditions. Consider engine anti-ice."*
when the TAT is 10 °C or less, there is visible moisture, and both engine anti-ice switches
are off. Visible moisture is: the aircraft is in cloud, or the visibility is 1,500 m or less.
On the ground, falling snow, freezing rain or drizzle, and ice pellets in the departure METAR
count too. In flight there is no advisory when the SAT is below **Icing advisory: lowest
SAT** (the very cold air at cruise level holds no liquid water). The conditions must stay for
**time before it comes** and must be gone for **time before it ends**, so the edge of a cloud
does not make the FO repeat the advisory. When you switch engine anti-ice on, the advisory
ends at once. The three values are under **Show advanced** on the card.

**Check.** Load a flight plan and open the Flight Status page. Each weather card shows the
METAR time, the ATIS letter and how many minutes ago it was updated.

## Fuel

**What it does.** Before the flight the FO can advise extra fuel for bad weather at the
destination (the fuel decision). In the cruise the FO can compare the fuel on board with the
plan (the fuel check). Calling the fuel truck is a GSX setting: [GSX settings](20-gsx-settings.md).

**Fuel decision. Where:** **Settings → Before Flight → Loadsheet & Fuel**, card **Fuel decision**.

| Field | After installation | What to set |
|---|---|---|
| **Fuel decision at dispatch** | off | Tick it when you want the FO to ask. After the OFP import the FO reads the destination TAF at your arrival time and, when holding fuel is advised, asks *"… Take it?"* Say *"take it"* and the block fuel on INIT goes up by that figure, rounded up to 100 kg. The refuel target follows. Say *"no"* and the plan stands. |
| **Holding burn** | `2200` kg/h | Leave it. It is the A320 fuel flow in a hold. |
| **Holding for thunderstorms**, **Holding for marginal weather**, **Holding for below minima** | `20`, `15`, `30` min | Leave them, or set your airline's values. They unlock when **Fuel decision at dispatch** is ticked. |

The advice needs a TAF. A TAF comes from ActiveSky or from SayIntentions; the ProSim gateway
has none. With the switch off you can still say *"fuel decision"* at any time. The FO only
advises: it never stops the flight.

**Fuel check. Where:** **Settings → Flight Deck → Flow Monitor**, **In-flight monitoring**.

| Field | After installation | What to set |
|---|---|---|
| **Fuel check** | off | Tick it. |
| **Fuel check every** | `30` min | Leave it. `0` means only when you say *"fuel check"*. |
| **Shortfall margin** | `300` kg | Leave it. This far below the plan the FO speaks the check as a warning. |
| **Counts as on plan within** | `100` kg | Leave it. |
| **Check the fuel burn against the plan** | off | Tick it. The FO then says, once per flight, when the cruise burn is far from the plan on two stretches in a row. |
| **Fuel burn tolerance** | `25` % | Leave it. A cruise burn this far from the plan (more or less) counts as outside. It unlocks when the check is on. |

![In-flight monitoring card with the fuel check and the fuel burn check](../img/in-flight-monitoring.png)

The fuel check needs a SimBrief OFP with a navlog and the aircraft position. Without them the
FO uses the fuel on board, the fuel flow and the time to arrival.

**Check.** On the ground say *"fuel check"*. The FO answers with the fuel on board and the
plan figure. The Fuel page shows the fuel plan and what the fuel decision added.

## Briefings

**What it does.** Say *"brief the departure"* or *"brief the arrival"*. The FO builds the
briefing from the FMS plan, the Navigraph database, the weather and your minima.

**Step 1: the database.** Open **Settings → Setup → Connections**, card **Nav Data**. In **DFD database
path** enter the `.s3db` file or its folder. ProSim's Navdata folder works. With the field
empty the app looks next to the ProSim SDK. Press **Save**.

**Step 2: the briefing switches.** Open **Settings → Flight Deck → Briefings**.

| Card | Field | After installation | What to set |
|---|---|---|---|
| **Briefings** | **Procedure source** | **Auto (FMS → flight.json → manual)** | Leave it. The FO takes the runway, SID, STAR and approach from the FMS plan, then from SayIntentions, then from the manual entries. |
| **Briefings** | **Ask for questions after the briefing** | on | Leave on. The FO ends with *"Any questions, captain?"* Say *"no questions"* to close. |
| **Manual Procedure Overrides** | **Departure runway**, **SID**, **STAR**, **Approach** and others | empty | Leave empty. Fill a field only when the FMS cannot give it. |
| **Minima Capture** | **Interactive capture** | on | Leave on. In the arrival briefing the FO asks for the minimums, reads them back and arms the minimums callouts. |
| **Minima Capture** | **Check minimums against the runway** | off | Tick it. The FO asks a second time when the decision altitude you gave is less than 200 ft or more than 1,500 ft above the runway. It unlocks when **Interactive capture** is on. |
| **Missed-Approach Re-brief** | **Enabled** | on | Leave on. After a go-around the FO reads the missed approach. |
| **Emergency Briefing & Threats** | **Takeoff emergency brief** | off | Tick it for the rejected-takeoff and engine-failure part of the departure briefing, with the threats of the day. |
| **Emergency Briefing & Threats** | **Ask for other threats** | on | It unlocks with the switch above. Leave on. |
| **Emergency Briefing & Threats** | **Arrival go-around brief** | off | Tick it to add the missed-approach altitude, the MSA and the go-around actions to the arrival briefing. |

![Minima Capture card with the check against the runway](../img/minima-capture.png)

Leave the rest as it is. The language model has its own page, **Settings → Language Model (LLM)**: follow [chapter 15](15-language-model.md). **Verify numbers in LLM output** (there, in the card **Used by: Briefings**) is on; leave it on.

Three of these work better with a speech recognition server. Without one, *"any other
threats, captain?"* ends with *"no further threats"* and *"Any questions, captain?"* ends
with *"Briefing complete"*, because the offline Windows engine cannot hear free sentences.

**Check.** Open **Settings → Voice & Crew → First Officer**. Under **Component Tests** press
**Test nav data**; a line that begins with "Nav data:" shows the result. Then, with a flight
plan in the FMS, say *"brief the departure"*. The card **Arrival Minima** on the same Status
section shows the minima; a value you enter there is used and the FO does not ask for it.

## Cabin crew

**What it does.** The purser calls the flight deck on the cabin interphone: boarding
complete, cabin secure before takeoff, cabin ready on the approach, cabin empty after
deboarding. The chime rings and the header shows CABIN CALLING. The purser speaks when you
select CAB on an audio panel, or after a short wait.

**Where.** **Settings → Voice & Crew → Cabin Crew**.

![Cabin Crew settings](../img/cabin-crew.png)

| Field | After installation | What to set |
|---|---|---|
| **Enabled** | on | Leave on. Untick it for a silent cabin. |
| **Cabin secure report**, **Cabin ready report**, **Boarding complete report**, **Cabin empty report** | on | Leave on. |
| **Cabin secure: minimum wait** | `45` s | Leave it. `0` gives the report at once. |
| **Cabin secure: extra per passenger** | `1` s/pax | Leave it. With these two values a full A320 waits between 45 seconds and about 4 minutes. |
| **FO acknowledges reports** | on | Leave on. |
| **Require CAB selected** | on | Leave on if you use the audio panel. Untick it and the purser speaks directly after the chime. |
| **FO answers cabin calls on the ground**, **FO answers cabin calls in the air** | off | Tick them when you do not want to touch the audio panel. The FO selects CAB on the FO's audio panel for you. This is the only cabin setting that changes a switch in the aircraft. |
| **Interphone chime before calls** | on | Leave on. |
| **Use ProSim's cabin chime (overhead CALLS button)** | off | Tick it to hear ProSim's own cabin chime in place of the app's ding-dong. The app pushes the overhead CALLS button for a moment and ProSim plays the chime through ProSim audio. It is used for the purser's calls, the two dings, and the boarding-complete and cabin-empty reports. On the real aircraft this button calls the cabin, so the button light or the ATTND indication can show for a moment. If the push fails or ProSim is not connected, the app's own chime plays. The ding at the start of the app waits for ProSim, 60 seconds at most; with ProSim off it comes after those 60 seconds, as the app's own chime. With **Wait for ATC to finish before the First Officer speaks** on (Settings → Radio & ATC → First Officer on the Radio, chapter 17), the push waits while ATC transmits. |
| **CALLS button** (Advanced) | `FWD` | The button the app pushes: `FWD` or `AFT`. Change it if your ProSim plays the chime only for the other button. |
| **Ding on final loadsheet** | on | Leave on. |
| **Ding on startup**, **Ambient events**, **Purser cruise query** | off | Your choice. With **Purser cruise query** the purser asks you once in the cruise about the arrival time or turbulence. With **Ambient events** the purser can report a short boarding delay: only while GSX boards, with half to nearly all passengers on board, and with the number of passengers still to board (`{n}` in the **Boarding delay** text). After you end the duty day the cabin, the tech log brief and the gate introduction stay quiet until the next flight plan or duty day. |

Three more cards are on the page. Everything on them is off after installation:

- **Turbulence**: tick **Detect turbulence** first. Then **Seat-belt advice** and **Purser
  call in turbulence** unlock.
- **Captain's PA**: **"Captain, your PA" prompts** reminds you of your own announcements;
  **Purser PAs audible** lets you hear the purser's announcements to the cabin.
- **Cabin Wording**: every sentence of the purser, spoken word for word. Change them to
  your airline's wording.

A free answer to the purser needs a speech recognition server. Voice: [Voices](10-voices.md).

**Check.** At the gate, finish boarding and close the doors. You hear the chime. Select CAB
on the audio panel, or wait: the purser reports the boarding complete.

## Small talk

**What it does.** In the cruise, after a time of silence, the FO sometimes says something
that is not about the flight: offers a coffee, speaks about the view, asks about the layover,
or tells something about themselves. Any callout speaks over it.

**Where.** **Settings → Language Model (LLM)**, card **Used by: Small Talk**.

| Field | After installation | What to set |
|---|---|---|
| **Enabled** | off | Tick it. |
| **Lines per flight** | `3` | Leave it. This is only the highest number. |
| **Quiet gap** | `8` min | Leave it. |
| **Coffee offer**, **The view**, **The layover**, **About themselves** | on | Untick a kind you do not want. |

**The real number comes from the persona.** Open **Settings → Voice & Crew → First Officer**, card **FO Persona**, and look at **Chattiness**. With `0` the FO says no small talk at all, also when the
card is on. With `3` you get up to three lines. **About themselves** needs the FO roster on the same FO Persona page. With a language model
each line is written in the FO's own style; without one the built-in sentence is spoken. Say
*"quiet please"* and the small talk stops for the rest of the session.

Two cards on **Settings → Language Model (LLM)** add talk in the cruise. Both are off:

- **Ask the First Officer**: you ask in your own words and the FO answers from the live
  flight data. Its switch **Small talk and fun facts** lets you ask about anything. It
  needs a language model and a speech recognition server.
- **Region Facts**: a short fact about the country or sea below. It works without a
  language model, from the file `region-facts.json` in
  `%LOCALAPPDATA%\ProsimCompanion\config`. You can add your own facts there.

**Check.** Set **Chattiness** to `1` or more and fly a cruise of more than eight quiet minutes.

## Checklists

**What it does.** Say the name of a checklist, for example *"before start checklist"*. The
FO reads each line and waits for your answer. The Checklists page shows the same checklist
and ticks the lines.

![Checklists page](../img/checklists.png)

| Field | Where | After installation | What to set |
|---|---|---|---|
| **Allow manual ticks** | **Settings → Flight Deck → Checklists**, card **Checklists** | off | Leave off. Tick it only when a switch in your hardware cockpit is correct but the app does not see it. Then you can tick such a line by hand on the Checklists page. |
| **Read through lines already set** | **Settings → Voice & Crew → First Officer** | off | Tick it for a faster checklist. A line whose switch is already correct is spoken with its answer, for example *"Flaps, retracted."*, and needs no reply. Lines with a number still wait for you. |
| **Select the F/CTL page for the flight control check** | **Settings → Voice & Crew → First Officer** | off | Tick it and the FO presses ECAM **F/CTL** when the spoken Flight Control Check starts, and again when it ends. If the page is already selected, the FO does not touch it. |
| **Tell me when the FO cannot hear my answer** | **Settings → Voice & Crew → Listening & Push-to-Talk → Recognition & Push-to-Talk** | off | Tick it and the FO tells you when you cannot answer a question by voice. "I can't hear you — check the microphone." comes after the question when the microphone gives no input (once for each time the input stops). "Listening is paused." comes once, 20 seconds after the question, when listening was paused for all of that time. If you use the listening button as push-to-talk, press it to answer and you do not hear the line. The question card on the Status board shows the same note. Its buttons still answer the question. |
| **Accept a fuel figure at "Fuel Quantity"** | **Settings → Voice & Crew → First Officer** | off | Tick it when you answer the Fuel Quantity line with the figure. Within 300 kg of the fuel on board the line is checked. If not, the First Officer says what they see and waits. |
| **Read out the taxi route** | **Settings → Voice & Crew → First Officer** | off | Tick it when you fly with SayIntentions and want the taxi route from the First Officer: one sentence in the departure briefing, a short line after the taxi clearance, and the whole route when you ask *"what's our taxi route"*. |
| **Tell me when the runway changed** | **Settings → Voice & Crew → First Officer** | off | Tick it when you want a call from the First Officer when Ground, SayIntentions or the ATIS has another runway than the planned one in the FMS. The First Officer says it once for each runway and does not change the MCDU. |
| **Ask my airport service** | **Settings → Flight Deck → Briefings**, card **Airport extras** | off | Leave off unless you run your own airport-notes service. Then enter its address and token, press **Test connection**, and tick it. The First Officer says at most two notes after a briefing. |
| **Accept a late answer to the cabin** | **Settings → Voice & Crew → Cabin Crew** | off | Tick it with **Purser cruise query**. An answer up to two minutes after the reply window is still taken as your answer to the purser. |
| **Flag checklist lines** | **Settings → Before Flight → Tech Log & Logbook** | off | Leave off. The tech log is read at duty start and in the briefings. Tick it when you also want a short note on each checklist line about a system with an open item. |

**Your own checklists.** The checklists are JSON files in
`%LOCALAPPDATA%\ProsimCompanion\config\checklists`. The Checklists page shows the folder
and the time of the last reload under the checklist. Save a change and that time moves; no
restart is needed. If it does not move, you changed a file in another folder. Updates keep
your files.

**Check.** Open the Checklists page and choose a checklist under **Set** and **Checklist**.
Say its name. The FO reads the first line, and the page ticks it after your answer.

## Abnormals

**What it does.** The FO reads the ECAM, announces a failure and works the procedure with
you, line by line. The FO never moves a switch.

**Where.** **Settings → Flight Deck → Abnormals & Drills**, card **ECAM Abnormals**.

| Field | After installation | What to set |
|---|---|---|
| **Detect and announce failures** | on | Leave on. Off: nothing is detected or announced. |
| **Work the ECAM line by line** | on | Leave on. Each action line waits for your confirmation. At any line you can say *"standby"*, *"say again"*, *"skip"*, *"fault remains"*, *"unable"* or *"cancel ecam"*. Untick it and the FO only announces the failure and leaves the ECAM to you. |
| **Answer window per line** | `20` s | Leave it. |
| **Rejected takeoff** | off | Tick it and the FO makes the calls of a rejected takeoff when you say *"stop"* or *"reject"* on the roll, or pull both thrust levers to idle above 40 kt. |
| **Engine failure after V1** | off | Tick it for the memory drill between V1 and 400 ft. It needs **Detect and announce failures** on. |

The procedures are JSON files in `%LOCALAPPDATA%\ProsimCompanion\config\abnormals`. They are
read when the app starts, so restart the app after a change. A file that cannot be loaded is
named in a banner. The card **Scenarios** on the same page lets the app set a failure in ProSim by itself. It
is off, and it has its own chapter: [Scenarios](22-scenarios.md).

**Check.** Tick **Engine failure after V1** and **Save**. On the ground say *"engine failure
after V1"*. The FO goes through the memory items as a rehearsal. While a procedure runs,
**Settings → Voice & Crew → First Officer** shows "ECAM DIALOGUE RUNNING" with the button
**Cancel ECAM dialogue**.

## Steering

Settings → Flight Deck → **Steering** has the setting **MSFS nose-wheel steering**. It has
three choices and it is **Off by default**:

| Choice | What the app does |
|---|---|
| **Off** | Nothing. |
| **Remove above 130 kt** | The largest nose-wheel angle of MSFS is 0 above 130 kt on the ground and in the air. Below 120 kt the MSFS value is back. (This was the switch *Remove MSFS nosewheel steering above 130 kt*; when it was on, an update selects this choice.) |
| **Follow ProSim's nose wheel** | From 40 kt on the ground, MSFS can turn the nose wheel only as far as ProSim's own nose wheel, plus a small margin. From 130 kt and in the air the angle is 0. Below 35 kt the MSFS value is back. |

The problem: MSFS turns the nose wheel from the rudder at any speed, and more than the
aircraft does. On the take-off roll a small pedal input then swings the nose too much. Above
130 kt the aircraft has no nose-wheel steering from the pedals, but MSFS still steers about
1.5 degrees.

**Follow ProSim's nose wheel** is the full fix:

- ProSim already computes the nose-wheel angle of the aircraft (tiller and pedals, less at
  speed). The app reads this angle. It writes nothing to ProSim.
- On the ground from 40 kt the app sets the largest nose-wheel angle of MSFS to ProSim's
  angle plus the margin. So MSFS cannot turn the nose wheel more than the aircraft does.
- While ProSim's angle moves, the limit is larger: the app adds the speed of the angle
  times 0.25 seconds (10° at the most). MSFS gets a new limit 0.1 to 0.2 seconds after
  ProSim's angle changed. With this, a fast tiller or pedal input is not held back.
- From 130 kt on the ground, and in the air, the limit is 0.
- Below 35 kt the app puts the MSFS value back. Taxi and the tiller do not change.
- The app writes a new limit when it changes more than 0.1°, at most 20 times a second.
- When the app has no angle from ProSim (ProSim is not connected), it puts the MSFS value
  back until ProSim has a value again.

**Follow margin** (under *Show advanced settings*, default 0.5°, 0.1° to 5°) is what the app
adds to ProSim's angle. A smaller margin holds MSFS nearer to ProSim.

For the two choices:

- The MSFS value that goes back is the value the app read when it started to work in this
  session.
- The app also puts the value back when you select **Off** and when the app stops. After a
  crash the next start does it.
- The app writes nothing while a GSX pushback or tow is active. A write that is due waits.
The app writes this one MSFS value (`NOSEWHEEL MAX STEERING ANGLE`). It never writes the
rudder, the tiller or a steering axis: those are ProSim's.

**Do not use it together with RudderFix** or another tool that writes the same value. When
the app sees that another program changed the value, it stops and shows *Stopped: another
program writes the MSFS nose-wheel angle limit* on the page. It restores nothing then,
because the other program owns the value. Close the other program, then select **Off** and
your choice again.

The app reads each of its writes back. When MSFS does not have the value the app wrote, the
app writes it one more time. When MSFS still does not have it, the page shows a red line
(*The MSFS nose-wheel angle limit is not normal*), the status bar at the bottom shows
**Steering limit not normal** in red, and the First Officer says one time: "Nose-wheel
steering limit is not normal — check steering." This line has no switch. On the ground, with
no tug on the aircraft, the app then writes the normal value again every 2 seconds until
MSFS has it.

**Restore normal steering** is a button under the setting. Use it when the aircraft does not
steer on the ground. It writes the normal MSFS angle limit (the value MSFS had at the start
of the session, or 180° when the app does not know it), reads it back and shows the result.
It works with the setting off. It is not available with a tug on the aircraft or when MSFS
is not connected.

The line under the setting shows the state: ready, active, follows ProSim (with the limit
of now), or a restore that waits. The session log has `steering.cap`, `steering.follow`,
`steering.cap-foreign-writer`, `steering.cap-write-mismatch` and `steering.manual-restore`.

The card **Live Steering Values** shows what ProSim and MSFS have now: tiller, pedals, pedal
disconnect, the nose-wheel angle of ProSim, the rudder position and the nose gear angle of
MSFS, the ground speed, the MSFS steering mode that is set, the state of the cap with the
limit the app has in MSFS now, and the state of the steering lab
(chapter 13). Tiller and pedals read -1.00 (full left) to +1.00 (full right). The app only
reads these values. A dash means the app has no value: ProSim or
MSFS is not connected.

The grey fields lower on the page belong to a planned steering function. They do nothing.

## If it does not work

| What you see or hear | Why | What to do |
|---|---|---|
| The briefing has no SID, STAR or approach details | The app found no Navigraph database. | Fill in **DFD database path** on **Settings → Setup → Connections**, then press **Test nav data** on the Status section. |
| The FO never asks *"Take it?"* after the OFP import | **Fuel decision at dispatch** is off, no holding fuel is advised, or no source has a TAF. | Tick the switch. Use ActiveSky or SayIntentions for the TAF. Say *"fuel decision"* to hear the advice. |
| After *"any other threats, captain?"* the FO says *"no further threats"* although you answered | The offline Windows engine cannot hear free sentences. | Set up a speech recognition server: [chapter 16](16-speech-recognition-server.md). |
| The header shows CABIN CALLING, the Status section shows "CABIN CALLING — select CAB on the audio panel", and the purser says nothing | The purser waits for CAB, or for the end of the wait time. | Select CAB on an audio panel. Or untick **Require CAB selected**, or tick **FO answers cabin calls on the ground**. |
| No small talk in the whole cruise | **Chattiness** is `0`, you said *"quiet please"*, or the cruise was short. | Set **Chattiness** to `1` or more on **FO Persona**. |
| The FO answers *"I don't have a verified answer for that"* | A number in the answer could not be checked against the flight data, or the language model was too slow. | Ask again in other words. Check the language model: [chapter 15](15-language-model.md). |
| The VOICE list shows "… is off — Settings → Language Model (LLM) → Used by: Ask the First Officer" | The card **Ask the First Officer** is not enabled. | Tick **Enabled** on that card and **Save**. |
| The Checklists page shows "NO CHECKLIST FILES FOUND IN …" | The checklist folder is empty or the files cannot be read. | Look at the folder that the message names. Put your checklist files back there. |
| Your changed abnormal procedure is not used | The files are read only when the app starts. | Restart the app. Look for a banner that names a file with an error. |

For anything else: reproduce it, then use **Export diagnostics** on the Logs page.

## Related chapters

- [Voice First Officer](03-voice-fo.md): what the FO and the purser say, in detail.
- [Settings reference](04-settings-reference.md): every section, and the list "User-editable
  content files" (checklists, abnormals, `phrases.json` for the FO's acknowledgements).
- [Language model](15-language-model.md), [Speech recognition server](16-speech-recognition-server.md),
  [SayIntentions](17-sayintentions.md), [Voices](10-voices.md), [GSX settings](20-gsx-settings.md).
- [Troubleshooting](05-troubleshooting.md) and [Diagnostics](13-diagnostics.md).

---

**Next:** [Scenarios](22-scenarios.md) · [Manual contents](README.md)
