# Every setting, page by page

This chapter lists each setting of the settings pages: where it is, its start value and what it does.
Use it to look a setting up. The other chapters tell you which settings to change for a feature.

Available from **1.0.0-rc.20**.

## How to read it

- The headings follow the settings menu: the group, then the page. The address after the page name opens it.
- **Card** is the box on the page that holds the setting. *(top of the page)*: the setting is above the first card.
- **Start value** is the value of a new installation. *on* and *off* are a tick box. *(empty)* is an empty field.
- **Adv.** = *yes*: the setting shows only when **Show advanced settings** (top of the menu) is ticked. Leave these as they are.
- The fastest way to a setting is the search box at the top of the settings menu: type a word of its name.
- Tables with one line for each item (the callouts, the flow checks, the cockpit switches, your screens, the audio mappings) are not in this list. See [chapter 26](26-flight-deck-options.md), [chapter 24](24-cockpit-switches.md), [chapter 14](14-screen-fov.md) and [chapter 9](09-remote-mixer.md).

## Setup

### Setup → Connections

`http://localhost:5320/settings/setup/connections`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Audio control** | Features | on |  | Audio panel knobs and latches set app volumes. |
| **DFD database path** | Nav Data | (empty) |  | The .s3db file or its folder. ProSim's Navdata folder works. Empty looks next to the SDK. |
| **GSX ground services** | Features | on |  | Departure services, doors, jetway, pushback and arrival through GSX Pro. |
| **ProSim host** | ProSim Connection | `localhost` |  | Name or IP address of the PC that runs ProSim System. |
| **ProSim SDK folder** | ProSim Connection | (empty) |  | The folder that contains ProSimSDK.dll. Empty keeps ProSim off. |
| **API key** | ProSim Connection | (empty) |  | Only newer ProSim builds use one. Leave empty otherwise. |
| **Reconnect interval** | ProSim Connection | `2000` ms | yes | Wait between connection tries. |
| **Button press hold** | ProSim Connection | `150` ms | yes | How long the app holds a push button in ProSim. |
| **Gap between button presses** | ProSim Connection | `120` ms | yes | The shortest wait between two button presses. |
| **ProSim stall limit** | ProSim Connection | `15` s | yes | With no answer from ProSim for this long, the app makes the connection again. |
| **Data silence warning** | ProSim Connection | `30` s | yes | With no data from ProSim for this long, the app writes one warning in the log. It does not connect again. |
| **Check ProSim's options on connect** | ProSim Setup Check | on |  | Reads the IOS options this app depends on and shows which ones differ. Never changes anything by itself. |
| **Warn about missing set-up (SimBrief pilot ID, duty day)** | ProSim Setup Check | off |  | Shows a warning on Flight Status and on the GSX Status board when ProSim has no SimBrief pilot ID, or when a flight plan is loaded and no duty day is open. The First Officer says it once and offers to start the duty day. |
| **Voice First Officer** | Features | on |  | Spoken checklists, callouts, briefings and voice commands. |
| **Check for updates** | Updates | on |  | Fails silently offline. Never delays startup. |
| **Check again every** | Updates | `24` h |  |  |

### Setup → Web Interface & Remote Access

`http://localhost:5320/settings/setup/web`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Command API** | Stream Deck & External Tools | off |  | Needed by the Stream Deck plugin. Always needs the access token. |
| **Access token on this PC too** | Stream Deck & External Tools | on |  | On: a tool on this PC needs the access token to send commands. Off: any program on this PC can send commands without it. |
| **Enable HTTPS** | Web Interface | off |  | A second, secure address beside the normal one. Needed for keep-awake and the installed app on tablets. Takes effect after a restart. |
| **HTTPS port** | Web Interface | `5321` |  | Beside the HTTP port above; open it on the firewall too. |
| **Certificate file (PFX)** | Web Interface | (empty) |  | Full path of the .pfx / .p12 file with the private key. |
| **Certificate password** | Web Interface | (empty) |  | Stored encrypted on this PC and Windows account. Never logged. |
| **Name** | (one card for each PC, with the name of the PC) | (empty) |  | Your label for it — what the log shows. |
| **Wake at startup** | (one card for each PC, with the name of the PC) | on |  | Off keeps the row for the Send now button only. |
| **MAC address** | (one card for each PC, with the name of the PC) | (empty) |  | For example AA:BB:CC:DD:EE:FF. |
| **Broadcast address** | (one card for each PC, with the name of the PC) | `255.255.255.255` | yes | 255.255.255.255, or your subnet's broadcast such as 192.0.2.255. |
| **Port** | (one card for each PC, with the name of the PC) | `9` | yes | Usually 9. |
| **Port** | Web Interface | `5320` |  | Takes effect after an app restart. |
| **Allow other devices (LAN)** | Web Interface | off |  | Tablets and other PCs can open this page. |

### Setup → Appearance & Units

`http://localhost:5320/settings/setup/appearance`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Final call at passengers on board** | Flight Status card | `90` % | yes | The gate monitor shows FINAL CALL once this share of the planned passengers has boarded; 100 = off |
| **Final call before departure time** | Flight Status card | `10` min | yes | Also FINAL CALL this many minutes before STD (OFP, or the Loadsheet page entry); 0 = off |
| **Weather card refresh** | Flight Status card | `10` min | yes | How often the local / destination weather cards re-read the METAR; they also refresh on every OFP fetch |
| **Top of descent notice** | Flight Status card | `10` min | yes | How long before the estimated top of descent the app records the 'top of descent approaching' moment, once per flight; 0 = off. The estimate uses the 3:1 rule on the direct distance to the destination |
| **Split-flap animation** | Units & Display | on |  | Animate the header displays; off snaps characters instantly |
| **Weight unit source** | Units & Display | `app` |  | App = the unit below; Aircraft = follow ProSim's weight unit |
| **Weight unit** | Units & Display | `kg` |  | Display only; values are stored in kg |

### Setup → Notifications

`http://localhost:5320/settings/setup/notifications`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Send notifications** | Notifications | off |  | Off: nothing leaves this PC. On: each target below gets the milestones it has ticked. |
| **Failure cooldown** | Notifications | `60` s | yes | How long a target is left alone after a failed send. |
| **Send timeout** | Notifications | `5` s | yes | Per send. A slow service is treated as failed after this. |
| **Holdover warning** | Notifications | `5` min | yes | Minutes of deice holdover time left when 'holdover expiring' is sent. |
| **Name** | (one card for each target, with the name of the target) | (empty) |  | Your label for it — what the log and the result line show. |
| **Kind** | (one card for each target, with the name of the target) | `Ntfy` |  | ntfy = a topic on ntfy.sh or your own server. Discord = a channel webhook. Webhook = any https address that takes a JSON POST (schema in docs/integrations/notifications.md). |
| **URL** | (one card for each target, with the name of the target) | (empty) |  |  |
| **Bearer token** | (one card for each target, with the name of the target) | (empty) |  | Optional. Sent as 'Authorization: Bearer …'. Stored encrypted on this PC; never logged. |

## Before Flight

### Before Flight → Flight Plan (OFP)

`http://localhost:5320/settings/before-flight/ofp`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **SimBrief download attempts** | SimBrief / VDGS | `3` | yes | How many times the app tries to get the flight plan from SimBrief before it reports a failure. |
| **Diversion workflow** | Diversion | off |  | "Divert to the alternate" or the Diversion card: progress, weather, briefing, GSX gate, logbook and the day follow the new destination; the company is told by ACARS. |
| **Remember the flight across a restart** | After a restart in flight | on |  | Keeps the OFP, block and flight times, fuel log, minima, chrono and the once-per-flight latches; restored only when the aircraft and the EFB still match the saved flight. Nothing is written to the EFB on restore |
| **Ignore a saved flight older than** | After a restart in flight | `18` h |  | A saved flight older than this is dropped at startup — the flight it belonged to is over |
| **Reload SimBrief in GSX on a new OFP** | SimBrief / VDGS | off |  | Click GSX's own 'SimBrief' menu line once per new flight plan, so the VDGS shows the right flight number, destination and departure time. |
| **Reload SimBrief with GSX's own command** | SimBrief / VDGS | off |  | Use GSX's own reload command instead of searching its menus for a SimBrief line. Needs GSX 4.0.9 or later. |
| **Warn when GSX has another flight plan** | SimBrief / VDGS | off |  | Show a warning on the GSX status card when the plan GSX has loaded is not ours, with the reload button next to it. |
| **Additional Services pages to search** | SimBrief / VDGS | `4` |  | How many 'Next Page' turns of GSX's Additional Services menu the reload walks looking for the 'Reload Simbrief' row. |

### Before Flight → Loadsheet & Fuel

`http://localhost:5320/settings/before-flight/loadsheet`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Preliminary loadsheet when refuel starts** | Loadsheets | on |  | Generate and send the prelim as GSX refueling begins |
| **Preliminary loadsheet before departure time** | Loadsheets | off |  | Also send the prelim at STD minus the offset below |
| **Prelim offset before STD** | Loadsheets | `30` min | yes |  |
| **Final loadsheet when boarding completes** | Loadsheets | on |  |  |
| **Final loadsheet delay** | Loadsheets | `90` to `150` s |  | Random dispatcher delay before the final goes out |
| **Send final figures to the MCDU** | Loadsheets | off |  | Push ZFW, ZFWCG and block fuel into INIT B when the final is produced |
| **Last-minute change check** | Last-Minute Changes | off |  | Within the tolerances the FO reads the change and an LMC block stands under the final; beyond them the captain is asked for a revised final. |
| **Max passenger difference** | Last-Minute Changes | `4` |  | Beyond this a revised loadsheet is required. |
| **Max weight difference** | Last-Minute Changes | `300` kg |  | Zero-fuel or take-off weight. |
| **Max MAC shift** | Last-Minute Changes | `0.5` % |  |  |
| **Revise without asking** | Last-Minute Changes | off |  | Beyond tolerance, issue the revised final straight away. |
| **Fuel decision at dispatch** | Fuel decision | off |  | After the OFP import the FO reads the destination TAF at the ETA and asks "take it?" when holding fuel is advised. |
| **Holding burn** | Fuel decision | `2200` kg/h |  | A320 holding fuel flow behind every minutes ↔ kilos figure. |
| **Holding for thunderstorms** | Fuel decision | `20` min |  |  |
| **Holding for marginal weather** | Fuel decision | `15` min |  | Ceiling within 500 ft or visibility within 1000 m of the minima. |
| **Holding for below minima** | Fuel decision | `30` min |  |  |
| **Remember fuel on board** | Fuel Memory | on |  | Save the fuel on board at arrival and load it back next session. |
| **Default FOB** | Fuel Memory | `3000` kg |  | Fuel loaded when nothing is saved for this aircraft yet. |

### Before Flight → Duty Day & Company

