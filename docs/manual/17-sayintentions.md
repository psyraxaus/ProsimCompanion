# SayIntentions: ATC requests, the radios and weather

SayIntentions is an online ATC service with AI controllers. With it switched on in
ProsimCompanion you ask the First Officer by voice to call ATC ("request push and start"),
the FO watches that COM1 is on the frequency ATC gave you, and the app gets ATIS, METAR and
TAF for your airports. SayIntentions is a paid service of its own
(<https://www.sayintentions.ai>); the app adds no cost. You need the SayIntentions program
installed and signed in on the sim PC.

In every version since **0.3.0-beta.30**. The cards **Radio Hand-over** and **First Officer Works the Radios** arrived later. Since **1.0.0-rc.20** the settings are four pages under **Settings → Radio & ATC**: **SayIntentions Link**, **Hand-over & Check-in**, **First Officer on the Radio** and **Weather**.

![SayIntentions settings](../img/sayintentions.png)

## Before you start

**What needs what.**

| You want | What must be there |
|---|---|
| Voice requests to ATC, the radios features | The SayIntentions program running, with an active flight |
| Weather (ATIS, METAR, TAF) and the CPDLC logon | Only the API key. No active flight is needed. |
| Push-to-talk from a cockpit button | MSFS running |

**The API key.** The API key is the password the app uses to talk to SayIntentions for you.
With **Auto (from flight.json)** you type nothing: the app reads the key from a file that
the SayIntentions program writes on this PC
(`%LOCALAPPDATA%\SayIntentionsAI\flight.json`). This only works when SayIntentions runs on
the same PC and the same Windows account as ProsimCompanion. If it runs on another PC,
choose **Manual (entered below)** and paste the key.

**The three things people get wrong:**

1. **Two voices answer ATC.** SayIntentions has its own copilot who can work the radios. The
   app's FO can do that job too. Decide who does it; see "Who works the radios" below.
2. **The FO hears you talk to ATC.** With continuous listening the FO listens while you
   speak to the controller. Tell the app which button is your ATC button; see
   "Push-to-talk from the cockpit" below.
3. **Every call is heard twice.** The FO says the radio call aloud before it is sent. If
   SayIntentions plays the same call on your setup, untick **FO speaks the transmission**.

## Set it up

1. Start SayIntentions on the sim PC and sign in.
2. In ProsimCompanion open **Settings → Radio & ATC → SayIntentions Link**
   (`http://localhost:5320/settings/radio/link`).
3. Tick **Use SayIntentions**. The other fields unlock.
4. **API key**: leave it on **Auto (from flight.json)**. Only when SayIntentions runs on
   another PC: choose **Manual (entered below)** and paste the key into **Manual API key**.
5. **Phraseology**: how the FO says numbers on the radio. Leave ICAO, or choose FAA or UK
   for flights there.
6. Leave **FO speaks the transmission** ticked.
7. Leave **Wrong-frequency report** ticked, **Wait before the report** on `60` s and
   **Offer to tune** ticked. See "When COM1 is on the wrong frequency" below.
8. Leave the rest as it is.
9. Press **Save** in the bar at the bottom of the page.

No restart is needed.

## What you can say

Hold your FO push-to-talk key and say the request. The FO answers, for example
*"Roger — calling Ground."*, waits until the frequency is quiet, and then makes the call on
COM1.

| You say | The FO calls | The call (ICAO style) |
|---|---|---|
| "request clearance" | Clearance Delivery | "Delivery, *callsign*, request clearance" |
| "request start" | Ground | "Ground, *callsign*, stand *n*, request start up" |
| "request push and start" | Ground | "Ground, *callsign*, stand *n*, request push and start" |
| "request taxi" | Ground | "Ground, *callsign*, stand *n*, request taxi" |
| "ready for departure", "request takeoff", "call the tower" | Tower | "Tower, *callsign*, holding point runway *nn*, ready for departure" |
| "request climb", "request higher" | Center | "*callsign*, request climb, flight level *nnn*" |
| "request diversion" | Center | "*callsign*, request diversion to *airport*" |

The callsign, stand and runway come from SayIntentions. The header's **VOICE** button shows
the full list in the app. The phrases and the wording of each call are in the file
`atc-requests.json` in `%LOCALAPPDATA%\ProsimCompanion\config\`; you can add your own.

**Auto-tune frequency** (off): tick it and the FO tunes the station on COM1 before a request.

## When COM1 is on the wrong frequency

SayIntentions does not tell you when you are on the wrong frequency. The FO does, with
**Wrong-frequency report** ticked.

**What counts as wrong.**

| Where you are | COM1 is right when it is on | COM1 is wrong when it is on |
|---|---|---|
| At the gate, before pushback | Any station of your airport: ATIS, Delivery, Ground, Tower and the others in the **Radios** tile's station list | A frequency that belongs to no station of your airport |
| From pushback to the taxi in | The frequency ATC gave you (its last "Contact … on …") | Any other frequency |

The FO says nothing when the app cannot read what ATC expects, cannot read COM1, or (at the
gate) has no station list for your airport.

**What the FO asks.** After COM1 has stayed on one wrong frequency for the time in **Wait
before the report**, the FO asks, for example:

*"Captain, COM1 is on Scottish Control, one one niner decimal zero. We should be on Ground,
one two one decimal seven zero five. Shall I tune it?"*

SayIntentions answers on any frequency: it connects you to the station that owns it. The FO
names that station when SayIntentions has already spoken to you on that frequency, or when
it is a station of your airport. When the app does not know the station, the FO says only
the frequency: *"Captain, COM1 is on one two four decimal eight five. Ground is one two one
decimal seven zero five. Shall I tune it?"*

| You | What happens |
|---|---|
| Say *"yes"*, *"affirm"* or *"tune it"*, or press **Yes** on the question card | The FO sets COM1 to that frequency and says *"Ground tuned."* The frequency you were on goes to standby. If the radio does not take it, the FO says *"Unable to tune COM1, Captain. The radio is yours."* |
| Say *"no"*, *"negative"* or *"leave it"*, or press **No** | Nothing changes. |
| Give no answer for one minute | Nothing changes. |

The question card is on the **OFP** page and in the Status section of **Settings → Ground Services**.
The FO asks once for the same pair of frequencies. It asks again when COM1 or the frequency
ATC expects changes.

**While the FO is on the walkaround.** The FO does not ask: there is nobody in the right
seat to ask. The check starts again when the FO is back. *"Tune ground"* and *"set the
correct frequency"* work during the walkaround, as the Radios tile does.

**When you press your ATC button.** If you press your ATC push-to-talk while COM1 is on a
wrong frequency, the FO asks at once and does not wait. For this the app must know your ATC
button: see "Push-to-talk from the cockpit" below, or bind **ATC push-to-talk (mute)** on
**Settings → Voice & Crew → Listening & Push-to-Talk**.

You can also ask at any time: *"set the correct frequency"*, *"tune the correct frequency"*, *"tune it"*, or *"tune ground"* (tower, approach, departure, delivery, center). The FO sets COM1 to the frequency ATC assigned and says *"Ground tuned."* The FO tunes a station you name only when it is the station ATC assigned; if it is not, the FO tells you which station is assigned. With no assigned frequency the FO says *"No frequency is assigned yet, Captain."*

**Offer to tune** unticked: the FO only tells you, once, after the wait: *"Captain, we
should be on Ground, one two one decimal seven zero five."* It does not ask and does not
react to the ATC button. The FO also only tells you while **Voice requests for ground
services** on **Settings → Ground Services** is unticked.

**With First Officer works the radios ticked** all of this works the same. When ATC hands you to a new
station the FO tunes it itself; it does not ask about that change, and your ATC button does
not make it ask, until the FO has finished the hand-off. If COM1 is still wrong after that,
the FO asks after the wait.

## Who works the radios

Choose one of three ways. Start with the first.

| Way | What happens | How to switch it on |
|---|---|---|
| **1. Requests only** | You ask the FO for each call, as in the table above. Everything else on the radio is as you set it in SayIntentions. | This is what you have after "Set it up". |
| **2. Radio hand-over** | The SayIntentions copilot works the radios at the gate, on the taxi and in the cruise. You take them at the holding point and on the approach. The FO tells you each hand-over in one line. | On **Hand-over & Check-in**, in the card **Radio Hand-over**, tick **Hand the radios over by flight phase**. Leave the other switches of the card as they are. |
| **3. First Officer works the radios** | The SayIntentions copilot is switched off. The FO reads back every ATC instruction, tunes COM1 on a hand-off and checks in on the new frequency. One voice on the radio. The page says: "Not yet verified in flight." | On **First Officer on the Radio**, in the card **First Officer Works the Radios**, tick **First Officer works the radios**. |

- With way 3 on, the **Radio Hand-over** card is ignored.
- With way 2 on, **Departure comms gate (legacy)** is ignored. That older switch gave you the
  radios near the runway; it is only used with way 1.
- At any time say *"I have the radios"* to take them and *"you have the radios"* to give
  them back.
- In way 2 the holding-point step needs the departure runway in the FMS. Without a known
  runway it cannot happen.

More about what the FO says on the radio: [Voice First Officer](03-voice-fo.md).

## When ATC is talking

The FO and the crew can wait while ATC talks on COM1, so that they do not talk over the
controller.

| Setting | Default | What it does |
|---|---|---|
| **Wait for ATC to finish before the First Officer speaks** | Off | While ATC talks on COM1, or while you hold the ATC push-to-talk, the lines of the FO, the purser and the ground crew wait. They are spoken, in their order, when ATC has finished. |
| **Replies and checklist responses don't wait for other traffic** | Off | A reply to you (a checklist response, "Checked", "Disregarded", an answer to a question or a command) waits only when ATC talks to your aircraft, and then 3 seconds at most. What the First Officer says without being asked (advisories, the tech log, the debrief, reminders) waits as before. Needs the setting above. |
| **Short wait at the start of other traffic** | 1.5 s | With the setting above on: a reply does not start in the first seconds of a new transmission, because it can be a call for you. 0 = no wait. |
| **Don't wait for ATC when VHF1 is not audible** | Off | When you cannot hear VHF1, no spoken line waits for ATC: the lines of the First Officer, the purser and the ground crew, and the cabin chime. The First Officer's own radio calls still wait for a clear frequency. |
| **Where the app reads it** | Audio panel (ACP) | **Audio panel (ACP)**: the VHF1 receive button and the VHF1 volume of your audio panel in ProSim (the panel of **Your seat**; the third panel while AUDIO SWITCHING has you on it). **VoiceMeeter**: the mute of the strip or bus that Audio Control binds to VHF1. **Both**: it is sufficient that one of the two says "not audible". |

- **What never waits:** safety and flight-path callouts (for example V1, rotate, positive
  climb, the altitude callouts, minimums, go-around, an engine failure, the ECAM actions).
- **The longest wait is 20 seconds.** After that the line is spoken.
- **How the app knows that ATC talks to you:** SayIntentions gives the text of each ATC
  message for your aircraft, and a transmission that starts a few seconds after your own
  call is the answer to it. Other aircraft have no text.
- **Limit of "Replies … don't wait for other traffic":** SayIntentions can give the text
  some seconds after ATC started to talk. A call from ATC that you did not ask for looks
  like other traffic until then. When such a call is longer than the short wait, a reply is
  spoken over it. If that disturbs you, set a longer short wait (5 seconds at most) or
  switch the setting off.
- **"VHF1 is not audible" is read, not guessed.** Not audible = the VHF1 receive button of
  your audio panel is off, or its volume is at zero, or (VoiceMeeter) the mapped strip or bus
  is muted. The app only reads these values. When it cannot read them (ProSim not connected,
  VoiceMeeter not running), the lines wait as before. The VoiceMeeter source needs the
  VoiceMeeter backend and a mapping that names VHF1 for your panel (Settings → Audio, Screen
  & Hardware → Audio Control); the page tells you when that is missing. The app never uses
  VoiceMeeter to find out if ATC talks.
- **Read-backs:** SayIntentions shows the text of an ATC message a moment before you hear
  it. With this setting on, the FO waits up to 3 seconds for the controller's voice to start,
  and then until it stops, before the FO reads back.
- **How the app knows that ATC talks:** from two values that SayIntentions gives to the
  simulator. When the app cannot read them, it waits for the time that the ATC text takes to
  say.
- The setting needs **Use SayIntentions**. It changes nothing with ATC programs other than
  SayIntentions.

## Push-to-talk from the cockpit

Use this when the button you talk to ATC with is a sidestick or hand-mic button that ProSim
knows (it can be on another PC). The app then presses SayIntentions' talk button for you, and
the FO stops listening while you hold it.

1. In ProSim, bind your button to the sidestick or hand-mic PTT switch.
2. In the SayIntentions program, under **Controls**, switch on the option to map PTT inside
   the sim with an LVAR.
3. In ProsimCompanion, on the SayIntentions page, choose your switch in **Push-to-talk from
   the cockpit**, for example **Captain sidestick PTT**.
4. Leave **SayIntentions PTT control** on **COM radio PTT (the selected radio)**.
5. Press **Save**.

When you choose a switch here, the app sets **ATC mute from a ProSim switch** on
**Settings → Voice & Crew → Listening & Push-to-Talk** to the same switch, if that field was
still **Off**. This is what keeps the FO from hearing your ATC calls.

## Arrival gate and weather

- **Arrival gate from ATC** (off): tick it and the gate that SayIntentions ATC gives you
  becomes the GSX arrival gate. A gate you set yourself on the OFP page wins, with one
  exception: your gate number has more than one stand and ATC gives one of the others (see
  [chapter 20](20-gsx-settings.md)). It is
  off because the gate ATC picks may not exist in your airport scenery.
- **SayIntentions Weather**: the card's **Enabled** switch is on. It gets ATIS, METAR and
  TAF for the airports of your flight plan and keeps each report for 10 minutes.

## Check that it works

1. Open the **Flight Status** page and look at the **Radios** tile. With SayIntentions on and
   a flight active it shows COM1 and, beside **ATC expects**, the frequency ATC gave you.
   Before ATC has named one it reads "SayIntentions has not named a station yet". The word
   at the top right of the tile is **ON FREQUENCY** or **WRONG FREQUENCY**. Right after
   ATC gives you a new frequency the word is a grey **NEW FREQUENCY**: you have the time of
   **Wait before the report** (60 s as shipped, 10 s at least) to read back and tune. Only
   then does the tile turn red, at the moment the First Officer would speak.
2. With a flight active in SayIntentions, hold your FO key and say *"request clearance"*.
   You hear *"Roger — calling Clearance Delivery."* and then the call. SayIntentions ATC
   answers.
3. If you set up the cockpit push-to-talk: hold the button. SayIntentions shows that you are
   transmitting.

## If it does not work

| What you see or hear | Why | What to do |
|---|---|---|
| The Radios tile reads "Switch SayIntentions on under Settings → Radio & ATC → SayIntentions Link to see which frequency ATC expects" | **Use SayIntentions** is unticked, or you did not press **Save**. | Tick it and **Save**. |
| The FO says "SayIntentions has no active flight." | The SayIntentions program is not running, or no flight is started in it. | Start SayIntentions and start the flight there. |
| The FO says "I can't reach SayIntentions — no API key." | With **Auto**: the app found no key file on this PC, because SayIntentions runs on another PC or another Windows account, or has never run here. With **Manual**: the **Manual API key** field is empty. | Run SayIntentions on the sim PC, or choose **Manual (entered below)** and paste the key. |
| The FO says "The SayIntentions request failed — see the log." | SayIntentions did not accept the call: no internet, the service is down, or a pasted key is no longer valid. | Check the internet connection. With **Manual**, paste the key again. Look at the Logs page. |
| "Stored key can't be decrypted on this PC/user (settings copied from elsewhere) — re-enter it and save." under the key field | `settings.json` came from another PC or Windows account. | Paste the **Manual API key** again and **Save**. |
| You hear every call twice | The FO says it and SayIntentions plays it too. | Untick **FO speaks the transmission**. |
| The FO answers "Roger — calling …" and then waits | The FO waits until nobody talks on the frequency, at most 20 seconds. | Nothing. This is normal. |
| The FO reacts when you talk to ATC | The FO does not know your ATC button. | Set up "Push-to-talk from the cockpit", or bind **ATC push-to-talk (mute)** on **Settings → Voice & Crew → Listening & Push-to-Talk**. |
| The Radios tile shows **WRONG FREQUENCY**, or the FO asks "Shall I tune it?" | COM1 is not on the frequency ATC expects. At the gate the tile compares COM1 with Ground only; the FO also accepts ATIS, Delivery and the other stations of your airport. | Say *"yes"*, press **Tune** on the tile, or tune it yourself. At the gate on ATIS or Delivery: nothing, this is normal. |
| The Radios tile shows **PROSIM OFFLINE** | ProSim is not connected, so the app cannot read COM1. | Start ProSim. Check the ProSim rows on the **Flight Status** page. |
| The Radios tile shows **COM1 NOT READ** | ProSim is connected but gives the app no COM1 frequency, for example with the radio switched off. | Switch the radio on and set a frequency. If the tile still reads this, send the diagnostics (see below). |
| At the gate the FO never asks about a wrong frequency | The app has no station list for your airport (the **Radios** tile shows no **Stations at …** row), or no flight plan is loaded, or SayIntentions has not named a station yet. | Fetch the flight plan on the INIT page and start the flight in SayIntentions. Without a station list the FO stays quiet on purpose. |
| The FO asked once and does not ask again | It asks once for the same pair of frequencies. | Tune the radio, or press **Tune** on the tile. |
| COM1 jumps back to another frequency about a second after you change it, or your squawk code changes by itself | MSFS's own ATC helper is tuning the radio. | In MSFS, Assistance options, switch **AI Radio Communications (ATC)** off. |
| The cockpit push-to-talk does nothing | MSFS is not running, the button is not bound to the switch in ProSim, or the LVAR option in SayIntentions is off. | Check the three steps in "Push-to-talk from the cockpit". |
| With **Radio Hand-over** on, you never get the radios at the holding point | The app does not know the departure runway. | Enter the runway in the FMS before you taxi. Say *"I have the radios"* to take them now. |
| The arrival gate from ATC is not found by GSX | The gate ATC picked does not exist in your scenery. | Choose the gate yourself on the OFP page. Untick **Arrival gate from ATC** if it happens often. |

For anything else: reproduce it, then use **Export diagnostics** on the Logs page and send
the zip. Your key is never in the logs and is removed from the exported settings.

## Related chapters

- [Voice First Officer](03-voice-fo.md): the radio calls in detail, "First Officer works the radios".
- [Settings reference](04-settings-reference.md): the `sayIntentions` section and
  `atc-requests.json`.
- [Speech recognition server](16-speech-recognition-server.md): the FO hears requests more
  reliably with one.
- [Troubleshooting](05-troubleshooting.md).

---

**Next:** [MCDU: "Check the box"](19-mcdu-box-check.md) · [Manual contents](README.md)