`http://localhost:5320/settings/before-flight/company`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Enabled** | Company Channel | on |  |  |
| **Read the loadsheet automatically** | Company Channel | off |  | Before departure, as soon as the final loadsheet is in. Off: only on "request loadsheet" or the web button. |
| **Save the spoken loadsheet** | Company Channel | on | yes | Written beside the session log as *.loadsheet.txt, with the raw EFB loadsheet. |
| **Cruise messages** | Company Channel | off |  | A short company message in the cruise, some flights. |
| **Cruise message probability** | Company Channel | `0.15` |  | 0.15 is about one flight in seven, drawn once per flight. |
| **ACARS chime before messages** | Company Channel | on |  | The double beep before a company delivery. |
| **Movement messages** | Company Channel | off |  | An ACARS MVT message to the cockpit at take-off (AD with the ETA) and on blocks (AA). |
| **Read the movement message aloud** | Company Channel | off |  | The FO says "movement message sent" after each uplink. |
| **Delay codes** | Company Channel | off |  | When you leave the gate later than the schedule plus the tolerance, the FO asks for the IATA delay code. |
| **On-time tolerance** | Company Channel | `15` min |  | Minutes after the scheduled departure that still count as on time. Airlines use 15. |
| **Track duty days automatically** | Company Day | on |  | On by default since 1.0 (ADR-0019). Off: saying start duty day and the /day page still work by hand. |
| **Start at the first preflight** | Company Day | on |  |  |
| **Post-flight allowance** | Company Day | `15` min |  | Minutes added after the last on-blocks for the duty figure. |
| **Auto-close after idle** | Company Day | `300` min |  | Close an open day this long after the arrival let go of the aircraft (deboarding complete, else on-blocks) with no new plan and no end of duty. 0 = never. Phase changes and app restarts do not reset it. |
| **FO offers to end the day after** | Company Day | `10` min |  | Once cold and dark, parked, with no plan for this long, the FO asks once: "Captain, is that the end of our duty day?" Yes ends the day; no or silence leaves it open. 0 = never ask. |
| **Planned rotations folder** | Company Day | (empty) | yes | One JSON file per planned day. The README.txt in the folder shows the format. Empty uses the folder shown. |
| **Speak the turnaround summary** | Company Day | on |  | At on-blocks: block time, schedule delta, open tech-log items. |
| **Day-state file** | Company Day | (empty) | yes | Empty uses the file shown. |
| **FDP warning** | Company Day | off |  | A line on the Day page and one spoken line at the turnaround when the next sector would run past the EASA basic maximum for your report time and sector count. |
| **Report before first session** | Company Day | `60` min |  | Minutes before the day's first session the report time is assumed, when the rotation file has none. |
| **Enabled** | Post-flight Debrief | on |  |  |
| **Length** | Post-flight Debrief | `full` |  | Brief leaves out the activity counts and the fuel-used lines. |

### Before Flight → Tech Log & Logbook

`http://localhost:5320/settings/before-flight/techlog`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Enabled** | Pilot Logbook | on |  |  |
| **Logbook file** | Pilot Logbook | (empty) | yes | Empty uses the file shown. |
| **Enabled** | Tech Log & MEL | on |  |  |
| **Rectify on the due date** | Tech Log & MEL | off |  | Close open defects by itself when their MEL due date passes. |
| **Random wear** | Tech Log & MEL | off |  | A small chance per flight of a benign cabin defect appearing at shutdown, from the wear pool. |
| **Offer tech-log entries after an abnormal** | Tech Log & MEL | on |  | After shutdown the FO offers to log each abnormal handled this flight. Silent on a normal flight. |
| **Raise walkaround defects on the first yes** | Tech Log & MEL | off |  | Your yes to the walkaround's “shall I raise it?” enters the item at once. The FO says “Logged: …” and does not ask “Confirm?” again. Other tech-log entries keep their confirm. |
| **Open items in the briefings** | Tech Log & MEL | on |  | The departure briefing names the open items; the arrival briefing only those that affect the landing. |
| **Flag checklist lines** | Tech Log & MEL | off |  | A spoken checklist line about a system with an open item gets 'note, open tech log item: …' after the challenge. Off by default: the tech log is read at duty start and in the briefings, not on checklist lines. |
| **Tech-log file** | Tech Log & MEL | (empty) | yes | Empty uses the file shown. |
| **Wear-pool file** | Tech Log & MEL | (empty) | yes | Empty uses the shipped pool beside the exe. |
| **Category A** | Tech Log & MEL | `3` days |  |  |
| **Category B** | Tech Log & MEL | `3` days |  |  |
| **Category C** | Tech Log & MEL | `10` days |  |  |
| **Category D** | Tech Log & MEL | `120` days |  |  |

## Ground Services

### Ground Services → GSX Link & Operators

`http://localhost:5320/settings/ground/link`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Reconnect interval** | Connection | `5000` ms | yes | First wait after a lost connection. |
| **Reconnect ceiling** | Connection | `60000` ms | yes | Longest wait between retries. |
| **Command timeout** | Timeouts | `10000` ms | yes |  |
| **Menu open timeout** | Timeouts | `5000` ms | yes |  |
| **Intent verify timeout** | Timeouts | `5000` ms | yes |  |
| **Trigger confirm timeout** | Timeouts | `10000` ms | yes | How long a service call may go unanswered before it is sent again. |
| **Auto-select operator** | Operator Selection | on |  | Pick the ground handler and the caterer by itself, so GSX never asks. |

### Ground Services → Departure Services

`http://localhost:5320/settings/ground/departure`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Ground automation** | Automation | on |  | Let the app answer GSX questions and run the service sequence. |
| **Hardware next-service button** | Automation | on |  | A cockpit switch calls the next departure service. |
| **Trigger dataref** | Automation | (empty) | yes | ProSim switch dataref, e.g. system.switches.S_ASP_CAB_SEND. |
| **Trigger value** | Automation | `0` | yes | Value that fires it. |
| **Auto-start departure services** | Automation | off |  | Start the departure services by itself once the aircraft is ready. |
| **Ground preparation start** | Automation | `auto` |  | When ground preparation (reposition, ground power, jetway) begins. |
| **Turnaround auto-start delay** | Automation | `30` s | yes | How long the next flight plan must have been loaded at the stand before a turnaround starts itself. |
| **Ask before a turnaround starts** | Automation | off |  | The First Officer asks "Next plan loaded — commence ground services?" and starts on yes. |
| **Wait for OFP before departure services** | Automation | on |  | Wait for the SimBrief flight plan before calling any service. |
| **Tell me when a service is stuck on its way** | Automation | off |  | When GSX shows a departure service as requested for longer than the time below (the vehicles do not come), the departure board says so and shows a Skip button, and the First Officer says it once. |
| **Minutes before the notice** | Automation | `8` min | yes | How long a service may be 'requested' in GSX before the notice. |
| **Verify aircraft state at session start** | Cold & Dark Check | on |  | Check the cockpit switches against the cold-and-dark state at session start. |
| **First Officer announces mismatches** | Cold & Dark Check | on |  | The First Officer reads out the first few mismatches. |

### Ground Services → Refuel & Boarding

`http://localhost:5320/settings/ground/refuel`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Refuel call** | Refuel | `automatic` |  | When the fuel truck is called. |
| **Refuel sync** | Refuel | on |  | Fill the ProSim tanks while the GSX hose is connected. |
| **Refuel rate** | Refuel | `25` kg/s |  | Kilograms per second. |
| **Refuel method** | Refuel | `fixedRate` |  | Fixed: a set rate. Dynamic: the fill always takes the time target. |
| **Time target** | Refuel | `300` s |  | How long the fill takes. |
| **Skip refuel when FOB exceeds plan** | Refuel | on |  | Do not call the truck when the aircraft already carries the planned fuel. |
| **Finish refuel on hose disconnect** | Refuel | off |  | Jump to the planned fuel at once if the hose disconnects early. |
| **Allow defuel** | Refuel | off |  | Let the truck take fuel out when the target is below what is on board. |
| **Boarding sync** | Boarding | on |  | Fill the ProSim seats and holds as GSX counts passengers and bags aboard. |
| **Randomize pax no-shows / extras** | Passengers | off |  | Some booked passengers do not show up, and some extras appear. |
| **Chance per seat** | Passengers | `0.03` |  | 0.03 is 3 percent per seat. |
| **Weight per bag** | Passengers | `15` kg |  |  |

### Ground Services → Doors, Jetway & Equipment

`http://localhost:5320/settings/ground/doors`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Place ground equipment** | Ground Equipment | on |  | Place the ground power unit and the chocks at session start. |
| **Connect PCA** | Ground Equipment | (empty) |  | When to connect pre-conditioned air (PCA). |
| **Override PCA state** | Ground Equipment | on | yes | Disconnect PCA that a saved panel state left connected when the setting above forbids it. |
| **Connect GPU with APU running** | Ground Equipment | on |  | Connect ground power even when the APU already powers the aircraft. |
| **Gradual removal during pushback** | Ground Equipment | off |  | Remove ground power when external power goes off after it was on, and the chocks when the park brake is set. |
| **Arrival chock delay** | Ground Equipment | `10` to `20` s |  | Random wait after parking before the chocks go in. |
| **Connect at session start** | Jetway / Stairs | on |  | Connect the jetway or stairs when the session starts at the gate. |
| **Connect when departure services start** | Jetway / Stairs | off |  | Connect the jetway or stairs when the departure services start. |
| **Remove stairs after departure services** | Jetway / Stairs | `onlyJetway` |  | When to remove the stairs after the departure services. |
| **Remove jetway/stairs on final loadsheet** | Jetway / Stairs | on |  | Retract the jetway or stairs when the final loadsheet is sent. |
| **Connect on arrival** | Jetway / Stairs | on |  | Connect the jetway or stairs after parking, before deboarding. |
| **Reposition at startup** | Ground Equipment | on |  | Run GSX's Reposition Aircraft once at session start. |
| **Disable ProSim's native GSX integration** | Ground Equipment | on | yes | Turn off ProSim's own GSX automation so the two never fight. |
| **Door automation** | Doors | on |  | Lets the app open and close doors for the ground services. |
| **Suppress GSX door messages** | Doors | on | yes | Hide GSX's own door prompts while this app drives the doors. |
| **Cargo door open delay** | Doors | `2` s |  | Wait after boarding or deboarding begins. |
| **Cargo door close delay** | Doors | `16` s |  | Wait after the loader finishes. |
| **Keep cargo doors open after unload** | Doors | off |  | Leave the cargo doors open after unloading. |
| **Close each cargo door when its hold is unloaded** | Doors | off |  | On arrival, close each cargo door when GSX has finished unloading its own hold, instead of both when deboarding completes. |
| **Passenger doors follow stairs** | Doors | on |  | The rear passenger door opens when the stairs arrive and closes when they leave. |
| **Service doors follow catering** | Doors | on |  | The right-side service doors open and close for the catering truck. |
| **Catering door** | Doors | `auto` |  | The service door your GSX aircraft profile sends the catering truck to. Auto learns it the first time GSX asks for a door; pick a door to override. The Diagnostics GSX page draws the catering box beside it. |
| **Cargo doors follow loading** | Doors | on |  | The cargo doors open for the loaders and close when each loader finishes. |
| **Open cargo doors on boarding active** | Doors | on |  | Both cargo doors open shortly after boarding or deboarding starts. |
| **Keep cargo doors open after loading** | Doors | off |  | Leave the cargo doors open until boarding completes. |
| **Close doors on final loadsheet** | Doors | on |  | Close all doors when the final loadsheet is sent. |

### Ground Services → De-icing & GSX Questions

`http://localhost:5320/settings/ground/deicing`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Request de-icing from the weather** | De-Icing | `off` |  | Let the app decide from the outside air temperature and the departure METAR whether this departure needs de-icing. |
| **OAT threshold** | De-Icing | `3` °C |  | De-icing is considered at or below this outside air temperature (ProSim's OAT, else the METAR). |
| **Require precipitation or frost** | De-Icing | on |  | Cold alone is not enough: the departure METAR must show snow, freezing precipitation, ice pellets, rain while cold, freezing fog, or a dew-point spread of 3 °C or less. |
| **When to ask** | De-Icing | `whenStepIsNext` |  | When the policy runs and the First Officer asks. |
| **Where to de-ice** | De-Icing | `stand` |  | At the stand, or at a pad after the pushback. |
| **Answer timeout** | De-Icing | `5` min | yes | How long the question stands before it counts as no. The FO's silence never decides it — say 'request de-icing' or 'no de-icing', or use the Status board buttons, until this runs out. |
| **Remind me of an unanswered de-icing question** | De-Icing | off |  | In icing conditions an unanswered question is not counted as no: it stays on the Status board and the FO asks once more at the Before Start checklist and once when you request pushback. |
| **Packs procedure** | De-Icing | off |  | The FO calls 'De-icing starting — packs off, ditching on' when the de-icing crew arrives and 'De-icing complete — packs on, ditching off' when it leaves, and checks the overhead lights twenty seconds later (one reminder if they disagree). |
| **Skip Follow-Me question** | Skip Questions / Pop-ups | on |  | Never ask about the Follow-Me car. |
| **Answer crew questions** | Skip Questions / Pop-ups | on |  | Answer GSX's crew boarding questions by itself. |
| **Crew boarding answer** | Skip Questions / Pop-ups | `Both` |  | Who boards through GSX's crew menu. |
| **Suppress crew question entirely** | Skip Questions / Pop-ups | off |  | Tell GSX up front that no crew boards, so it never asks. |
| **Confirm pushback request** | Skip Questions / Pop-ups | on |  | Answer "Do you want to request pushback" with yes. |
| **Tug question during boarding** | Skip Questions / Pop-ups | `no` |  | Answer to GSX's "Attach pushback tug" question during boarding. |
| **Call pushback when tug attached** | Skip Questions / Pop-ups | `afterFinalLoadsheet` |  | When to call the pushback if the tug is already attached. |
| **Auto-accept de-ice offer** | De-Icing | off |  | Accept GSX's own 'Ice warning' offer and pick the fluid by itself. |
| **De-ice fluid** | De-Icing | `Type IV` |  | Answers GSX's 'Select fluid type' menu — for GSX's offer and the app's own request alike. |
| **Concentration** | De-Icing | `75` |  | Answers GSX's 'Select concentration' menu (percent). The holdover card says where its fluid came from: GSX's own LVAR, these menu answers, or the settings when nothing confirmed it. |

### Ground Services → Pushback

`http://localhost:5320/settings/ground/pushback`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Default direction** | Pushback Direction | `auto` |  | Your own choice for the flight always wins: say 'tail left', 'tail right' or 'push back facing north' to the FO, or press a Korry button on the OFP page. |
| **Ask when unsure** | Pushback Direction | on |  | In Auto mode, when no confident suggestion exists, the FO asks you (on) or GSX's menu is left open quietly (off). |
| **Beacon-orchestrated pushback sequence** | Pushback | on |  | Beacon on runs the pushback sequence. |
| **Close the doors** | Beacon Sequence Steps | on |  | Step 1. Close every open door. |
| **Retract the jetway or stairs** | Beacon Sequence Steps | on |  | Step 2. Retract the jetway or remove the stairs. |
| **Clear the ground equipment** | Beacon Sequence Steps | on |  | Step 3. Remove ground power, chocks and conditioned air. |
| **Ask ATC for push and start** | Beacon Sequence Steps | on |  | Step 4. The FO asks ATC for push and start on COM1 and waits for the approval. |
| **Call the pushback** | Beacon Sequence Steps | on |  | Step 5. Call the GSX pushback when everything is ready. |
| **Push clearance wait** | Beacon Sequence Steps | `120` s |  | How long to wait for ATC's approval before calling the pushback anyway. |
| **Confirm good engine start** | Pushback | on |  | Answer GSX's 'Confirm good engine start' for you once an engine runs with the park brake set. |
| **Release the steering after pushback** | Pushback | on |  | When the tug has gone, clear GSX's 'aircraft held' flag if GSX left it set. |
| **Doors close delay** | Beacon Sequence Delays | `10` to `20` s |  |  |
| **Jetway retract delay** | Beacon Sequence Delays | `10` to `25` s |  |  |
| **Equipment clear delay** | Beacon Sequence Delays | `10` to `20` s |  |  |

### Ground Services → Arrival

`http://localhost:5320/settings/ground/arrival`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Arrival gate** | Arrival & Deboarding | (empty) |  | Gate to request from GSX on arrival. |
| **Tell GSX the stand at the start** | Stand Knowledge | on |  | During ground preparation the app selects, in GSX, the stand the aircraft is on. |
| **Answer GSX's position menu with the arrival gate** | Arrival & Deboarding | off |  | When GSX itself asks 'Select Position at …' after landing, pick your arrival gate in it: the facility whose range covers the gate, then the row that names it. |
| **Airport list pages to search** | Arrival & Deboarding | `4` |  | How many 'Next Page' turns of GSX's in-flight 'Select airport' list the app walks looking for the destination. |
| **Ask which stand when GSX splits the gate** | Arrival & Deboarding | on |  | When the scenery has the gate only as suffix variants (W36 → 36A / 36B) and neither your text nor a lone jetway decides, ask you once — buttons on the OFP page and the Status section, and the FO's question. |
| **Read GSX profiles and scenery for stands** | Stand Knowledge | on |  | Turn a typed gate like W40 into the stand the scenery and GSX know, before sending it. |
| **GSX profile folder** | Stand Knowledge | (empty) |  | GSX's own airport profile folder. Empty uses the folder shown. |
| **Deboarding sync** | Arrival & Deboarding | on |  | Empty the ProSim seats and holds as GSX counts passengers off. |
| **Call deboarding on arrival** | Arrival & Deboarding | on |  | Call deboarding by itself once parked. |
| **Stable-parked hold time** | Arrival & Deboarding | `10` s |  | How long the aircraft must be parked before the arrival services begin. |

### Ground Services → Ground Voices

`http://localhost:5320/settings/ground/voices`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Voice requests for ground services** | Ground Service Voices | on |  | Ask for services by voice: 'request boarding', 'cockpit to ground', 'request pushback'. |
| **Ground service voices** | Ground Service Voices | on |  | One switch for every voice that speaks on its own about a ground service. |
| **Parking position advisory** | First Officer Advisories | on |  | The First Officer tells you when GSX does not recognise the parking position. |
| **Dropped call advisory** | First Officer Advisories | on |  | The First Officer tells you when ground did not pick up a service call. |

## Flight Deck

### Flight Deck → Callouts

`http://localhost:5320/settings/flight-deck/callouts`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Callouts enabled** | Standard Callouts | on |  | Master switch for every standard callout. |
| **Callout check interval** | Standard Callouts | `100` ms | yes | How often the FO reads the aircraft data for callouts. 50 ms is the minimum. Applies after an app restart. |
| **Transition reminders** | Transition Reminders | off |  | Climbing through the transition altitude still on QNH: "Transition altitude. Standard, please." Descending through the transition level still on standard: "Transition level. QNH one zero one three, please." |
| **Patience** | Transition Reminders | `30` s |  | Seconds past the crossing before the FO speaks. You normally set it yourself first. |

### Flight Deck → Placards, Limits & Approach Gates

`http://localhost:5320/settings/flight-deck/placards`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Max tailwind, takeoff** | Wind and Runway Limits | `15` kt |  |  |
| **Max tailwind, landing** | Wind and Runway Limits | `15` kt |  |  |
| **Max crosswind, takeoff** | Wind and Runway Limits | `38` kt |  | Dry runway, gust included. |
| **Max crosswind, landing** | Wind and Runway Limits | `38` kt |  | Dry runway, gust included. |
| **Max crosswind, wet runway** | Wind and Runway Limits | `33` kt |  |  |
| **Max crosswind, RWYCC 5** | Wind and Runway Limits | `25` kt |  |  |
| **Max crosswind, RWYCC 4** | Wind and Runway Limits | `20` kt |  |  |
| **Max crosswind, RWYCC 3** | Wind and Runway Limits | `15` kt |  |  |
| **Max crosswind, RWYCC 2** | Wind and Runway Limits | `10` kt |  |  |
| **Max crosswind, RWYCC 1** | Wind and Runway Limits | `5` kt |  |  |
| **Gate in use** | Approach Gates | on |  |  |
| **Height** | Approach Gates | `0` ft AGL |  | Radio altitude of the gate. 0 switches the gate off. |
| **Maximum sink rate** | Approach Gates | `1000` fpm |  |  |
| **Speed below VLS allowed** | Approach Gates | `5` kt |  |  |
| **Speed above VLS allowed** | Approach Gates | `20` kt |  |  |
| **Gear down required** | Approach Gates | on |  |  |
| **Minimum flap lever** | Approach Gates | `3` |  | The flap lever must be at this position or further. |
| **Say "stabilized" when the gate passes** | Approach Gates | off |  | Off: the FO speaks at this gate only when the approach is unstable. |
| **Enabled** | Placard Advisories | on | yes |  |
| **Warn within** | Placard Advisories | `5` kt | yes | Speak the approaching call this close below the limit, while accelerating. |
| **Cooldown** | Placard Advisories | `15` s | yes | Minimum time between two advisories of the same kind. |
| **Approaching flap limit** | Placard Advisories | `speed, approaching flap limit` | yes |  |
| **Flap limit exceeded** | Placard Advisories | `speed, flap limit` | yes |  |
| **Gear limit exceeded** | Placard Advisories | `speed, gear limit` | yes |  |
| **Gear extended (VLE)** | Gear Limits | `280` kt |  | The FO warns when you fly faster than this with the gear down. 0 turns the warning off. |
| **Gear extension (VLO down)** | Gear Limits | `250` kt |  | "Gear down" is refused above this speed. 0 turns the check off. |
| **Gear retraction (VLO up)** | Gear Limits | `220` kt |  | "Gear up" is refused above this speed. 0 turns the check off. |
| **Stable approach check** | Approach Gates | on |  | At each gate the FO checks speed, sink rate, gear and flaps, and calls an unstable approach. |
| **Stable call** | Approach Gates | `stabilized` | yes |  |
| **Unstable call** | Approach Gates | `unstable, go around` | yes |  |
| **Thrust must be spooled up** | Approach Gates | off | yes | Adds a thrust check to every gate: the average N1 must be at or above the figure below. |
| **Minimum N1** | Approach Gates | `40` % | yes |  |

### Flight Deck → Flow Monitor

`http://localhost:5320/settings/flight-deck/flow`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Destination weather watch** | In-flight monitoring | off |  | From the cruise on, the FO tells you when the destination's visibility or ceiling crosses your limit, when the ATIS letter changes, or when the wind turns into a tailwind on the planned landing runway. |
| **Visibility limit** | In-flight monitoring | `1500` m |  |  |
| **Ceiling limit** | In-flight monitoring | `500` ft |  |  |
| **Tailwind limit** | In-flight monitoring | `5` kt |  | A tailwind component above this on the planned landing runway is announced |
| **Quiet period per change** | In-flight monitoring | `15` min |  |  |
| **Announce ATIS letter changes** | In-flight monitoring | on |  |  |
| **Repeat ATIS changes from ATC** | In-flight monitoring | off |  | When ATC broadcasts 'information Kilo is now current', the FO says the new letter and the QNH once. If your altimeter is on another QNH, the FO says what it shows. Works on the ground too, and does not need the destination weather watch. |
| **Flow monitor** | Flow Monitor Checks | on |  | One switch for all the checks of this card. |
| **Time between repeats** | Flow Monitor Checks | `60` s |  | The same reminder is not said again before this time. |
| **Flaps up by** | Flow Monitor Checks | `3000` ft AGL |  | Above this height in the climb, flaps that are still out give the reminder. |
| **Gear up by** | Flow Monitor Checks | `1000` ft AGL |  | The reminder comes when you climb above this height with the gear down. |
| **Fuel check** | In-flight monitoring | off |  | In the cruise the FO compares fuel on board with the SimBrief plan at your position and gives the estimated landing fuel. Also on 'fuel check'. |
| **Fuel check every** | In-flight monitoring | `30` min |  | Minutes between automatic checks in the cruise; 0 = on request only |
| **Shortfall margin** | In-flight monitoring | `300` kg |  | This far below plan (or more) the check is spoken as a warning |
| **Counts as on plan within** | In-flight monitoring | `100` kg |  | Smaller differences are 'on plan' instead of a figure |
| **Takeoff gross error check** | In-flight monitoring | off |  | One line before takeoff: the aircraft's weights against the final loadsheet, and the FMS flaps, flex and V-speeds against the last takeoff performance calculation. Also on 'gross error check'. |
| **Automatic** | In-flight monitoring | on |  | Off = only when you ask for it |
| **Zero fuel weight tolerance** | In-flight monitoring | `500` kg |  |  |
| **Block fuel tolerance** | In-flight monitoring | `300` kg |  |  |
| **V-speed tolerance** | In-flight monitoring | `3` kt |  |  |
| **Flex tolerance** | In-flight monitoring | `2` °C |  |  |
| **Check the fuel burn against the plan** | In-flight monitoring | off |  | In the cruise the FO compares the fuel burned between two fixes with the SimBrief plan and says, once per flight, when it is far from the plan. |
| **Fuel burn tolerance** | In-flight monitoring | `25` % |  | A cruise burn this far from the plan (more or less) counts as outside |
| **Read-backs** | In-flight monitoring | off |  | Say 'altimeter one zero one three', 'V speeds one four one, one four four, one four seven', 'runway two seven right' or 'minimums two one zero' and the FO checks it against the aircraft. |
| **Altimeter tolerance** | In-flight monitoring | `0.5` hPa |  |  |
| **V-speed tolerance** | In-flight monitoring | `1` kt |  |  |
| **Minimums tolerance** | In-flight monitoring | `10` ft |  |  |
| **Weather advisories** | Weather Advisories | on |  | One switch for the three advisories of this card. |
| **Icing reminder before takeoff** | Weather Advisories | off |  | In icing conditions with engine anti-ice off, the FO says “Icing conditions, engine anti-ice is off” once at the line-up. An “Anti Ice” checklist line answered in these conditions gets “Engine anti-ice is off”. |
| **Icing at or below** | Weather Advisories | `10` °C |  | Total air temperature at or below which icing is possible. |
| **Icing advisory: lowest SAT** | Weather Advisories | `-40` °C | yes | In flight, no icing advisory when the SAT is below this value (Airbus: -40 °C). Not used on the ground. |
| **Icing advisory: time before it comes** | Weather Advisories | `10` s | yes | Icing conditions must stay this long before the FO gives the advisory. |
| **Icing advisory: time before it ends** | Weather Advisories | `30` s | yes | Icing conditions must be gone this long before the advisory is closed. This stops a repeat at a cloud edge. |
| **Only with visible moisture** | Weather Advisories | on |  | Icing needs cloud or low visibility. Off: the temperature alone is enough. |
| **Visibility that counts as moisture** | Weather Advisories | `1500` m |  | At or below this visibility, fog or mist counts as visible moisture. |
| **Anti-ice not needed above** | Weather Advisories | `15` °C |  | Above this total air temperature, anti-ice that is still on gives the reminder. |
| **Wait before the anti-ice reminder** | Weather Advisories | `120` s |  | The condition must hold this long. A short warm layer gives no reminder. |
| **Temperature note from** | Weather Advisories | `10` °C |  | The note comes when the temperature differs this much from standard at the top of climb. |
| **Step-climb advice** | In-flight monitoring | off |  | In the cruise, near a planned step from the navlog, the FO says "planned step to flight level … at {fix}, captain" once per step. "When is our next step?" works any time. |
| **Step-climb advice lead** | In-flight monitoring | `20` nm |  | How far before the step fix the advice comes, direct distance. |
| **Wind limits** | In-flight monitoring | off |  | "Wind check" and "runway condition" by voice, and a wind-limit line in the departure and arrival briefings. |
| **Approach wind advisory** | In-flight monitoring | off |  | On the approach the FO says once when the destination wind puts the landing runway beyond a limit. |

### Flight Deck → Checklists

`http://localhost:5320/settings/flight-deck/checklists`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Allow manual ticks** | Checklists | off |  | Hand-tick auto-detected items on the Checklists page |

### Flight Deck → Briefings

`http://localhost:5320/settings/flight-deck/briefings`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Procedure source** | Briefings | `Auto` |  | Where the runway, SID, STAR and approach come from. |
| **Departure airport** | Manual Procedure Overrides | (empty) |  | ICAO, e.g. YSSY |
| **Departure runway** | Manual Procedure Overrides | (empty) |  | e.g. 16R |
| **SID** | Manual Procedure Overrides | (empty) |  | Identifier, e.g. FISHA1 |
| **Arrival airport** | Manual Procedure Overrides | (empty) |  | ICAO, e.g. YMML |
| **Arrival runway** | Manual Procedure Overrides | (empty) |  | e.g. 34 |
| **STAR** | Manual Procedure Overrides | (empty) |  | Identifier, e.g. RAZZI4 |
| **Approach** | Manual Procedure Overrides | (empty) |  | For example I16R. Empty picks the best published approach, ILS first. |
| **Enabled** | Missed-Approach Re-brief | on |  | Waits for the delay and gear up, so you fly first. |
| **Delay** | Missed-Approach Re-brief | `15` s | yes |  |
| **Hard ceiling** | Missed-Approach Re-brief | `30` s | yes | Speaks by this time even if the gear never comes up. |
| **Takeoff emergency brief** | Emergency Briefing & Threats | off |  | After the standard clauses the FO briefs the rejected-takeoff split, engine failure after V1, the acceleration altitude, the MSA, the return and the threats of the day. |
| **Arrival go-around brief** | Emergency Briefing & Threats | off |  | Adds the missed-approach altitude, the MSA and the go-around split to the arrival briefing. |
| **Ask for other threats** | Emergency Briefing & Threats | on |  | The FO ends with "any other threats, captain?" and notes your answer. |
| **Ask for questions after the briefing** | Briefings | on |  | The FO ends every briefing with "Any questions, captain?" — "no questions" gets "Briefing complete"; a question is answered, then "Anything else, captain?". |
| **Acceleration altitude** | Emergency Briefing & Threats | `1500` ft | yes | Above the airport. The FO adds the airport elevation when the DFD knows it. |
| **Thrust reduction altitude** | Emergency Briefing & Threats | `1500` ft | yes | Above the airport, same rule. |
| **Interactive capture** | Minima Capture | on |  | The FO asks, reads back, and arms the minimums callouts. |
| **Listen timeout** | Minima Capture | `15` s | yes | How long the FO waits for your answer. |
| **Max retries** | Minima Capture | `2` | yes | Failed tries before the brief goes on as not briefed. |
| **Check minimums against the runway** | Minima Capture | off |  | The FO asks again when a decision altitude is less than 200 ft or more than 1,500 ft above the runway. |
| **Ask my airport service** | Airport extras | off |  | Before a briefing the app asks your service for notes about the airport. The First Officer says at most two of them at the end: "From your airport notes: ...". |
| **Service address** | Airport extras | (empty) |  | The address of your service, e.g. http://localhost:8765. The app adds /v1/airport/ICAO. |
| **Token** | Airport extras | (empty) |  | Sent as a bearer token. Kept encrypted on this PC. Never logged. Empty when your service needs none. |
| **Timeout** | Airport extras | `2` s | yes | The longest a briefing waits for the service. 1 to 10 seconds. |

### Flight Deck → Abnormals & Drills

`http://localhost:5320/settings/flight-deck/abnormals`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Detect and announce failures** | ECAM Abnormals | on |  | Off: nothing is detected or announced. The memory drills can still be called by voice as rehearsals. |
| **Work the ECAM line by line** | ECAM Abnormals | on |  | Each action line waits for your confirm; a line with a check is verified against the aircraft. |
| **Answer window per line** | ECAM Abnormals | `20` s | yes | How long the FO waits for your answer before asking again. |
| **Verify mismatches tolerated** | ECAM Abnormals | `1` | yes | Discrepancies on a checked line before the FO offers continue or standby. |
| **Unanswered prompts before standby** | ECAM Abnormals | `3` | yes | After this many silent windows in a row the FO stops asking and stands by. 0 = ask forever. |
| **Rejected takeoff** | ECAM Abnormals | off |  | Say "stop" or "reject" on the roll, or pull both thrust levers to idle above 40 kt: the FO calls reverse green, decel, seventy knots and "aircraft stopped, park brake", then offers the open ECAM. |
| **Engine failure after V1** | ECAM Abnormals | off |  | One engine's N2 collapses between V1 and 400 ft while the other stays at takeoff thrust: "engine failure", then rudder, rotate, V2, positive climb — gear up, and ECAM actions at 400 ft. |
| **Enabled** | Scenarios | off |  | About one flight in ten gets a scenario: a pack fault, a generator, a fuel pump low pressure, a hydraulic reservoir, an IR fault, hot brakes after landing. The FO handles the ECAM, then asks: continue, return or divert? |
| **Chance per flight** | Scenarios | `0.1` |  | 0 to 1. 0.10 is roughly one scenario every ten flights. |
| **Allow major scenarios** | Scenarios | off |  | Engine fire, engine failure, APU fire. Off keeps the minor stuff that actually happens on the line. |
| **Takeoff scenarios** | Scenarios | off |  | An engine fire on the roll (an RTO cause) and an engine failure after V1 — only with the RTO and EFATO features on above. |
| **Floor in flight** | Scenarios | `1500` ft |  | Nothing is armed in flight below this height above ground. |
| **Show the planned scenario** | Scenarios | off |  | For testing: the STATUS page names it and 'any failures planned?' answers. Off keeps the surprise. |

### Flight Deck → MCDU & FO Duties

`http://localhost:5320/settings/flight-deck/mcdu`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Baro follow** | FO-side duties | off |  | The FO follows your altimeter: STD when yours goes to STD, your QNH when it comes back or changes. Also "QNH one zero one three" and "your side standard" by voice. |
| **EFIS commands** | FO-side duties | off |  | "Your range forty", "ND to arc": the FO's own ND range and mode. Say "your" or "ND" so your own words are never taken. |
| **ADIRS / FMGC cross-check** | FO-side duties | off |  | "Cross-check": ADIRS alignment, the INIT page against the plan, the PERF speeds against the computed figures. Runs once by itself when the FMGC init settles at the gate. |
| **Enabled** | MCDU | on |  | Read the MCDU, tune the ILS and change the arrival runway by voice. |
| **Allow actuation** | MCDU | off |  | Let the FO press MCDU keys. |
| **Verify pause** | MCDU | `3` s |  | The FO announces the change, then waits this long so you can cancel. |
| **Check the box: time on each page** | MCDU | `5` s |  | How long the FO reads each MCDU page during “check the box”. The whole check takes about ten times this. |
| **Check the box: offer to enter corrections** | MCDU | on |  | After the check the FO asks before it enters a value it knows. |

### Flight Deck → Sterile Cockpit

`http://localhost:5320/settings/flight-deck/sterile`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Enabled** | Sterile Cockpit | on |  | The FO holds non-essential speech below the ceiling. |
| **Ceiling** | Sterile Cockpit | `10000` ft MSL |  | Sterile below this altitude in climb, descent and approach. |
| **Drop Low-priority speech** | Sterile Cockpit | on |  | Advisories are dropped while sterile, never replayed. |
| **Normal-priority policy** | Sterile Cockpit | `Allow` |  | What happens to normal speech while sterile. |
| **Exempt cabin reports** | Sterile Cockpit | on |  | Cabin reports still come through while sterile. |

### Flight Deck → Steering

`http://localhost:5320/settings/flight-deck/steering`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **MSFS nose-wheel steering** | MSFS High-speed Steering | `Off` |  | What the app does with the largest nose-wheel angle of MSFS. Remove above 130 kt: the angle is 0 above 130 kt and in the air. Follow ProSim's nose wheel: from 40 kt MSFS can turn the nose wheel only as far as ProSim does. |
| **Follow margin** | MSFS High-speed Steering | `0.5` ° | yes | Only for Follow ProSim's nose wheel: the MSFS limit is ProSim's nose-wheel angle plus this margin. A smaller margin holds MSFS nearer to ProSim. |

## Radio & ATC

### Radio & ATC → SayIntentions Link

`http://localhost:5320/settings/radio/link`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Use SayIntentions** | Link & Frequency Monitor | off |  | Turns on every SayIntentions feature. |
| **API key** | Link & Frequency Monitor | `auto` |  | Auto reads the key from SayIntentions' flight.json. |
| **Manual API key** | Link & Frequency Monitor | (empty) |  | Used only with Manual. Never logged. |
| **Auto-tune frequency** | Link & Frequency Monitor | off |  | Tune the matched station before transmitting. |
| **Departure comms gate (legacy)** | Link & Frequency Monitor | on |  | Legacy: comms come back to you near the runway, using SayIntentions' own distance figure. |
| **Gate distance (legacy)** | Link & Frequency Monitor | `0.3` nm |  | Distance from the runway where the legacy gate hands comms back to you. |
| **Phraseology** | Link & Frequency Monitor | `icao` |  | How the FO says numbers on the radio. ICAO: 'decimal' in a frequency. FAA: 'point', and the flight number in groups ('Speedbird eight fifty'). UK: 'flight level one hundred'. Cockpit talk does not change. |
| **FO speaks the transmission** | Link & Frequency Monitor | on |  | The FO says the radio call out loud before it is sent. |
| **Wrong-frequency report** | Link & Frequency Monitor | on |  | The FO tells you when COM1 is not on the frequency ATC gave you. |
| **Wait before the report** | Link & Frequency Monitor | `60` s |  | How long COM1 may stay on another frequency first. |
| **Offer to tune** | Link & Frequency Monitor | on |  | The FO asks 'Shall I tune it?' instead of only telling you. |
| **Arrival gate from ATC** | Link & Frequency Monitor | off |  | Use the gate SayIntentions ATC assigns as the GSX arrival gate. |
| **Push-to-talk from the cockpit** | Link & Frequency Monitor | `none` |  | A ProSim PTT switch keys SayIntentions. Bind your sidestick or hand-mic button to that switch in ProSim first. |
| **SayIntentions PTT control** | Link & Frequency Monitor | `L:SIAI_CONTROL_PTT_COM` |  | Which SayIntentions radio or intercom the button keys. COM radio PTT is the one almost everybody needs. |

### Radio & ATC → Hand-over & Check-in

`http://localhost:5320/settings/radio/handover`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Hand the radios over by flight phase** | Radio Hand-over | off |  | The copilot has them at the gate, on the taxi and in the cruise; you take them at the holding point and on the approach. |
| **Gate: copilot takes the radios** | Radio Hand-over | on |  | When SayIntentions starts a flight on the ground the copilot handles clearance, push and start. |
| **FO announces hand-offs** | Radio Hand-over | on |  | While the copilot has the radios, the FO tells you each 'Contact … on …' ATC gives, on the ground and in the air. |
| **FO reads the taxi clearance** | Radio Hand-over | on |  | While the copilot has the radios, the FO reads ATC's taxi instruction out to you. |
| **Holding point: you take the radios** | Radio Hand-over | on |  | Taxiing out, close to the departure runway, the radios become yours for the takeoff request and clearance. |
| **Holding point distance** | Radio Hand-over | `0.3` nm |  | How close to the runway counts as the holding point — measured to the nearest point of the runway, so an intersection departure counts too. |
| **Tune Tower at the holding point** | Radio Hand-over | on |  | COM1 goes to Tower when you take the radios there, if a Tower frequency is known. |
| **Climb: copilot takes the radios back** | Radio Hand-over | on |  | After the takeoff clearance and the first departure hand-off, at the climb. |
| **Approach: you take the radios** | Radio Hand-over | on |  | For the landing clearance — at the approach, or as soon as ATC hands you to Tower in the descent. |
| **Taxi in: copilot takes the radios back** | Radio Hand-over | on |  | Once you are off the runway. |
| **Voice override** | Radio Hand-over | on |  | 'I have the radios' / 'you have the radios' flips who has them, at any time. |
| **FO line at the holding point** | Radio Hand-over | `Comms are yours, Captain — call the takeoff request when ready.` |  | Spoken when you take the radios at the holding point. |
| **FO line on the approach** | Radio Hand-over | `Comms are yours for the landing, Captain.` |  | Spoken when you take the radios for the landing. |
| **FO line when the copilot takes the radios** | Radio Hand-over | `I have the radios.` |  | Spoken at the gate, in the climb and on the taxi in. |
| **FO line when you take the radios by voice** | Radio Hand-over | `Your radios.` |  | Spoken after 'I have the radios'. |

### Radio & ATC → First Officer on the Radio

`http://localhost:5320/settings/radio/fo-radio`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **First Officer works the radios** | First Officer Works the Radios | off |  | The SayIntentions copilot is switched off. The FO reads every ATC instruction back, in its own voice, and sends it to ATC. |
| **ATC poll** | First Officer Works the Radios | `4` s | yes | How often the FO looks for a new ATC line. A line appears 1 to 4 seconds after ATC speaks. |
| **Tune COM1 on a hand-off** | First Officer Works the Radios | on |  | On “contact Tower on 119.355” the FO sets the frequency: standby first, then swap. ProSim datarefs, never a switch. |
| **Check in on the new frequency** | First Officer Works the Radios | on |  | After the hand-off the FO calls the new station with your level, the cleared level and the SID or STAR. |
| **Check-in delay** | First Officer Works the Radios | `4` s | yes | Seconds between the hand-off read-back and the check-in call. |
| **Wait for ATC to finish before the First Officer speaks** | First Officer Works the Radios | off |  | While ATC talks on COM1, the First Officer and the crew wait with what they have to say. |
| **Replies and checklist responses don't wait for other traffic** | First Officer Works the Radios | off |  | A reply to you (a checklist response, 'Checked', 'Disregarded', an answer) waits only when ATC talks to your aircraft, 3 seconds at most. |
| **Short wait at the start of other traffic** | First Officer Works the Radios | `1.5` s |  | A reply does not start in the first seconds of a new transmission: it can be a call for you. 0 = no wait. |
| **Don't wait for ATC when VHF1 is not audible** | First Officer Works the Radios | off |  | When you cannot hear VHF1, no spoken line waits for ATC. |
| **Where the app reads it** | First Officer Works the Radios | `acp` |  | Audio panel = the VHF1 button and volume of your audio panel in ProSim. VoiceMeeter = the mute of the strip or bus that Audio Control binds to VHF1. |

### Radio & ATC → Weather

`http://localhost:5320/settings/radio/weather`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Enabled** | SayIntentions Weather | on |  |  |
| **Cache TTL** | SayIntentions Weather | `10` min | yes | How long a weather report is kept. |
| **Refresh debounce** | SayIntentions Weather | `30` s | yes | Shortest gap between refreshes. |
| **ActiveSky snapshot file** | Weather Sources | (empty) |  | Full path of current_wx_snapshot.txt. Empty looks in the known HiFi install folders. |
| **Also try the ActiveSky API** | Weather Sources | on |  | ActiveSky's local web API, when the snapshot has nothing for the airport. |
| **API host** | Weather Sources | `localhost` | yes | Name or IP address of the PC running ActiveSky. |
| **API port** | Weather Sources | `19285` | yes |  |
| **API timeout** | Weather Sources | `3` s | yes | Short on purpose: the chain moves on fast when ActiveSky is not running. |

## Voice & Crew

### Voice & Crew → First Officer

`http://localhost:5320/settings/crew/first-officer`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Humanize button timing** | Human Pacing | on | yes | Add small human pauses between button presses. |
| **Tempo** | Human Pacing | `1` | yes | 1.0 is normal, 2.0 is twice as slow. |
| **Gap variation** | Human Pacing | `0.8` | yes | How much each pause between button presses can stretch. 0.8 gives 1.0 to 1.8 times the delay. 0 is no variation. |
| **Hold variation** | Human Pacing | `0.35` | yes | How much the hold time of each button press varies. 0.35 gives 0.65 to 1.35 times the hold. 0 is no variation. |
| **Chance of a thinking pause** | Human Pacing | `0.15` | yes | How often the FO stops to look after a button press, from 0 to 1. Three times as often after a page button. |
| **Thinking pause length** | Human Pacing | `300` to `1200` ms | yes | The shortest and the longest thinking pause. |
| **Enabled** | FO Persona | off |  | Let the persona colour what the FO says. |
| **Name** | FO Persona | (empty) |  | Woven into the model's style prompt ("Your name is …"). Empty = unnamed. |
| **Experience** | FO Persona | `standard` |  | How seasoned the FO sounds. |
| **Formality** | FO Persona | `standard` |  | How formal the FO is with you. |
| **Chattiness** | FO Persona | `0` |  | 0 keeps everything short. 3 allows natural warmth. |
| **Confidence** | FO Persona | `steady` |  | Nervous double-checks and asks; assured states things. Steady adds nothing. |
| **Briefings** | What the Persona Styles | on |  |  |
| **Debrief** | What the Persona Styles | on |  |  |
| **Advisories** | What the Persona Styles | on |  | Flow and weather advisories pass through the model before they are spoken. |
| **Vary acknowledgements** | What the Persona Styles | on |  | Pick "are you sure" / "say again" lines at random from phrases.json instead of in turn. |
| **Advisory restyle budget** | What the Persona Styles | `2500` ms | yes | Time the model gets to restyle one advisory. The plain text speaks when it runs out. |
| **Roster** | Roster | `off` |  | Off keeps the persona above. Daily draws a new FO on the first leg of each sim calendar day — an open duty day keeps its FO. Pinned keeps the one you pin below. |
| **Gate introduction** | Roster | on |  | The FO introduces themselves once per draw, at the gate once the leg's plan is loaded. |
| **Your seat** | Voice First Officer | `left` |  | The seat you fly from. The First Officer works the other side. |
| **Local only** | Voice First Officer | off |  | Never use network voices. Speech never leaves this PC. |
| **Answer thank you** | Voice First Officer | off |  | The FO says “You’re welcome, Captain” when you thank it right after it did something. |
| **Answer lookout calls and greetings** | Voice First Officer | off |  | The FO answers “Clear right side” to your “Clear left side” on the ground, and gives a short reply to “Welcome aboard” or “How are you doing?”. |
| **Engine & flap call responses** | Voice First Officer | on |  | The FO answers your engine start, flap and anti-ice calls. |
| **Engine start monitoring** | Voice First Officer | on |  | The FO calls each engine start: starting, available, both stabilized. |
| **Read through lines already set** | Voice First Officer | off |  | A checklist line whose switch is already correct is spoken with its answer and completed. No reply needed. |
| **Select the F/CTL page for the flight control check** | Voice First Officer | off |  | When the spoken Flight Control Check starts, the FO presses ECAM F/CTL so the lower display shows the flight controls. When the check ends, the FO presses it again. |
| **Accept a fuel figure at "Fuel Quantity"** | Voice First Officer | off |  | Say the fuel on board as the answer to the Fuel Quantity line, e.g. "nine thousand six hundred kilograms". Within 300 kg of the fuel on board the line is checked. |
| **Read out the taxi route** | Voice First Officer | off |  | The First Officer says the taxi route that SayIntentions has: one sentence in the departure briefing, a short line after the taxi clearance was read back, and the whole route when you ask "what's our taxi route". |
| **Tell me when the runway changed** | Voice First Officer | off |  | When the runway in use is not the one in the FMS, the First Officer says so: "ATIS has runway three four in use, we planned two eight, you'll want to change it in the MCDU." Only while the FMS still has the planned runway. |
| **Output device** | Playback | (empty) |  | Where the First Officer's voice plays. |
| **Volume** | Playback | `100` % |  |  |
| **Intercom filter** | Playback | on |  | Make the FO sound like a headset, not a narrator. |

### Voice & Crew → Listening & Push-to-Talk

`http://localhost:5320/settings/crew/listening`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **LAN ASR server flavour** | Speech Recognition Server | `FasterWhisper` |  | Must match the server type running at that address. |
| **LAN ASR URL** | Speech Recognition Server | (empty) |  | Server address, for example http://192.0.2.50:8000. |
| **Server timeout** | Speech Recognition Tuning | `8000` ms | yes | How long the app waits for an answer from the recognition server. |
| **Input device** | Recognition & Push-to-Talk | (empty) |  | The microphone the FO listens on. |
| **Voice activity detection** | Speech Recognition Server | `silero` |  | How the FO decides you are speaking. |
| **VAD threshold** | Speech Recognition Server | `0.5` | yes | Raise it if noise triggers the FO. Lower it if quiet commands are missed. |
| **End-of-utterance silence** | Speech Recognition Server | `500` ms | yes | Silence that ends your sentence. Raise it if pauses split your sentences. |
| **Shortest speech** | Speech Recognition Tuning | `300` ms | yes | A sound shorter than this is dropped (a door, a breath). |
| **Audio kept before speech** | Speech Recognition Tuning | `300` ms | yes | The audio kept from before your first word, so that a soft first syllable is not cut. |
| **Longest sentence** | Speech Recognition Tuning | `15000` ms | yes | A sentence longer than this is sent as it is, and a new one starts. |
| **Ignore the microphone while the FO speaks** | Speech Recognition Server | on |  | On: the FO cannot hear its own voice from the cockpit speakers and answer itself. Off only if you must talk over the FO. |
| **Microphone tail after the FO speaks** | Speech Recognition Server | `700` ms | yes | How long the microphone stays ignored after the FO's last word. Raise it for a loud, echoey cockpit; lower it if your quick replies are missed. |
| **Own-words window** | Speech Recognition Server | `15` s | yes | How long after the FO said something a transcript repeating it is taken for the FO's own voice and dropped. Lower it if your replies that echo the FO's words are lost; raise it for a long speaker delay. |
| **ATC mute from a ProSim switch** | Recognition & Push-to-Talk | `none` |  | A sidestick or hand-mic PTT switch in ProSim. While it reads pushed, the FO does not listen — same as the key or button above, and it needs no joystick on this PC. |
| **Listening mode** | Recognition & Push-to-Talk | `pushToTalk` |  | Push-to-talk: the FO listens only while your FO key is held. |
| **ACP transmit gating** | Interphone Transmit | on |  | Calls to ground or cabin need INT or CAB selected on the audio panel. |
| **Require the INT key pressed** | Interphone Transmit | off |  | Ground calls also need the INT key held while you speak. |
| **Offline engine confidence** | Recognition & Push-to-Talk | `0.6` | yes | Minimum confidence the Windows engine must report. Not used with a LAN server. |
| **Phrase match score** | Recognition & Push-to-Talk | `0.7` | yes | How close a heard phrase must be to a known one before the FO acts on it. |
| **No-speech limit** | Speech Recognition Tuning | `0.6` | yes | The recognition server gives each sentence a 'no speech' figure. At this figure or above, the sentence is dropped. Lower it if noise is taken as a command. |
| **Lowest server confidence** | Speech Recognition Tuning | `0.5` | yes | A sentence that the recognition server heard with less confidence than this is dropped. 0 turns the check off. |
| **Ask 'did you mean' below** | Recognition & Push-to-Talk | `0.85` | yes | A match between the score above and this one makes the FO ask 'Did you mean …?' instead of acting. |
| **No 'did you mean' below** | Recognition & Push-to-Talk | `1000` ft | yes | Airborne below this radio height the FO never asks 'Did you mean …?'. The takeoff roll, initial climb and landing rollout are always quiet. |
| **Track phrases the FO did not understand** | Recognition & Push-to-Talk | on |  | Keep what you said that nothing acted on, so you can add the commands you actually use. |
| **Tell me when the FO cannot hear my answer** | Recognition & Push-to-Talk | off |  | When the FO asks you a question and listening stays paused for 20 seconds after it, the FO says “Listening is paused.” once. With no microphone input the FO says “I can't hear you — check the microphone.” |

### Voice & Crew → Voices

`http://localhost:5320/settings/crew/voices`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Enabled** | Accent Localization | on |  | Ground crew only. Purser and company keep the voices above. |
| **Chirp 3 HD persona** | Accent Localization | `Charon` |  | Google voice persona, for example Charon. |
| **First Officer** | First Officer Voice | (empty) |  | The provider it names speaks first. The others cover when it is down. |
| **Base URL** | Kokoro (local neural TTS) | (empty) |  | Server address, for example http://192.0.2.50:8880. Empty turns Kokoro off. |
| **Model** | Kokoro (local neural TTS) | `kokoro` |  |  |
| **Fallback voice** | Kokoro (local neural TTS) | `bm_george` |  | Used when Kokoro covers for the provider the First Officer or a crew voice names. Pick the main voices on the Voices page. |
| **Connect timeout** | Kokoro (local neural TTS) | `1500` ms | yes | Wait for the server to answer. |
| **Body timeout** | Kokoro (local neural TTS) | `15000` ms | yes | Time allowed for the audio to arrive. |
| **Cache cap per voice** | Kokoro (local neural TTS) | `0` MB | yes | 0 is no limit. |
| **Service-account key file** | Google Cloud TTS (Chirp 3 HD) | (empty) |  | Path to the service-account JSON key. Empty turns Google off. Never logged. |
| **Fallback voice** | Google Cloud TTS (Chirp 3 HD) | `en-AU-Chirp3-HD-Charon` |  | Used when Google covers for the provider the First Officer or a crew voice names. Pick the main voices on the Voices page. |
| **Monthly character budget** | Google Cloud TTS (Chirp 3 HD) | `950000` |  | Google stops for the month at this many characters. 0 is no limit. |
| **API key** | ElevenLabs | (empty) |  | From elevenlabs.io, your profile, API keys. Empty turns ElevenLabs off. Never logged. |
| **Base URL** | ElevenLabs | `https://api.elevenlabs.io` | yes | Only change this for a proxy or a regional endpoint. |
| **Fallback voice** | ElevenLabs | (empty) |  | Used when ElevenLabs covers for the provider the First Officer or a crew voice names. Pick the main voices on the Voices page. |
| **Model** | ElevenLabs | `eleven_flash_v2_5` |  | Flash is fast and costs half. v3 is the most expressive, slower and full price. |
| **Output format** | ElevenLabs | `mp3_44100_128` |  | MP3 works on every plan and is decoded on this PC. PCM needs a paid plan and skips the decode. |
| **Stability** | ElevenLabs | `0.6` |  | 0 to 1. Higher is steadier and less expressive. |
| **Similarity** | ElevenLabs | `0.75` |  | 0 to 1. How closely the output follows the original voice. |
| **Speed** | ElevenLabs | `1` |  | 0.7 to 1.2. 1.0 is the voice's natural pace. |
| **Timeout** | ElevenLabs | `8000` ms | yes | Whole request. The next voice takes over when it runs out. |
| **Monthly character budget** | ElevenLabs | `9000` |  | ElevenLabs stops for the month at this many characters. 0 is no limit. |
| **Max characters per request** | ElevenLabs | `2500` |  | Longer texts skip ElevenLabs and use the next voice. 0 is no limit. |
| **Text normalisation** | ElevenLabs | off |  | Let ElevenLabs expand numbers and abbreviations itself. |
| **WinRT fallback voice** | Windows Voices | (empty) |  | Empty uses the Windows default. |
| **SAPI5 fallback voice** | Windows Voices | (empty) |  | Last-resort voice. Empty uses the Windows default. |
| **TTS cache folder** | Cache | (empty) | yes | Empty uses the folder shown. |
| **Purser voice** | Crew Voices | `kokoro:af_heart` |  | Cabin reports on the cabin interphone. |
| **Company voice** | Crew Voices | `kokoro:am_onyx` |  | Dispatch messages, read out like ACARS. |
| **Ground crew voice** | Crew Voices | `kokoro:am_michael` |  | Ground crew replies and calls on the interphone. |
| **Purser intercom filter** | Crew Voices | on |  | Headset sound on the purser. |
| **Ground intercom filter** | Crew Voices | on |  |  |
| **Company intercom filter** | Crew Voices | off |  | Off by default. A company message is a printout, not a phone call. |

### Voice & Crew → Cabin Crew

`http://localhost:5320/settings/crew/cabin`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Enabled** | Cabin Crew | on |  |  |
| **Cabin secure report** | Cabin Crew | on |  | Before takeoff, once the doors are closed and the beacon is on. |
| **Cabin secure: minimum wait** | Cabin Crew | `45` s |  | The crew needs this long after doors closed + beacon on before the report. 0 = instant. |
| **Cabin secure: extra per passenger** | Cabin Crew | `1` s/pax |  | A random share of pax × this is added, drawn once per flight — sometimes ready after pushback, sometimes at the runway. |
| **Cabin ready report** | Cabin Crew | on |  | On approach, below the altitude set here. |
| **Boarding complete report** | Cabin Reports | on |  | Once boarding has completed and the last door closes: 'boarding complete, N on board, doors closed'. The cabin-secure report follows on its own timer. |
| **Cabin empty report** | Cabin Reports | on |  | The purser reports 'Cabin's empty, captain' when deboarding is complete. |
| **FO acknowledges reports** | Cabin Crew | on |  |  |
| **Require CAB selected** | Cabin Crew | on |  | The purser waits until CAB is selected on an audio panel, or the grace time. |
| **CAB grace** | Cabin Crew | `25` s | yes |  |
| **FO answers cabin calls on the ground** | Cabin Crew | off |  | During pushback, engine start and taxi-out the FO selects CAB on the FO's audio panel after the delay, so the report plays without you touching the ACP. |
| **Ground answer delay** | Cabin Crew | `4000` ms | yes |  |
| **FO answers cabin calls in the air** | Cabin Crew | off |  | In descent and approach the FO answers the cabin-ready call after the delay. |
| **Air answer delay** | Cabin Crew | `2500` ms | yes |  |
| **Ding on startup** | Cabin Crew | off |  | Cabin chime when the app starts. |
| **Ding on final loadsheet** | Cabin Crew | on |  | Cabin chime when the final loadsheet is sent. |
| **Cabin-ready below** | Cabin Crew | `10000` ft MSL | yes |  |
| **Interphone chime before calls** | Cabin Crew | on |  |  |
| **Use ProSim's cabin chime (overhead CALLS button)** | Cabin Crew | off |  | The app pushes the overhead CALLS button for a moment. ProSim then plays its own chime through ProSim audio. On the real aircraft this button calls the cabin, so the button light or the ATTND indication can show for a moment. If the push fails, the app's own chime plays. |
| **CALLS button** | Cabin Crew | `FWD` | yes | The overhead CALLS button the app pushes for ProSim's chime. |
| **Ambient events** | Cabin Crew | off |  | Now and then the purser reports a boarding delay. |
| **Boarding-delay probability** | Cabin Crew | `0.15` | yes | 0.2 is one flight in five. The call comes only while GSX boards, with half to nearly all passengers on board. {n} in the boarding-delay text is the number of passengers still to board. |
| **Purser cruise query** | Cabin Crew | off |  | Once per flight in the cruise the purser calls: 'Flight deck, cabin. Any update on arrival time or turbulence for the service?' — then listens for your answer. |
| **Cruise query after** | Cabin Crew | `10` min | yes | Minutes into the cruise before the purser calls, give or take thirty percent. |
| **Cruise query reply window** | Cabin Crew | `20` s | yes | How long the purser listens for your answer. |
| **Accept a late answer to the cabin** | Cabin Crew | off |  | For two minutes after the reply window closes, an answer about the arrival time or the ride is still taken as your answer to the purser. Off: a late answer is an ordinary sentence. |
| **Detect turbulence** | Turbulence | off |  | Judge the ride (none / light / moderate / severe) from the aircraft's vertical acceleration. |
| **Acceleration unit** | Turbulence | `auto` |  | Auto learns it from the at-rest reading. Force a unit only if the chip is clearly wrong. |
| **Light from** | Turbulence | `0.2` g | yes | Deviation from the baseline over two seconds, in g. Placeholders until confirmed in the sim. |
| **Moderate from** | Turbulence | `0.5` g | yes |  |
| **Severe from** | Turbulence | `1` g | yes |  |
| **Seat-belt advice** | Turbulence | off |  | At light turbulence or worse with the sign off, the FO asks "seat belt signs, captain?" once per episode. |
| **Purser call in turbulence** | Turbulence | off |  | At moderate the purser calls and asks whether to secure the cabin; at severe the crew seats itself and says so. |
| **"Captain, your PA" prompts** | Captain's PA | off |  | The FO prompts your PA after take-off, at the top-of-descent notice, and when the seat-belt sign goes on in cruise turbulence. |
| **First PA after take-off** | Captain's PA | `10` min |  | Minutes after wheels-up. |
| **Purser PAs audible** | Captain's PA | off |  | Hear the purser's cabin PAs over the cabin filter: arm doors on beacon on, doors to manual with the engines off, prepare the cabin at 10,000 ft. |

### Voice & Crew → Cabin Wording

`http://localhost:5320/settings/crew/cabin-wording`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Cabin secure** | Cabin Wording | `Flight deck, cabin crew. The cabin is secure and ready for departure.` |  |  |
| **Cabin secure — FO ack** | Cabin Wording | `Thank you, cabin secure.` |  |  |
| **Cabin ready** | Cabin Wording | `Flight deck, cabin crew. The cabin is secure for landing.` |  |  |
| **Cabin ready — FO ack** | Cabin Wording | `Thank you, cabin crew.` |  |  |
| **Boarding delay** | Cabin Wording | `Flight deck, cabin crew. We have a short delay, {n} passengers still to board.` |  |  |
| **Boarding complete ({pax} = on board)** | Cabin Wording | `Flight deck, cabin crew. Boarding complete, {pax} on board, doors closed.` |  |  |
| **FO's answer to boarding complete** | Cabin Wording | `Thank you.` |  |  |
| **Hail reply** | Cabin Wording | `Go ahead, captain.` |  | Answer to "cockpit to cabin". |
| **Hail reply while securing** | Cabin Wording | `Still securing the cabin, captain — we'll call you when we're ready.` |  | Answer to a hail while the cabin-secure wait is still running. |
| **Cruise query** | Cabin Wording | `Flight deck, cabin. Any update on arrival time or turbulence for the service?` |  | The purser's question in the cruise. |
| **Cruise query — time reply** | Cabin Wording | `Copied, thank you. We'll plan the service around that.` |  | After an answer naming a time or the arrival. |
| **Cruise query — ride reply** | Cabin Wording | `Copied, thank you. We'll let the cabin know about the ride.` |  | After an answer about turbulence or a smooth ride. |
| **Cruise query — any other reply** | Cabin Wording | `Copied, thank you.` |  |  |
| **Cruise query — no reply** | Cabin Wording | `No worries, we'll check back later.` |  | When the window closes in silence. |
| **Turbulence — purser call** | Cabin Wording | `Flight deck, cabin. It's getting bumpy back here — should we secure the cabin?` |  | The question the captain answers. |
| **Turbulence — crew seated (after yes)** | Cabin Wording | `Copied — cabin crew, be seated.` |  |  |
| **Turbulence — cabin secured** | Cabin Wording | `Flight deck, cabin. The cabin is secured.` |  |  |
| **Turbulence — severe, crew seated** | Cabin Wording | `Flight deck, cabin. Cabin crew are seated.` |  |  |
| **Turbulence — back to normal** | Cabin Wording | `Flight deck, cabin. The cabin's back to normal.` |  |  |
| **Purser PA — arm doors** | Cabin Wording | `Cabin crew, arm doors and cross-check.` |  |  |
| **Purser PA — doors to manual** | Cabin Wording | `Cabin crew, doors to manual and cross-check.` |  |  |
| **Purser PA — prepare for landing** | Cabin Wording | `Cabin crew, prepare the cabin for landing.` |  |  |

### Voice & Crew → Ground Crew

`http://localhost:5320/settings/crew/ground-crew`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Ground crew voices** | Ground Crew | on |  | The ground crew answers your hail and calls the flight deck. |
| **Require INT selected** | Ground Crew | on |  | Ground speech waits until INT is selected on an audio panel. |
| **INT grace** | Ground Crew | `25` s | yes | After this wait the call plays anyway. |
| **MECH call on upcalls** | Ground Crew | on |  | Flash the MECH light when the ground crew calls you. |
| **Hail listen window** | Ground Crew | `8` s | yes | How long the crew waits for your request after answering. |
| **Ground power connected** | Upcalls | on |  |  |
| **Chocks in place** | Upcalls | on |  |  |
| **Refueling complete** | Upcalls | on |  | Includes the fuel figure. |
| **Catering complete** | Upcalls | on |  |  |
| **Fuelling in progress** | Upcalls | on |  | When the truck starts: 'fuelling in progress, N tonnes requested' - the planned block fuel (INIT override, else the OFP). |
| **De-icing complete** | Upcalls | on |  | At the end of GSX de-icing: 'de-icing complete, Type four - holdover time starts now'. |
| **Hail reply** | Ground Crew Wording | `Ground here — go ahead, captain.` |  |  |
| **Standing by** | Ground Crew Wording | `Standing by.` |  |  |
| **Ground power** | Ground Crew Wording | `Cockpit, ground — ground power is connected.` |  |  |
| **Chocks** | Ground Crew Wording | `Cockpit, ground — chocks are in place.` |  |  |
| **Refuel complete** | Ground Crew Wording | `Cockpit, ground — refueling complete, {fuel} tonnes on board.` |  |  |
| **Refuelling ended short ({fuel} = tonnes on board, {short} = tonnes missing)** | Ground Crew Wording | `Cockpit, ground — refueling stopped at {fuel} tonnes, {short} tonnes short.` |  | Said in place of 'Refuel complete' when GSX ends the refuelling and the fuel on board is more than 100 kg below the block fuel (your INIT figure, else the OFP). Refuelling then stays open: say 'request refueling' for the truck, or lower the block fuel. |
| **Fuel short at boarding complete ({fuel}, {short})** | Ground Crew Wording | `Cockpit, ground — before the doors close: fuel on board is {fuel} tonnes, {short} tonnes below the fuel order.` |  | Said once when boarding completes, the fuel on board is still more than 100 kg below the block fuel and no fuel truck is on its way. Uses the 'Refuel complete' switch. |
| **Catering complete** | Ground Crew Wording | `Cockpit, ground — catering is finished, all service doors closed.` |  |  |
| **Fuelling in progress ({fuel} = tonnes planned)** | Ground Crew Wording | `Cockpit, ground — fuelling in progress, {fuel} tonnes requested.` |  |  |
| **De-icing complete ({fluid} = the type)** | Ground Crew Wording | `Cockpit, ground — de-icing complete, {fluid}. Holdover time starts now.` |  |  |
| **Pushback crew voice** | Pushback Crew | on |  | Bridge off and doors checked, tug connected with the brakes request, cleared to push with this flight's direction, clear to start engines, push complete, good start confirmed, pin out and clear. |
| **Ask for the brakes** | Pushback Crew | on |  | When the tug connects the crew asks you to release the parking brake and waits for your 'brakes released' before clearing the push. Off: the clearance comes as the push begins. |
| **Clear the engine start** | Pushback Crew | on |  | 'Clear to start engines' with the push clearance - the A320 starts during the push. |
| **Bridge removed** | Pushback Crew | `Cockpit, ground — bridge is off, all doors closed and checked.` |  |  |
| **Tug connected** | Pushback Crew | `Cockpit, ground — tug connected, bypass pin inserted.` |  |  |
| **Brakes request** | Pushback Crew | `Release parking brake, please.` |  |  |
| **Cleared to push ({direction})** | Pushback Crew | `Brakes released, copied. Cleared to push, {direction}.` |  |  |
| **Pushing back ({direction})** | Pushback Crew | `Pushing back, {direction}.` |  |  |
| **Engine start clearance** | Pushback Crew | `Clear to start engines.` |  |  |
| **Pushback complete** | Pushback Crew | `Pushback complete — set parking brake.` |  |  |
| **Good start confirmed** | Pushback Crew | `Good start confirmed — disconnecting, stand by for the hand signal.` |  |  |
| **Clear, hand signal** | Pushback Crew | `Cockpit, ground — bypass pin removed, you are clear. Hand signal on your left — have a good flight.` |  |  |
| **Answer to 'ready for pushback'** | Pushback Crew | `Copied — stand by for the tug.` |  |  |
| **Enabled** | Walkaround | off |  | "I'll do the walkaround, captain" — then a few minutes away; the refuel call waits, your questions get "the First Officer is on the walkaround", and the report comes on the interphone. |
| **Shortest walk** | Walkaround | `6` min | yes | Minutes away, at least. |
| **Longest walk** | Walkaround | `10` min | yes | The walk is drawn at random between the two. |
| **Finding chance** | Walkaround | `0.15` | yes | 0 to 1. The chance a walkaround turns up something: a tyre near the limit, a hydraulic weep, a missing static wick — the FO asks before it goes in the tech log; ice on the wing leads to the de-icing question. |
| **Allow no-go findings** | Walkaround | off |  | A cords-showing tyre or a steady hydraulic leak: raised in the tech log regardless. Nothing is blocked — you decide. |
| **Report on the interphone** | Walkaround | on |  | MECH call, INT selected or the grace, intercom timbre. Off: the report is spoken in the cockpit unfiltered. |

## Language Model (LLM)

### Language Model (LLM) → Language Model (LLM)

`http://localhost:5320/settings/llm/model`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Verify numbers in LLM output** | Used by: Briefings | on |  | Every figure the LLM writes is checked against the facts. |
| **Enabled** | Server & Model | off |  | Off: plain templates only. Nothing leaves this PC. |
| **Speak while the model writes** | Server & Model | on |  | The FO starts speaking after the first sentence, not after the whole reply. Each sentence is checked before it is spoken. |
| **API flavour** | Server & Model | `OpenAi` |  | Pick Ollama when the address is an Ollama server. |
| **Base URL** | Server & Model | `http://localhost:3000/api` |  | OpenAI style: the API root, e.g. https://api.openai.com/v1. Ollama: the server root, e.g. http://localhost:11434. |
| **API key** | Server & Model | (empty) |  | Never logged. Empty for local servers without a key. |
| **Model** | Server & Model | (empty) |  | Model name, e.g. gpt-4o-mini or qwen4:35b. Empty turns styling off. |
| **Max tokens** | Server & Model | `512` | yes |  |
| **Timeout** | Server & Model | `30` s | yes | Per call. A styled briefing may make two calls. |
| **Enable model thinking (slower, deeper reasoning)** | Server & Model | off |  | Lets a thinking model reason first. Slow: often 10 s or more. |
| **Style with the language model** | Used by: Post-flight Debrief | on |  | Warmer wording, every number verified. Off: the plain template. |
| **Enabled** | Used by: Ask the First Officer | off |  | Ask in plain words: 'what is our fuel on board', 'how long to top of descent', 'tell me the destination weather'. The FO answers from what the app knows right now. |
| **Question lead-ins** | Used by: Ask the First Officer | `question, tell me, what, how, when, where, which, why, are we, do we, is the, is there, have we, did we, can you tell me` |  | Comma-separated. An utterance must start with one of these to count as a question (not needed with small talk on). |
| **Minimum words** | Used by: Ask the First Officer | `4` | yes | Shorter utterances are never questions — they are exact phrases, misheard. |
| **Small talk and fun facts** | Used by: Ask the First Officer | off |  | Ask anything: 'who is better, Chelsea or Arsenal', 'tell me a fun fact', 'what is the capital of Peru'. The FO answers from general knowledge, in character, one or two light sentences. |
| **'What are we flying over?'** | Used by: Ask the First Officer | off |  | Ask 'what are we flying over', 'where are we', 'what is that city on the left'. The FO names the country, the mountains or sea, and the nearest towns with distance and side — at once, from an atlas in the app — then adds a fact or two about them. |
| **Wikipedia facts** | Used by: Ask the First Officer | off |  | With the switch above: fetch a short Wikipedia summary of the nearest town and have the FO take its facts from that instead of the model's memory. Also used in small talk, when you ask about a place of your flight (for example the destination city). |
| **Time budget** | Used by: Ask the First Officer | `6` s | yes | From the question to the first spoken word. After this the FO gives up with the fixed line. |
| **'Stand by' after** | Used by: Ask the First Officer | `2` s | yes | Silence before the FO says 'Stand by'. 0 = never. |
| **Answer acknowledgements with 'Roger'** | Used by: Ask the First Officer | off |  | 'No questions, thank you for the briefing', 'copied', 'okay thanks': on, the FO says 'Roger.'; off, nothing at all. |
| **Enabled** | Used by: Region Facts | off |  | Every fifteen to thirty minutes in the cruise (your interval), the FO mentions something about the region you are over: 'We're over the Netherlands — a quarter of what you see down there sits below sea level.' Never the same region twice in a flight. |
| **Shortest gap** | Used by: Region Facts | `15` min |  | Minutes between facts, at least. The first fact comes this long (plus the random share) after the cruise begins. |
| **Longest gap** | Used by: Region Facts | `30` min |  | Each gap is drawn at random between the two, so it never feels like a timer. |
| **Facts per flight** | Used by: Region Facts | `4` |  | At most. Resets with the cabin's once-per-flight reports (cold and dark, or a new preflight after shutdown). |
| **Facts from the language model** | Used by: Region Facts | on |  | Ask the LLM above for the fact when it is configured and healthy; off, or with the model down, only the curated file speaks. |
| **Curated facts first** | Used by: Region Facts | off |  | The curated file speaks first; the language model is asked only when the file has no fact for the region. Off: the model first, the file when the model says nothing. |
| **Ground model facts in Wikipedia** | Used by: Region Facts | off |  | Before the model is asked, fetch the region's Wikipedia summary; the model may use only that text. No summary (no internet, no article): the model is not asked and the curated file speaks, or nothing. |
| **Coffee offer** | Used by: Small Talk | on |  | "Coffee, captain?" — a yes has the purser send something up a few minutes later. |
| **The view** | Used by: Small Talk | on |  | A town below, the sun going down, the cloud deck. |
| **The layover** | Used by: Small Talk | on |  | "Do you know {city}?" — the FO listens once and answers in one sentence when the model is on. |
| **About themselves** | Used by: Small Talk | on |  | Base and hours on type from the roster record, nothing else. Needs the roster. |
| **Enabled** | Used by: Small Talk | off |  | A coffee offer, a word about the view, a question about the layover, a line about themselves — a few times per flight, only in the cruise, only after a stretch of silence. |
| **Lines per flight** | Used by: Small Talk | `3` |  | The ceiling. The persona's chattiness (0–3) is the actual count. |
| **Quiet gap** | Used by: Small Talk | `8` min |  | Minutes of silence before a line may come, and the wait after the cruise begins. |
| **Free wording (language model)** | Used by: Voice Commands (Free Wording) | `confirm` |  | When no known phrase matches, the model picks the phrase you meant. Confirm asks “did you mean …?” before anything moves; Act at once does it straight away. |

## Audio, Screen & Hardware

### Audio, Screen & Hardware → Audio Control

`http://localhost:5320/settings/hardware/audio`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Backend** | Volume Control | `CoreAudio` |  | Windows app volumes, or VoiceMeeter strips and buses. |
| **Only while the audio panel is powered** | Volume Control | on |  | On: knobs and latches apply only with the panel's bus powered, like the real aircraft. Off: they always apply, like the remote mixer. |
| **ACP** | CoreAudio Devices | `Captain` |  | Which audio control panel drives the app volumes. |
| **Device-filter DataFlow** | CoreAudio Devices | `render` | yes | Troubleshooting only. Change when asked. |
| **Device-filter State** | CoreAudio Devices | `active` | yes | Troubleshooting only. Change when asked. |
| **VoicemeeterRemote64.dll path** | VoiceMeeter Link | (empty) | yes | Empty finds the installed VoiceMeeter by itself. Set only for an unusual install folder. |
| **Run interval** | Audio Housekeeping | `1000` ms | yes | Main check. Takes effect after an app restart. |
| **Process check interval** | Audio Housekeeping | `2500` ms | yes |  |
| **Process startup grace** | Audio Housekeeping | `2000` ms | yes | Wait after a mapped app starts before looking for its sound. |
| **Device rescan interval** | Audio Housekeeping | `60000` ms | yes |  |
| **Max session searches** | Audio Housekeeping | `30` | yes | Failed lookups before the devices are scanned again. |
| **Disable ProSim native audio control** | Volume Control | on |  | Turn off ProSim's own Windows volume control so the two never fight. |
| **Name** | Remote Mixer Agent | (empty) |  | Your label for this PC, for example PC1. Mapping rows use it. |
| **Enable this agent** | Remote Mixer Agent | on |  | Off keeps the block without opening a connection. |
| **Host** | Remote Mixer Agent | (empty) |  | Name or IP address of the PC running VoicemeeterBridge. |
| **Port** | Remote Mixer Agent | `5088` |  | The agent's port. 5088 unless you changed it there. |
| **Token** | Remote Mixer Agent | (empty) |  | From the agent's tray menu, Copy token. Stored encrypted, never logged. |
| **Enable remote mixer** | Remote Mixer Link | off |  | Connects to the agent and drives the mappings below. Off opens no connection. |
| **Reconnect delay** | Remote Mixer Link | `3000` ms | yes | First retry after a drop. Doubles up to the maximum. |
| **Reconnect maximum** | Remote Mixer Link | `30000` ms | yes |  |
| **Write timeout** | Remote Mixer Link | `3000` ms | yes | How long a write waits for the agent's answer. |
| **Gain, knob fully down** | Remote Mixer Link | `-60` dB | yes | −60 dB is as good as silent. |
| **Gain, knob fully up** | Remote Mixer Link | `12` dB | yes | +12 dB like the local backend (0 dB near 83 % of the knob). Set 0 for a strip that must never go past unity. |

### Audio, Screen & Hardware → Screen & FOV

`http://localhost:5320/settings/hardware/screen`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Also tilt the camera** | How real | off |  | Writes the camera pitch so a screen whose centre is above or below your eye is looked at straight. Off keeps the pitch of your saved view. |

### Audio, Screen & Hardware → Cockpit Switches & Camera Views

`http://localhost:5320/settings/hardware/cockpit`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Cockpit switches** | Cockpit switches | on |  | Lets Stream Deck keys press the switches below. Needs the Command API (Settings → Setup → Web Interface & Remote Access). |
| **vJoy relay** | vJoy relay (ChasePlane views from another PC) | off |  | Lets a remote key press a button on a vJoy virtual joystick on this PC. Bind ChasePlane views to those buttons. |
| **vJoyInterface.dll** | vJoy relay (ChasePlane views from another PC) | (empty) |  | Leave empty to use the driver's folder (C:\Program Files\vJoy\x64). Must be the 64-bit DLL. |
| **vJoy device** | vJoy relay (ChasePlane views from another PC) | `1` |  | The device number this app acquires (1–16). One owner per device — pick one no other program uses. |
| **Button hold** | vJoy relay (ChasePlane views from another PC) | `150` ms | yes | How long a relayed press holds the button. |

### Audio, Screen & Hardware → Skalarki Panels

`http://localhost:5320/settings/hardware/skalarki`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Watch the Skalarki panels** | Profiler link | off |  | Connect to the SkalarkiIO Profiler's SDK server and show the PANELS diagnostics page. Off means no page, no caution, nothing logged. |
| **Skalarki SDK folder** | Profiler link | (empty) |  | The folder with SkalarkiIO.SDK.dll and its support files. The Profiler's Tools folder has all of them. The SDK is yours and is never copied by the app. |
| **Profiler PC** | Profiler link | `127.0.0.1` |  | The PC the Skalarki boards are plugged into and that runs the Profiler. It can be another PC on the network. |
| **Profiler SDK port** | Profiler link | `53000` |  | The Profiler's SDK server port. The Profiler's own default is 53000. |
| **Cockpit catalogue** | Profiler link | `A32X` |  | Which family of Skalarki boards to listen to. A32X for the Airbus narrow-body cockpit. |
| **Lamp test duration** | Lamp test and reconnect | `2000` ms |  | How long LAMP TEST on the PANELS page lights every output of the chosen boards. |
| **Reconnect pause** | Lamp test and reconnect | `5000` ms | yes | How long to wait before trying the Profiler again after a failed connection. Doubles on each failure, up to one minute. |

## Diagnostics & Logs

### Diagnostics & Logs → Diagnostics Pages

`http://localhost:5320/settings/diagnostics/pages`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Page refresh** | Refresh | `1000` ms | yes | How often the diagnostics pages rebuild their picture. One second matches the aircraft displays. |
| **Record steering samples** | Steering | off |  | For a test taxi only. While the aircraft is on the ground, the app writes the nose-wheel steering values of MSFS and ProSim to the session log, up to ten times a second. It only reads: nothing is written to MSFS or ProSim. Switch it off after the test. |
| **Steering lab** | Steering lab | off |  | For a test only. With this switch on, the buttons below can change one ProSim value: the ground rudder sensitivity. The app puts the original value back by itself. With the switch off the app writes nothing. Needs 'Record steering samples'. |

### Diagnostics & Logs → Flight Phase Engine

`http://localhost:5320/settings/diagnostics/phase-engine`

| Setting | Card | Start value | Adv. | What it does |
|---|---|---|---|---|
| **Take-off roll hold above** | Speeds | `45` kt |  | Above this IAS the roll is kept even if take-off thrust momentarily reads unset (FLEX detent bounce) |
| **Rollout complete below** | Speeds | `35` kt |  | Landing rollout becomes Taxi In once IAS drops below this |
| **Pushback max ground speed** | Speeds | `10` kt |  | Beacon + APU above this ground speed is a taxi, not a push |
| **Parked below** | Speeds | `2` kt |  | Ground speed below which the aircraft counts as stopped (hardware cockpits idle at 1–2 kt) |
| **Initial climb ceiling** | Vertical | `1500` ft RA |  | Below this radio altitude a departure stays Initial Climb |
| **Level flight band** | Vertical | `300` fpm |  | \|VS\| below this is level; above it a climb |
| **Approach ceiling** | Vertical | `3500` ft RA |  | Descending (or gear-down level) below this radio altitude is Approach |
| **Go-around climb rate** | Vertical | `800` fpm |  | Leaving Approach upward needs at least this VS — a level-off blip must not read as a go-around |
| **Descent entry rate** | Vertical | `500` fpm |  | Entering Descent needs a sink rate at least this decisive |
| **Cruise → Descent settle** | Vertical | `10` s |  | From cruise, the sink rate must hold this long - one bump in turbulence is not a descent |
| **Altitude loss that counts as descent** | Vertical | `1000` ft |  | From cruise, this much altitude lost while still sinking is a descent, even at a slow rate. Measured from the altitude where the cruise began |
| **Descent exit rate** | Vertical | `100` fpm |  | Once descending, a segment shallower than this still counts as descent |
| **Tolerance below FMS cruise** | Cruise gate | `2000` ft |  |  |
| **Floor without FMS cruise** | Cruise gate | `10000` ft |  | With no cruise altitude entered, level flight must be above this |
| **Ground contact agreement** | Ground and turnaround | `2` samples |  | Consecutive samples (250 ms each) the on-ground flag must agree before ground/air flips; 1 disables the filter |
| **Turnaround hold** | Ground and turnaround | `30` s |  | After deboarding completes, parked (engines off, brake set, beacon off) for this long goes Shutdown → Preflight without a cold-and-dark reset |
| **Heartbeat log interval** | Ground and turnaround | `60` s |  | A 'still thinking' log line while live; 0 disables |
| **Pause grace** | MSFS pause | `60` s |  | How long the session may be away (with MSFS's pause flag set) before it counts as a real session end; 0 resets at once |
| **Pause grace, parked** | MSFS pause | `300` s |  | The grace while the aircraft is stopped on the ground with the engines off — long enough for your own exterior camera walkaround; the larger of the two graces applies |
| **Same position within** | MSFS pause | `50` m |  | On resume the aircraft must be this close to where it was; farther is a respawn |
| **Same fuel within** | MSFS pause | `50` kg |  | On resume the fuel on board must be this close to the pre-pause figure; a bigger jump is a reload |
| **Default** | Settle times | `1` s |  |  |
| **Enter Cruise** | Settle times | `5` s |  |  |
| **Descent → Cruise** | Settle times | `15` s |  | Level segments of a step descent must not flip-flop |
| **Cruise → Climb** | Settle times | `10` s |  | A VS blip at cruise is turbulence; a step climb sustains |
| **Descent → Climb** | Settle times | `10` s |  | A level-off in the descent wobbles upward for a few seconds; a climb-back on ATC instruction sustains |
| **Go-around** | Settle times | `5` s |  |  |
| **Departure regression** | Settle times | `5` s |  | Walking Pushback/Taxi Out/Take-off Roll back to Preflight needs sustained contradiction |
| **First airborne classification** | Settle times | `5` s |  | A session whose first classification is a flight phase (mid-flight restart or warm-up garbage) must sustain this long |
| **Record flight samples** | Flight recorder | on |  |  |
| **Sample interval** | Flight recorder | `1` s |  |  |
| **Keep-alive** | Flight recorder | `10` s |  | Unchanged samples are skipped; one is still written at least this often |

---

**See also:** [Settings reference](04-settings-reference.md) · [Manual contents](README.md)
