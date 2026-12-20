# Voice First Officer

## Talking to the FO

- **Push-to-talk** (default): bind a key or joystick button under Settings → Voice & Crew → Listening & Push-to-Talk (**FO push-to-talk**); hold, speak, release. The header's mic pill
  shows LISTENING while the mic is open. Continuous mode (**Listening mode** on the same page)
  is available for boom-mic setups.
- **Recognition** tries your speech recognition server first (if configured; setup in
  [chapter 16](16-speech-recognition-server.md)) and falls back to
  Windows offline recognition. Misheard phrases snap to the nearest expected phrase; a
  genuinely unclear response gets a "say again?". A near miss earns *"Say again — did you
  mean …?"* —
  answer *yes*, or just say the command again. Never on the takeoff roll, in the initial
  climb, on the rollout or airborne below 1,000 ft radio height (**No 'did you mean' below**,
  advanced): there an FMA read or capture call that nearly matched is simply acknowledged and
  anything else is let go without a word.
- **Please and thank you are fine.** Courtesy words at the start or end of what you say
  ("please run the departure briefing", "gear up please", "… thanks") are dropped before
  matching, so they never cost a "did you mean". A courtesy word inside a phrase stays.
- The FO ignores the microphone while it speaks and drops a transcript that repeats what it
  said in the last 15 seconds (**Own-words window**, advanced) — your answer to a "did you
  mean" and the open checklist line's reply are never dropped.
- When you repeat the FO's last line (the FO says *"De-icing complete — packs on, ditching
  off"* and you answer *"packs on, ditching off"*), the FO takes it and says nothing. This
  is for words that are no command, up to 15 seconds after the FO's line. Before, the FO
  said *"Didn't catch that"*.
- A separate binding, **ATC push-to-talk (mute)**, silences the FO while you transmit to
  online ATC; **ATC mute from a ProSim switch** does the same from a sidestick or hand-mic
  switch in ProSim.

## What can I say?

Press the **mic pill** in the header of any page (it reads READY, LISTENING or PAUSED — the
FO's ear). The Voice Reference drawer lists every phrase
that is live right now — FO, ground crew, cabin crew, ATC and checklists on their own tabs,
with what each phrase does, what comes back, and the badges that matter (pilot-flying only,
INT/CAB channel, phase, value, dialogue). Type a word to filter every tab. Phrases from your
own `commands.json` appear under "From commands.json". Open it directly with
`http://localhost:5320/?voice=1`.

### Heard but not understood

Everything you say that the FO has no action for — no command, no checklist answer, no
question it could take — is kept on the Voice status page (`/speech`, **Heard but not
understood**), grouped by phrase with a count and where you said it (idle, which checklist
line was waiting, or a declined "did you mean"). A phrase at 3+ turns amber: that is the
command to add. The hint under the list names the file for each kind (`commands.json`,
`atc-requests.json`, a checklist line's `acceptedPhrases`; the words of a line's
`expectedResponse` are an answer without an entry there) under
`%LOCALAPPDATA%\ProsimCompanion\config`. Words absorbed during the takeoff roll, rotation,
short final and the landing roll are counted but never listed — those were callouts. The
session log keeps every one as `voice.unmatched`; the switch is Settings → Voice & Crew → Listening & Push-to-Talk → **Track phrases the FO did not understand** (on by
default).

### Ask the First Officer

Everything above is an exact phrase. With **Ask the First Officer** switched on (Settings → Language Model (LLM)) you can also just ask: *"what is our fuel on board"*,
*"how long to top of descent"*, *"tell me the destination weather"*, *"are we above the
minimum takeoff fuel"*, *"what time do we land"*. The rule: the utterance starts with one of
the question lead-ins (what, how, when, tell me, are we, question…), is at least four words
long, and matched no exact phrase — known phrases always win, so an exact phrase is never
taken for a question. The FO answers in one or two sentences from what the app knows right now (phase,
fuel and plan figures, weights, distance and ETA, block and flight times, the weather cards,
the briefed minima, the OFP basics, open tech-log items) and from nothing else: *"I don't have
that."* when the facts do not cover it. Every number in the answer is checked against those
facts; an answer that fails the check is asked for once more, strictly, and after that you
hear *"I don't have a verified answer for that."* If nothing is heard two seconds after the
question — the model thinking, or the voice still being made — the FO says *"Stand by."*
(dropped unspoken if the answer starts first); after six seconds without an answer, the fixed
line. A plain acknowledgement (*"no questions, thank you for the briefing"*, *"copied"*,
*"okay thanks"*) is never sent to the model: the FO says *"Roger."* with **Answer
acknowledgements with 'Roger'** on, otherwise nothing. The answer is only ever
spoken — it is never read as a command, so an answer that happens to contain "set heading"
does nothing. Below ten thousand feet in the climb, descent and approach (the sterile
cockpit) a question is heard but not answered. Needs the LLM (the **Server & Model** card on the same page) and the **LAN speech server** — the offline Windows engine only hears exact phrases.

**Small talk and fun facts** (a second switch on the same card, off by default) lets you ask
anything: *"who is better, Chelsea or Arsenal"*, *"tell me a fun fact"*, *"what is the
capital of Peru"*. No lead-in word is needed — any sentence of four words or more that matched
nothing else and is shaped like a question (a question word up front, or the recognizer's
question mark) goes to the FO; a plain remark is not sent. A question that mentions the flight (fuel, weights, speeds,
altitude, runway, weather, times, passengers…) still takes the strict path above. On the
small-talk path the FO answers from general knowledge, in character, one or two light
sentences; numbers there are trivia and are not verified, but a sentence about *this* flight
with a figure in it is thrown away and you hear the fixed line instead. The FO is told to say
it is not sure rather than guess a name, date or number, but it can still be wrong. If the FO says *"Let
me check."* the question turned out to be about the flight and the strict answer follows.

**"What are we flying over?"** (the fourth switch on the card, off by default) answers the
question every passenger asks: *"what are we flying over"*, *"where are we"*, *"what is that
city on the left"*, *"what country is this"*. The FO answers at once from an **atlas built
into the app** — no internet needed — naming the country (and which part of it), the
mountains, desert or sea below, and the nearest notable towns with distance and which side
they are on: *"We're over the Alps in northern Italy, about 30 miles north of Turin. Nearest
town is Aosta, 12 miles out on the left."* On the ground the FO does not say "over": at an
airport of your flight plan you hear *"We're at Helsinki, in southern Finland. Nearest town
is Vantaa, 3 miles away."*, anywhere else *"We're in …"*. Then the language model adds a fact or two about
those places. These phrases need no lead-in word and no minimum length, and they work with
small talk off. The position line never comes from the model, so it is always the same for the
same spot; "left" and "right" are relative to the track, so in a strong crosswind a town
"ahead" may sit a few degrees off the nose.

**Wikipedia facts** (the fifth switch, only with the one above) makes the FO take those facts
from a short Wikipedia summary of the nearest town instead of the model's memory: one small
request to `en.wikipedia.org` per place, a three-second limit, cached after the first time,
and nothing but the place name is sent. If the fetch fails or finds nothing, you still get the
position and the model's own facts.

The same switch is used in small talk. When you ask about a place of your flight by its name
(a town, region, sea or country at the destination, at the origin or below the aircraft - for
example "any interesting facts about" the destination city), the FO takes the facts from the
Wikipedia summary of that place. With the switch off, or with no article, the FO is told not to
invent and says when it does not know much about the place.

### Region facts in the cruise

**Region Facts** (its own card on the Language Model (LLM) page, off by default) is the unprompted
cousin of the question above: every fifteen to thirty minutes in the cruise — the gap is
drawn at random between your shortest and longest setting, so it never feels like a timer —
the FO offers a short fact about the country or sea below: *"We're over the Netherlands — a
good quarter of what you see down there sits below sea level, held back by dykes and
pumps."* The region comes from the same built-in atlas (no internet needed). The fact comes
from the language model when it is on and healthy (two sentences, the same guard as the
place facts — nothing about this flight; **Facts from the language model** turns that tier
off) and otherwise from the curated file
`%LOCALAPPDATA%\ProsimCompanion\config\region-facts.json` — edit it to add your own, keyed
by country code (`"FR"`, `"GB"`) or `"sea:North Sea"`, one array of sentences per key; your
edits survive updates. To add facts without editing that file, make a folder
`region-facts.d` beside it and put your own `.json` packs there (same format): they are added
after the main file in file-name order, a fact that is already there is dropped, and the
unedited `region-facts.json` keeps getting the app's updates. Two switches (both off) make the facts more reliable: **Curated
facts first** lets the file speak first and asks the model only where the file has no fact
for the region; **Ground model facts in Wikipedia** gives the model the region's Wikipedia
summary as its only source (it needs internet, and sends the country or sea name only). With
the second switch on and no summary to be had, the model is not asked at all — the file
speaks, or the FO says nothing — so the FO never speaks a region fact from the model's own
memory. Never the same region twice in a flight, at most **Facts per flight**
(four) per leg, and silent outside the cruise, while the flight is not live, in the sterile
cockpit, after *"quiet please"*, and over water the atlas
does not name. With the FO persona on, a curated fact is spoken in the persona's voice with
every figure locked.

The atlas: country outlines from [Natural Earth](https://www.naturalearthdata.com/) 1:110m,
seas and natural regions from Natural Earth 1:50m (both public domain), towns from
[GeoNames](https://www.geonames.org/) (`cities15000`, towns of 25 000 and up plus every
capital and first-order seat; licensed [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)).

## Spoken checklists

Say the checklist's start phrase (e.g. *"before start checklist"*). The FO reads each
challenge and listens indefinitely for your response; wrong responses get an "are you sure?"
and the FO never gives up — say **"skip"** (or **"skip item"**) to move past an item, **"say
again"** (or **"repeat"**) to repeat, **"hold the checklist"** (or **"standby"**) to pause and
**"resume checklist"** (or **"continue"**, **"continue checklist"**, **"continue the
checklist"**, **"resume the checklist"**) to go on, **"cancel checklist"** or **"restart
checklist"**. *Skip*, *skip item*, *say again*, *hold the checklist*, *cancel (the) checklist*,
*resume checklist*, *continue (the) checklist* and *restart checklist* also count at the start or end of a longer
transcript while a line waits ("… Celsius, skip" from the cabin PA with your "skip" at the
end); *repeat*, *standby* and *continue* must be said on their own. After 60 seconds of
silence on an open line the FO reminds you once: *"Still waiting on Minimum, Captain — say
the answer, or skip."* Items with a dataref condition verify against the aircraft; the visual runner on the
Checklists page stays in sync. The flight-control check is fully monitored (your sweep is
watched at 30 Hz, then the FO answers with the FO-side controls). After each FO-side control
goes back to the centre, the app checks that ProSim reads neutral and writes the centre one
more time if it does not.

While a checklist is on hold, its own name goes on with it: *"lineup checklist"* on a held
Lineup checklist gets *"Resuming Lineup checklist, Strobe."* — it does not start again. A short
answer to the held line (*"strobe on"*) also ends the hold and is that line's answer. The name
of a different checklist replaces the held one: you hear *"Lineup checklist cancelled."* first,
then the new checklist. While a line waits (no hold), the name of a different checklist gets a
question — *"Cancel Taxi and run Taxi In?"* — **"yes"** cancels and starts, anything else goes
back to the waiting line. After landing (rollout, taxi in, shutdown) *"taxi checklist"* means
the Taxi In checklist; if you say *"taxi in checklist"* you never get the departure Taxi
checklist.

**Anti-ice calls** (part of **Engine & flap call responses**): say *"engine anti-ice on"* (or
off, or *"wing anti-ice on"*) after the threat brief's "icing conditions, engine anti-ice"
and the FO checks the overhead switches — *"Engine anti-ice on, checked."*, or *"… I show
engine two off."* when a switch disagrees. Verbal only.

**Read through lines already set** (Settings → Voice & Crew → First Officer, off by
default): a verify line whose switch is already in the expected position when the FO reaches
it is spoken with its answer in one breath — *"Flaps, retracted."* — and completed without
waiting for you. You still hear every line, so the run never sounds as if it jumped. Lines
that need a read-back (numbers, the takeoff flap config), lines whose dataref ProSim has not
yet reported, and every line without a dataref condition still wait for your reply.

**Accept a fuel figure at "Fuel Quantity"** (Settings → Voice & Crew → First Officer, off by
default): answer the *Fuel Quantity* line with the fuel on board — *"nine thousand six hundred
kilograms loaded"*, *"nine point six tonnes"* — in kilograms, tonnes or pounds. A figure within
300 kg of the fuel on board checks the line. A figure further away gets *"I see nine thousand
six hundred kilograms on board."*, the FO says the line again, and it waits for your answer.
Off: the line takes *"checked"*, and a bare figure is taken as before, without a look at the
tanks.

**Read out the taxi route** (Settings → Voice & Crew → First Officer, off by default; needs
SayIntentions): the FO says the taxi route that SayIntentions has. There are three moments.

- In the departure briefing, as the last sentence: *"SayIntentions expects taxi via Charlie,
  Alpha four, Alpha, cross runway two eight, Alpha six to holding point three four - Ground
  will confirm."* No route, no sentence.
- After a taxi clearance was read back, once: what comes after a hold-short (*"After the
  crossing it's Alpha six to the holding point, about two kilometres in all."*), a runway the
  route crosses that Ground did not name, and the length. When Ground said everything, only
  the length. This also applies after landing, when Ground gives the route to the gate.
- When you ask: *"what's our taxi route"*, *"say the taxi route"* or *"taxi route?"*. The answer
  is the whole route, or *"No taxi route from SayIntentions yet."*

The FO waits while a checklist runs, while it is on the walkaround, while somebody talks on
COM1 and while a question waits for your answer. It says nothing about the route in the takeoff
roll, in the landing rollout or below 1,000 ft. A taxiway that MSFS does not have is still
said: the route is SayIntentions' route. A runway is named as Ground named it (SayIntentions
can write 22L where Ground says 04R - it is the same runway).

**Tell me when the runway changed** (Settings → Voice & Crew → First Officer, off by default):
the FO tells you when the runway in use is not the runway in the FMS. It does this only while
the FMS still has the planned runway of the flight plan. If you changed the FMS already, it
stays quiet.

- Departure: after the departure briefing, on the ground, until the line-up clearance. The
  runway in use comes from Ground's taxi clearance, then from SayIntentions, then from the ATIS.
  *"ATIS has runway three four in use, we planned two eight, you'll want to change it in the
  MCDU."* Once for each runway.
- When the FMS has a third runway (not the planned one, not the one in use), the FO says once:
  *"Runway in use is three four, the FMS has two eight."*
- Arrival: one notice in the descent when the destination ATIS has another landing runway:
  *"Helsinki ATIS has runway zero four left for landing, the FMS has one five."*

In this version the FO does not change the runway in the MCDU. It tells you, and you change it.

**Airport extras** (Settings → Flight Deck → Briefings, card **Airport extras**, off by
default): for pilots who keep their own notes about airports in a small service on their own
PC or network. Before a departure briefing (before taxi) and before an arrival briefing the app
asks that service for notes about the airport. The FO says at most two of them at the end of
the briefing: *"From your airport notes: ..."*. The app sends the airport, departure or
arrival, the runway and the stand, and your token. It sends nothing else. If the service does
not answer within the timeout (2 seconds), the briefing goes on without the notes. Use
**Test connection** to see that the service answers. The format that the service must use is
in `docs/integrations/airport-extras.md`. If you do not have such a service, leave this off.

**Answer thank you** (Settings → Voice & Crew → First Officer, off by default): say *"thank
you"*, *"thanks"* or *"cheers"* within 20 seconds of the FO's last word or action and it answers
*"You're welcome, Captain."* (three wordings, in turn). Never on the takeoff roll, in the initial
climb or on the rollout, and never for a transcript the speech engine was unsure of. The switch
is off by default because Whisper writes *"Thank you."* for a breath — a bare
courtesy outside the window is absorbed in silence, never a "say again".

**Answer lookout calls and greetings** (Settings → Voice & Crew → First Officer, off by
default): on the ground, say *"Clear left side"* (or *"clear left"*, *"clear on the left"*,
*"left side clear"*) and the FO answers *"Clear right side."* — the other side. Ask *"Are we
clear on the right side?"* (or *"is the right side clear?"*, *"clear on your side?"* — the FO's
side is the right one) and the FO answers for the side you asked: *"Clear right side."*. Say *"Welcome
aboard"*, *"How are you doing?"* or *"Nice to meet you"* and the FO gives a short reply
(*"Thank you, Captain."*, *"Good, thanks, Captain."*). The FO does not look outside: the
answer is the crew call only. It answers only when your whole sentence is one of these calls,
never on the takeoff roll, in the initial climb or on the rollout, never while it is on the
walkaround, and never for a transcript the speech engine was unsure of. With the switch off
the FO stays silent for these calls. On or off, they are never taken as a question about the
place below and never get "Repeat please". If **Small talk** is on, a longer greeting (four
words or more) goes to small talk as before.

A `confirmCallout` in your checklist file may carry a live value: `{fuel}` (or
`{fuelQuantity}`), `{altimeter}`, `{qnh}`, `{v1}`, `{vr}`, `{v2}`, `{flex}`, `{runway}`,
`{flightLevel}`, `{takeoffConfig}`. A brace word the app does not know is left out, never read
aloud (a warning names it in the log once).

**How numbers are said.** The FO says a quantity as a number — fuel is *"eight thousand seven
hundred kilograms"* (to the nearest 100), the loadsheet *"sixty two point three tonnes"*,
*"one hundred forty eight"* passengers, *"ten thousand feet"*. QNH, headings, flight levels,
squawks, frequencies, runways, speeds, wind and clock times are said digit by digit (*"one
zero one three"*, *"V one, one four zero"*, *"zero niner zero zero zulu"*). You may write
plain figures in your own checklist and phrase files — `8700 kilograms`, `speed 230` — and
the FO says them the same way. On the radio the FO follows the phraseology you pick under
Settings → Radio & ATC → SayIntentions Link → **Phraseology** (ICAO, FAA or UK CAP 413);
cockpit talk does not change with it.

**How abbreviations are said.** Some abbreviations are said as a word — ECAM, SID, STAR,
ATIS, ADIRS, TOGA, TCAS, METAR, NOTAM — and some letter by letter — APU, FMS, ATC, MCDU,
ILS, QNH. The list is `%LOCALAPPDATA%\ProsimCompanion\config\pronunciations.json`. Under
`words`, the right side is the spelling the voice reads (`"ECAM": "ee-cam"`); under `letters`
is every abbreviation that is spelled out. Voice engines do not read a spelling the same
way: if a word sounds wrong on yours, change its spelling and restart the app. You only
need to list what you change — your entries are added to the built-in ones — and an empty
spelling (`"SID": ""`) leaves that abbreviation exactly as written. Only the capital form
of a whole word is changed, so write abbreviations in capitals in your own checklist and
phrase files (`ECAM status`, not `E CAM status`).

**Airport names.** The FO says an airport by its name, not by its four-letter code — EGLL
is *"Heathrow"*. The list is `%LOCALAPPDATA%\ProsimCompanion\config\airport-names.json`:
each airport has the `name` that is said and its `city`. Change a name to what your crews
say, or copy the city into it, and restart the app. An airport that is not in the list is
named from your Navigraph database when you have one, and spelled otherwise (*"Echo Golf
Lima Lima"*).

**Flight numbers.** A flight number is said with the airline's radio callsign — BA124 is
*"Speedbird one two four"*. The list is
`%LOCALAPPDATA%\ProsimCompanion\config\airline-callsigns.json`; add your airline or correct a
callsign there. An airline that is not in the list is spelled by its letters.

A line may carry a `system` tag (`"system": "apu"` — the shipped checklists tag the APU,
gear, flaps, autobrake, brakes, anti-ice, packs, fuel, lights, engines, spoilers, radar,
transponder, TCAS, ADIRS and flight-control lines). When an open tech-log item is about that
system — its **System** field on the Tech Log page, or a word of its title ("APU inoperative"
matches `apu`) — the FO can challenge the line as *"A P U — note, open tech log item: APU
inoperative."*, once per item per run; the line still verifies in the usual way. This is
**off by default**: the tech log is read once at duty start, on request, and in the departure
and arrival briefings, not on checklist lines. Switch: Settings → Before Flight → Tech Log & Logbook → **Flag checklist lines**. With it on, you can acknowledge the note with *"noted"*,
*"okay"*, *"copy"*, *"roger"* or *"understood"*: the FO says the line again and waits for its
answer. These words do not complete the line.

## Callouts & monitoring

SOP callouts (thrust set, one hundred, V1, rotate, positive climb, transition, one-thousand-
to-go, approach 1000/500, minimums, rollout calls) fire from live data; minimums arm only
from the minima you enter on Settings → Voice & Crew → First Officer or confirm to the FO in
the arrival briefing. With *Check minimums against the runway* on (Settings → Flight Deck → Briefings → Minima Capture, off by default) the FO asks a second time when the decision
altitude you gave is less than 200 ft or more than 1,500 ft above the runway: *"Decision
altitude two six three feet — that is one zero zero feet above the runway. Confirm, or say the
minimums again."* Say *"confirmed"* to keep it, or say the minimums again. The Approach checklist's *Minimum*
line asks the same question, and a value you type on the Status page gets a warning line
instead (the value is kept).

One rule needs no setting: a decision altitude or MDA at or below the runway elevation is never
taken. For a CAT II or CAT III approach say the kind - *"decision height one zero five"*,
*"radio altimeter one zero five"* or *"cat two, one zero five"*. If you say only the figure
(*"one zero five feet"*) and it is at or below the runway, the FO asks *"One zero five feet is
below the runway — decision height on the radio altimeter?"*; *"yes"* stores a decision height,
and the callouts then use the radio altimeter. With no runway elevation in the nav data, a bare
figure under 200 ft gets *"… decision height on the radio altimeter, or decision altitude?"*.
The Approach checklist's *Minimum* line says a value that is already stored (*"Minimum, decision
height one zero five, set"*); a stored decision altitude below the runway (typed on the Status
page, for example) is dropped there with *"The stored minimum is below the runway"* and asked
again, and it never arms the *one hundred above* / *minimums* callouts. Stabilized-approach gates call
*"stabilized"* or *"unstable, go around"* at the 1000 ft gate. The gates are yours to set —
airlines differ — on **Settings → Flight Deck → Placards, Limits & Approach Gates → Approach
Gates**: per gate the height, whether the gear must be down, the minimum flap lever, the
speed band around VLS, the maximum sink rate, and whether a pass is spoken. Add a gate (a
1500 ft gate, say) or remove one. The same page holds the flap and gear placard speeds and
the height of the *"gear still down"* reminder in the climb. Flow monitoring speaks
advisories (landing lights, flaps/gear ceilings, parking brake with thrust, seatbelts, icing
conditions, anti-ice left on, ISA deviation) once per condition with a cooldown. You can
answer an advisory: *"no anti-ice"*, *"negative"*, *"not required"*, *"disregard"*,
*"copied"* or *"noted"* within 20 seconds gets *"Copied."*, and that advisory then stays
quiet until its condition has been gone for 30 seconds and comes back. After the *"no"* only the
advisory's own subject counts (*"no anti-ice"* after the icing advisory, *"no landing lights"*
after the landing-lights one): *"negative, gear down"* is a command and goes to the command. Sterile
cockpit suppresses chatter below 10,000 ft in climb/descent phases.

Every altitude the FO speaks — a callout, *"what is our altitude"*, the altitude in a radio
call, the minima crossing — is your own PFD altitude (the captain's side, or the FO's side
when **Your seat** is right): QNH-corrected below the transition, the pressure altitude on
standard. The true altitude is used only while ProSim has not yet sent the PFD value.

**Transition reminders** (Settings → Flight Deck → Callouts → Transition
Reminders, off by default): the FO reminds you to set the altimeter when you have not.
Climbing through the departure airport's transition altitude still on QNH: *"Transition
altitude. Standard, please."* Descending through the destination's transition level still on
standard: *"Transition level. QNH one zero one three, please."* (the destination METAR; *"QNH,
please"* when there is none). The figures come from your Navigraph database for each airport
— without the database the FO says nothing, it never guesses. **Patience** (30 s) is how long
the FO waits past the crossing before speaking; set the altimeter inside that and nothing is
said. One reminder per crossing; a go-around re-arms both.

**De-icing packs procedure** (Settings → Ground Services → De-icing & GSX Questions → De-Icing → *Packs
procedure*, off by default): when the GSX de-icing crew is called the FO says *"De-icing
starting — packs off, ditching on"*, waits twenty seconds and checks the overhead PACK OFF
and DITCHING ON lights — *"Packs off, ditching on — checked"*, or one reminder naming what
is still wrong. When the crew leaves: *"De-icing complete — packs on, ditching off"* with the
same check. Read-only: the FO never touches the switches. While the trucks spray, the PACK
FAULT abnormals are held — packs off is the procedure, not a failure. The FO's own de-icing
question (*"Captain, conditions call for de-icing — … Request it?"*, with the outside air
temperature and what the weather report shows) is answered with *yes* /
*request de-icing* or *negative* / *no de-icing*; silence leaves it standing until the
answer timeout.

### In-flight monitoring

Six extra monitors live on the same page under **In-flight monitoring**: **Fuel check**,
**Takeoff gross error check**, **Destination weather watch**, **Read-backs**, **Wind limits**
and **Step-climb advice** (described at the end of this chapter). Each has its own switch and
all are **off** until you turn them on; each needs the flight to be live (ProSim connected,
real flight data). **Fuel decision and holding** in the list below has its switch on another
page.

- **Fuel check.** In the cruise, every 30 minutes (your interval) and whenever you say
  *"fuel check"*, the FO reads the last flight-plan fix you passed, the fuel on board, how far
  you are from the SimBrief plan at that point, and the estimated landing fuel against the
  planned figure: *"Fuel check. Past KONAN, fuel on board 6.2 tonnes, 200 kilos below plan.
  Estimated landing fuel 2.9 tonnes, planned 3.1."* A whole tonne has no ".0" (*"1 tonne above
  plan"*, *"2 tonnes"*, *"2.5 tonnes"*). A shortfall beyond your margin is spoken
  with priority. The check needs the SimBrief OFP (the navlog comes with it) and the aircraft
  position; without them it falls back to burn rate × time to the ETA. On the ground before
  the flight the answer is the plain figure: *"Not airborne yet — fuel on board 6.8 tonnes,
  plan 9.8 tonnes."*
- **Fuel decision and holding** (Settings → Before Flight → Loadsheet & Fuel → **Fuel decision**). With
  **Fuel decision at dispatch** on, the FO reads the destination TAF at your ETA right after the
  OFP import and, when the weather calls for it, asks *"Destination TAF has thunderstorms around
  our arrival — recommend 20 minutes holding, 800 kilos. Take it?"* Say *"take it"* and the INIT
  block fuel goes up by that figure (rounded to 100 kg) — the fuel truck follows. Say *"no"* and
  the plan stands. The legality line *"destination below minima at ETA — an alternate is
  required"* is spoken as advice only. At any time: *"fuel decision"* for the advice, *"extra
  fuel 20 minutes"* or *"extra fuel 7 hundred"* to add fuel directly, and in flight *"how long
  can we hold?"* — *"We can hold for 25 minutes before we have to divert."* (fuel over the
  destination at the current burn, minus the alternate and the final reserve, at the holding
  burn). The holding time also sits on the Fuel page and the Flight Status hero after every fuel
  check.
- **Fuel burn against the plan** (*Check the fuel burn against the plan*, on the same page, off
  until you turn it on). In the cruise the FO compares the fuel burned between two flight-plan
  fixes (at least 20 minutes apart) with what the plan burns between the same fixes. When two
  stretches in a row are more than your tolerance (25 %) from the plan, the FO says so, once per
  flight: *"Fuel flow looks low: we are burning about 400 kilos an hour against 2,200 planned.
  Worth a look at the fuel page."* The comparison is always written to the session log and the
  debrief uses it: a burn outside the plan is said in the debrief and never called "as
  expected". The debrief and the end-of-day summary say *"used from takeoff to blocks"* for the
  fuel they count, and with the duty-time warning on the day summary counts the duty *"from
  report"*.
- **Takeoff gross error check.** Once the final loadsheet has been sent and the FMS PERF TO page has
  V-speeds, the FO compares the aircraft's zero fuel weight and fuel with the loadsheet, and
  the FMS flaps, flex and V1/VR/V2 with the result on the **Takeoff** performance page —
  *"Gross error check: checked."* or each mismatch by name. Once per loadsheet; again if the
  final is revised. Say *"gross error check"* to run it any time. If you never used the
  Takeoff page the FO says so ("takeoff performance not compared"). The same check names a
  FLEX temperature in the FMS when the departure runway is contaminated: *"Gross error check:
  flex set on a contaminated runway - TOGA required."* The surface state is the one the
  departure briefing uses (snow or freezing precipitation in the weather report). With no
  weather report the FO says nothing about it.
- **Destination weather watch.** From the cruise, when the destination METAR changes in a way
  that matters — visibility or ceiling crossing your thresholds (down or back up), a new ATIS
  letter, a tailwind on the planned runway — the FO tells you, and adds the alternate's weather
  when the destination has dropped below a limit. Each kind of change is spoken at most once
  per 15 minutes (your setting). Steady weather is never repeated.
- **Read-backs.** State a figure and the FO checks it against the aircraft: *"altimeter one
  zero one three"* (EFIS baro), *"V speeds one four one, one four four, one four seven"* (FMS
  PERF TO), *"runway two seven right"* (the briefed departure or arrival runway), *"minimums
  four one zero"* (the minima you entered). The answer is *"QNH one zero one three, checked."*
  or *"Negative. I read QNH one zero one seven."* A lead-in with no figure (*"minimums check"*)
  is still the checklist's. While a spoken checklist line waits for its answer, a figure with
  its lead-in is that line's answer and not a read-back: *"minimums one eight seven"* on the
  Descent checklist's *Minimum* line completes the line (also with an older, edited
  `descent.json`). Say *"read back minimums one eight seven"* when you want the check while
  a line waits. *"Read back …"*, *"check …"* or *"confirm …"* may lead in
  (*"read back altimeter one zero one three"*), and *"altimeter standard"* is checked
  against 1013 — *"Standard, checked."*
- **Wind limits.** *"Wind check"* resolves the current METAR wind onto the runway in use —
  the departure runway until you are airborne, the landing runway after — and judges it, gust
  included, against your aircraft limits (Settings → Flight Deck → Placards, Limits & Approach Gates → **Wind and Runway Limits**; A320 demonstrated values by default): *"Runway two seven: Crosswind component 24
  knots, headwind 12, within limits."* or *"… exceeds the wet-runway crosswind limit of 33
  knots."* *"Runway condition"* reads the Landing page's selection (Dry / Wet / RWYCC 5…1) and
  its crosswind limit. The same sentence follows the wind clause in the departure and arrival
  briefings. **Approach wind advisory** (its own switch) makes the FO say once, on the approach,
  when the destination wind puts the landing runway beyond a limit.

## Diversion

Settings → Before Flight → Flight Plan (OFP) → **Diversion → Diversion workflow** (off by default). Say
*"divert to the alternate"*, *"divert to echo golf lima lima"* (the ICAO in phonetics) or
*"we are diverting for weather"* — or press **Divert to …** on the OFP page's Diversion card.
The new destination replaces the plan's everywhere: the distance and ETA on Flight Status and
the Flight Monitor, the weather cards and the destination weather watch, the arrival briefing
(set the new destination in the MCDU, then *"brief the arrival"*), the GSX arrival gate, the fuel
check (back to burn × time to the new ETA) and, after landing, the logbook (*EGLL → LIRN · DIV*),
the debrief and the day's leg (*planned LIRF, flew LIRN*). The FO says *"Diverting to Naples.
Arrival briefing for Naples when you're ready."* and offers the RAD NAV retune (*"tune the
ILS"*, the normal gate with its cancel window) when MCDU actuation is on and *"request
diversion"* when SayIntentions is on. The company receives *DIVERSION LIRN REASON WEATHER* in
the MCDU RCVD MSGS and answers *ROGER DIVERSION, HANDLING ARRANGED LIRN, CALL ON BLOCKS*. Say
*"cancel the diversion"* to go back to the plan. A new OFP ends the diversion by itself.

## Briefings, radios, FCU

*"Tune the ILS"* enters the **ident** first, so the RAD NAV page shows ident, frequency and
the course the FMGC fills in from its database; only when ProSim answers NOT IN DATA BASE does
the FO clear the scratchpad and enter the frequency instead.

### First Officer works the radios (SayIntentions)

Settings → Radio & ATC → First Officer on the Radio → **First Officer works the radios** (off by default). The
SayIntentions copilot is switched off and your FO does its job in one voice: every ATC
instruction is read back and closed with your callsign (*"Climb FL140, Speedbird 850."*,
*"Contacting Tower on 119.355, Speedbird 850."*), COM1 is tuned on a hand-off (standby first,
then swap), and four seconds later the FO checks in on the new frequency: *"Good evening,
Testair 972, climbing through FL180 for FL210 on KEMA5C."* — the greeting from the sim's local
clock, the level from ProSim, the cleared level from ATC's last instruction, the SID or STAR from
SayIntentions. In the descent and on the approach, once the FO has read back a heading or the
approach clearance, the check-in names the approach and not the arrival route: *"… descending
through 2,100 for 2,000 feet on the ILS runway 15."* (after a heading only: *"on vectors for
the ILS runway 15"*). Broadcasts to all aircraft (an ATIS change) get no read-back; ATC's own plans and
explanations ("I'll have you descending in about five minutes", "this will give you room to
descend", "notify if you're ready to descend") are answered *"Roger"* or left out of the read-back, and *"have you got information
Victor?"* is answered from the ATIS letter the weather cards hold - with another letter on the
card the FO says which, and that it gets the new one: *"negative, we have information November,
will pick up Oscar"*. A SID or STAR in a read-back is spoken in words, as in the check-in
(*"Cleared for the Intor niner Bravo arrival"*); the text sent to SayIntentions keeps the identifier.
A message that is only *"Expect ..."* (*"Expect the ILS approach runway 03"*) is not read back: the FO
answers with the callsign only. Beside a clearance, a separate *"Expect ..."* sentence is read back only when
it has a time or a limit you must use (*"Expect further clearance at 25"*, *"expect departure in 2 minutes"*);
*"Expect lower closer to destination"* is not read back. The FO also does not read back what ATC only
confirms (*"XILA6P arrival acknowledged"*) or explains (*"That's not the route ... New instructions: taxi to ..."*
gives only the taxi instruction). *"You need to be below 250 knots"* is read back as *"Speed below two five
zero knots"*.
An ATIS letter that ATC names in passing (*"..., information Kilo"*) is read back only when the
weather card holds that letter. A runway is always said with two digits (*"holding point runway
zero three"*, *"zero four right"*) in the ICAO and UK styles, also when it is written "3" or "4R". A runway that
ATC writes digit by digit with hyphens (*"runway 1-9-left"*) is read back as the runway: *"runway
one niner left"*.
The traffic ATC names after a hold-short (*"hold short of runway 34, landing traffic, an ATR 1
mile final"*) is not read back: *"Hold short of runway 34, ..."*. Stands are always
spelled digit by digit on the radio (*"stand three one one"*, never "three hundred and eleven").
A flight level ATC writes in words (*"flight level one hundred"*) is read back as a level
(*"FL100"*), *"You're cleared to leave the hold"* is read back *"Cleared to leave the hold"*,
*"resume your arrival"* as *"resume the arrival"*, and every taxiway after "via" is spelled,
two-letter ones too (*"via Yankee, Alpha Charlie, Alpha Victor"*).
Your own calls (clearance, push, taxi, takeoff requests) stay the voice requests below; at the
holding point say *"ready for departure"*, *"request departure"* or *"request takeoff"* and the
FO calls Tower: *"Tower, Speedbird 850, holding point runway 27R, ready for departure."* Say
*"I have the radios"* to answer ATC
yourself and *"you have the radios"* to hand back. Leave **FO speaks the transmission** on: ATC
hears the text, SayIntentions itself stays silent, so you hear each call once, in the FO voice.
The comms hand-over by phase is ignored while this is on.

The briefing opens with the greeting for the **sim's local time at the aircraft** ("Good
afternoon, Captain" at a 16:35 sim clock, whatever the real-world time): the time of day
comes from MSFS, not from the PC clock, and when MSFS is not running the FO opens with
"Captain," and no time-of-day greeting at all.

- *"Brief the departure"* / *"brief the arrival"* — composed from the FMS plan, Navigraph
  DFD procedures, live weather and your minima. The SID and STAR are spoken the way a crew says
  them — *"Brookmans Park seven Foxtrot"* for BPK7F, *"Logan two Hotel"* for LOGAN2H — using the
  fix names from your SimBrief plan, then the Navigraph database; a fix neither knows is
  spelled phonetically. The FO's radio check-ins use the same names. With an LLM configured the wording is
  natural and the FO starts speaking after the model's first sentence, not after the whole
  reply (Settings → Language Model (LLM) → **Speak while the model writes**, on by
  default; the same switch covers the debrief). Every sentence is checked before it is spoken
  — numbers written as words included — and if one is wrong, or the model stops, the plain
  template finishes the briefing without starting again. A safety callout (minimums, V1) cuts
  a briefing short for good; ask again for a fresh one. With open tech-log items the departure briefing ends with *"Open tech log items:
  …"* (three titles, then "and N more"); the arrival briefing names only the items that
  bear on the landing — MEL category A or B, or anything about brakes, gear, spoilers,
  reversers, autobrake or anti-skid (Settings → Before Flight → Tech Log & Logbook →
  **Open items in the briefings**).
- The briefings say an ILS ident letter by letter in spelling words: *"I L S Uniform Sierra
  Alpha"*, not the ident as a word.
- **After the briefing** the FO asks *"Any questions, captain?"*. Say *"no questions"* (or
  *"no"*, *"nothing"*) and the FO closes with *"Briefing complete."*; ask something and the FO
  answers it, then asks *"Anything else, captain?"* (three questions at most); a minute of
  silence also closes the briefing. On a departure this comes after *"any other threats?"*.
  Switch: Settings → Flight Deck → Briefings → Briefings → **Ask for questions after the
  briefing** (on). The arrival briefing still opens with *"Confirm the approach minimums."*:
  say the value, the FO reads it back, say *"confirmed"* — and if the FO has to ask again, a bare
  *"confirmed"* is enough, you never repeat the number. While the FO waits for your answer in
  any such dialogue, the other prompts (cabin questions, ground calls, small talk) wait too, and
  the listening window does not count the FO's own talking time.
- **Emergency brief and threats** (Settings → Flight Deck → Briefings → **Emergency Briefing & Threats**, off by default). With **Takeoff emergency brief** on, the
  departure briefing ends the way a line crew briefs it: the rejected-takeoff split (*below one
  hundred knots we stop for any ECAM caution or master warning, engine failure, fire, or if the
  aircraft is unsafe to fly; above one hundred knots only for engine failure, fire, or if the
  aircraft will not fly*), engine failure after V1 with the engine-out routing (the published
  engine-out SID from the Navigraph DFD when there is one, else *straight ahead, runway heading,
  to the acceleration altitude*), the acceleration and thrust-reduction altitudes (your two
  settings, 1500 ft above the airport by default, spoken as MSL when the DFD knows the
  elevation), the MSA, *in case of return, … runway …*, and **the threats of the day**: wet or
  contaminated runway and thunderstorms from the METAR, low visibility or ceiling, icing
  conditions, open tech-log items, terrain — or *No specific threats.* FLEX/TOGA and the
  V-speeds come from the FMS, else from your last Takeoff calculation. Then the FO asks *"Any
  other threats, captain?"* (**Ask for other threats**): say them in your own words and the FO
  answers *"Noted, …"* and records them with the briefing; say *"nothing else"* / *"no further
  threats"* to close; stay silent and the FO says *"No further threats noted."* and leaves the
  question on the Captain's Questions card for five minutes. Free text needs the transcription
  server. **Arrival go-around brief** adds the missed-approach altitude, the MSA and *go around,
  flaps, positive climb gear up, navigation, …* with the published legs after the minimums.
- Radio management: *"set one two one decimal nine"*, box selection, standby-then-swap only.
- SayIntentions comms hand-over (Settings → Radio & ATC → Hand-over & Check-in → **Radio Hand-over**, off by default): the SayIntentions copilot works the radios at the gate, on
  the taxi and in the cruise; the FO reads the taxi clearance and announces each hand-off.
  Close to the departure runway the FO says *"Comms are yours, Captain"* — the takeoff
  request and clearance are yours — and takes them back in the climb (*"I have the
  radios"*); on the approach they are yours again for the landing, and the copilot has them
  once you are off the runway. *"I have the radios"* / *"you have the radios"* overrides at
  any time. Every step is its own switch and every line is editable. **Departure comms gate
  (legacy)** is ignored while this is on.
- FCU: hand the FO pilot-flying (*"you have control"*, *"your aircraft"*, *"your controls"*
  or *"you have the aircraft"*) and instruct — headings, altitudes, speeds, V/S,
  managed/selected modes. Announce → 3-second cancel window ("negative") → action with
  verification. Take back control instantly with *"I have control"*, *"my aircraft"*, *"I have
  the aircraft"* or *"I have the controls"*.
- ECAM abnormals are detected and read (memory drills auto-fire); tech-log raise/rectify
  and the spoken debrief run as guided dialogues.

## Persona

Off by default — Settings → Voice & Crew → First Officer → **FO Persona**.
When enabled, the FO gets a personality:

- **Name, experience** (junior/standard/senior), **formality** (casual/standard/formal),
  **chattiness** (0–3) colour the LLM-styled speech — briefings, the debrief and flow
  advisories, each with its own toggle. Only wording and tone change; numbers and
  operational content are verified and locked, and without an LLM the deterministic texts
  speak unchanged.
- **Acknowledgement variation** picks randomly from the pools in
  `%LOCALAPPDATA%\ProsimCompanion\config\phrases.json`
  (edit the file to add your own "are you sure" / "say again" variants — hot-reloaded, and
  used by both the persona and the plain round-robin).
- Say **"quiet please"** to silence chatter for the rest of the session (checklists and
  callouts are never chatter).
- **Confidence** (nervous / steady / assured) is the fourth axis: a nervous FO double-checks
  and asks, an assured one states; steady adds nothing.

### A different First Officer each day (the roster)

Off by default — the **Roster** card on the same page. With it on
**daily**, a different FO is drawn each **sim calendar day** from
`%LOCALAPPDATA%\ProsimCompanion\config\fo-roster.json` (six are shipped; edit the file to
make your own crew — each entry has an `id`, `name`, `experience`, `formality`, `chattiness`,
`confidence`, `hoursOnType`, `base` and an optional `voice`). The draw happens when the day
starts: when you start the duty day, or, without a duty day, when the aircraft is first
powered at the gate (preflight) or the first OFP of the day is loaded. No flight plan is
necessary. The FO of the day greets you then, and does the walkaround and the first
briefings. The draw uses the sim's own date, not your PC's clock; it never repeats
yesterday's FO and survives an app restart mid-day. **One FO per duty day**: the FO drawn
for a duty day stays until you end the duty, whatever the sim's calendar
does in a turnaround (a midnight rollover between legs does not swap your First Officer);
a new plan after "end duty day" on the same sim date keeps the same FO, a new sim date draws
a new one. **Pinned** keeps the FO you pin on the card until you press Release; **Draw
again** draws now.

- While the roster is on, the drawn FO's name, experience, formality, chattiness and
  confidence replace the five persona fields above (they read "Overridden by the roster" and
  are greyed). The style switches and "quiet please" are not affected.
- A `voice` of the form `provider:id` gives that FO their own voice for every FO line —
  Kokoro ids are the ones the Voices page lists (`kokoro:af_sky`, `kokoro:bm_lewis`, …),
  ElevenLabs ids work as `elevenlabs:<voiceId>`. No voice = the configured First Officer voice.
- **Gate introduction** (on): once per draw, at the gate once the leg's plan is in, the FO says *"Morning
  captain, Sam here, I'll be your First Officer today — about 2400 hours on the type."* (the
  sim clock picks the greeting word; a nervous FO adds "Looking forward to it."). Low
  priority — anything operational talks over it.
- Say **"who's flying with me today"** (or **"who's my first officer"**) for the name, the
  experience and the hours; **"new first officer"** draws a different FO now, after the FO
  asks *"Change First Officer now, captain — are you sure?"* (yes / no, also on the
  **Captain's Questions** card).
- The FO's name is recorded on the leg: the logbook flight (and its CSV export, last column
  `foName`) and the Duty Day page's leg row.

### Small talk in the cruise

Off by default — the card **Used by: Small Talk** on Settings → Language Model (LLM). A few times per flight, in the cruise, after a stretch of silence, the
FO says something that is not about the flight:

- **Coffee offer** — *"Coffee, captain?"* It is a captain's question (yes / no by voice, or on
  the **Captain's Questions** card). Say yes and the purser calls two to four minutes later: *"Flight
  deck, cabin — coffee's on its way up to you."*
- **The view** — a town below from the built-in atlas, the sun getting low off one side (from
  the sim clock), or the cloud deck.
- **The layover** — *"Do you know Prague at all, captain?"* The FO listens once (ten seconds).
  Say nothing and that is the end of it. Say something and, with the language model on, the FO
  answers in one sentence — never more.
- **About themselves** — base and hours on type from the roster record, nothing else. Needs
  the roster on.

The persona's **chattiness** is the real count: 0 = nothing, 3 = up to three lines; **Lines
per flight** is only the ceiling. **"Quiet please"** ends it for the session. The FO never
talks below the sterile-cockpit altitude, with an ECAM abnormal or a captain's question open,
in moderate turbulence, or within three minutes of a region fact — and any callout talks over a
line. With the language model on, each line is composed in the FO's persona with every number
checked against the facts; otherwise the built-in line speaks.

### The walkaround

Off by default — the **Walkaround** card on Settings → Voice & Crew → Ground Crew. Once per departure, when the aircraft is parked with the
engines off and the ground preparation (jetway or stairs) has completed, the FO says *"I'll do
the walkaround, captain"* and is away for six to ten minutes:

- The FO does not go outside once boarding has started (any Boarding stage from Called on).
  An app restart is invisible: a walk that was in progress ends with the FO
  simply back in the seat (no report), a walk already done is never repeated, and a
  departure whose walk had not happened yet still gets it once the aircraft is ready.
- While away, the FO asks you nothing: a question from the FO (the wrong frequency, de-icing, the
  gate, the turnaround) waits and is asked after the walkaround report, if it still stands.
- While away, your questions get *"The First Officer is on the walkaround, captain."*
  **"Stop"**, **"I have controls"**, **"quiet please"** and the GSX requests still work.
- The refuel call waits for the report (the Flight Status refuel row says so). Call the
  refuel yourself and the walk is abandoned: *"Abandoning the walkaround, captain."*
- The report comes on the interphone like a ground call — the MECH lamp, INT selected or the
  grace — in the FO's own voice with the intercom timbre: *"Walkaround complete, captain.
  Aircraft looks good — tyres fine, no leaks, pitot covers off, chocks in."* Turn **Report
  on the interphone** off to hear it in the cockpit unfiltered.
- Now and then (**Finding chance**, 15 %) the FO brings something back from
  `%LOCALAPPDATA%\ProsimCompanion\config\walkaround-findings.json` — fifteen are shipped; edit
  the file for your own. A cosmetic one ends with the report. Ice on the wing leads straight
  into the de-icing question. A deferrable one ends with *"I'd like to raise it in the tech log
  — shall I?"* — say yes and the FO reads the item back (*"Logging … M E L category Charlie,
  10 day interval. Confirm?"*) before it goes in; say no and it is noted. A no-go finding
  (**Allow no-go findings**, off) is raised regardless and the FO says so — nothing is
  blocked, you decide. A raised item is in the next briefing's open-items clause.

### Scenario mode — something goes wrong, rarely

Scenario mode gives you a surprise now and then: on about one flight in ten the app switches
on one failure in ProSim at a moment you do not know. The FO notices it, works the ECAM with
you, gives a suggestion and asks for your decision — say *"continue"*, *"return"* or
*"divert"*. *"Clear all failures"* removes every active failure at any time. It is off by
default (the **Scenarios** card on Settings → Flight Deck → Abnormals & Drills), and nothing
happens until you have matched the failure names to your ProSim once. The setup, the
settings and what happens in a flight: see [chapter 22](22-scenarios.md).

## Voices

The First Officer, the purser, the company and the ground crew each have their own voice.
Voices are tried in order — Kokoro, then ElevenLabs, then Google, then the Windows voices —
so the FO always speaks, also with no network. Cabin reports arrive on the CAB channel with
the interphone chime; company messages with the ACARS beep. To connect the providers and
pick the voices, see [chapter 10](10-voices.md); for ElevenLabs — key, plan, cost — the
[ElevenLabs setup guide](06-elevenlabs.md).

### Picking voices

You pick the four voices on Settings → Voice & Crew → **Voices**: each dropdown lists
every voice from every connected provider. The providers themselves, each with its own
**Fallback voice**, are on Settings → Voice & Crew → **Voices** (the provider tabs under the voice card). Nothing is
pre-filled; until a provider is connected the FO speaks with a Windows voice. The steps, the
fallback rules and the troubleshooting table: see [chapter 10](10-voices.md).

### Ground crew

Hail the ground crew with "cockpit to ground" — or "flight deck to ground", "ground from
cockpit", "ground, cockpit" or "ground crew" — and ask for anything the ground side does:
boarding, refueling (or "fuel confirmed" / "fuel quantity confirmed"), catering, ground power ("connect ground power",
"connect the GPU", "request ground power", "connect external power"; "disconnect ground
power" / "remove the GPU" takes it away, never while EXT PWR still feeds the aircraft),
pushback or de-icing. Where GSX offers no GPU at the stand, the ProSim ground power unit is
connected instead and the crew says so; the usual "ground power connected" upcall follows.
When GSX ends a refuelling with the fuel on board more than 100 kg below the block fuel, the
crew says *"refueling stopped at 4.2 tonnes, 1.0 tonnes short"* in place of *"refueling
complete"*, and the refuelling stays open on the status board. When boarding completes with
the fuel still short and no truck on its way, the crew says so once more before the doors
close. Both wordings are on Settings → Voice & Crew → Ground Crew → Ground Crew Wording.
A request the crew cannot place gets "Say again — I can do boarding, fuel, catering, ground
power, pushback or de-icing" and one more listening window. The Voice Reference drawer
lists every phrase live.

### Cabin crew

After boarding the purser reports *"boarding complete, N on board, doors closed"* (**Boarding
complete report**, on by default). Then the purser calls the flight deck twice a flight: *"cabin secure"* a random while after the
doors close with the beacon on, and *"cabin secure for landing"* on approach. Each call
rings the interphone chime, the header shows CABIN CALLING, and the purser waits until CAB
is selected on an audio panel (or the grace runs out) before speaking; the FO acknowledges.
A third, quieter call closes the arrival: *"Cabin's empty, captain."* once GSX deboarding
completes — the moment the Flight Status card's TURNAROUND chip lights. Once per
leg, no FO acknowledgement.

**FO answers cabin calls** is two switches (Settings → Voice & Crew → Cabin Crew; both off
by default). With **FO answers cabin calls on the ground** — during pushback, engine start
and taxi-out — and/or **FO answers cabin calls in the air** — descent and approach — the FO
answers the call for you after the delay you set (4 s on the ground, 2.5 s in the air), the
report plays and the FO acknowledges it, then the FO deselects CAB
again. The answer is one write to the FO panel's CAB reception knob
(`S_ASP2_CAB_REC_LATCH`; the captain's panel when you fly from the right seat) — nothing
else on the ACP is touched. The FO never answers at the gate, in climb, cruise or after
landing, never while in the middle of a dialogue with you, and never over your own CAB
selection: select CAB during the delay and the call is yours.

### The purser's cruise query

**Purser cruise query** (Settings → Voice & Crew → Cabin Crew, off by default) has
the purser call the flight deck once per flight: about ten minutes into the cruise (your
setting, give or take thirty percent), the chime rings, the purser waits for CAB as for every
report, and asks *"Flight deck, cabin. Any update on arrival time or turbulence for the
service?"* — then listens for your answer for twenty seconds (the reply window setting).
Answer in your own words: a time (*"about forty minutes"*, *"on time"*, *"ten minutes
late"*) gets *"Copied, thank you. We'll plan the service around that."*; a word about the
ride (*"smooth"*, *"light chop"*, *"expect some bumps"*) gets *"Copied, thank you. We'll let
the cabin know about the ride."*; anything else *"Copied, thank you."*; silence *"No
worries, we'll check back later."* All five lines are editable under Cabin Wording. The
reply is only ever acknowledged — it is never read as a command and never reaches the
aircraft. A free answer needs the LAN speech server; the offline Windows engine listens for
a short list of likely replies instead. The call waits while another dialogue has the
microphone (a hail, the tech log), a running spoken checklist holds
and resumes around the window, and if the descent begins first there is no call that flight.
The VOICE drawer's Cabin tab shows the replies it understands.

**Accept a late answer to the cabin** (the same card, off by default): for two minutes after
the reply window closed in silence, an answer about the arrival time or the ride (*"on time,
smooth ahead"*) is still your answer to the purser and gets the usual acknowledgement. Off: a
late answer is an ordinary sentence to the FO.

### Movement messages and delay codes

**Movement messages** (Settings → Before Flight → Duty Day & Company, off by default)
has the company receive the airline's MVT telex twice a flight: at take-off, with your
off-blocks and airborne times and the estimated arrival (*AD 1022/1035 EA 1240 LIRF*), and on
blocks, with the landing and on-blocks times (*AA 1203/1210*). The messages arrive in the
MCDU RCVD MSGS list like the loadsheets do, in their own slots, with no ACCEPT prompt. The
flight number, registration and airports come from your OFP; the times are the sim clock's.
Tick **Read the movement message aloud** and the FO confirms each one in a line
(*"Company copies, movement message sent — airborne."*).

**Delay codes** (same card, off by default) adds the airline's question. When you leave the
gate later than the schedule plus the **On-time tolerance** (15 minutes unless you change
it), the FO asks *"We're 22 minutes late off blocks — delay code?"*. Answer with the number
(*"delay code one five"*, *"fifteen"*) or the reason (*"delay boarding"*, *"late
passengers"*, *"de-icing"*); the FO reads it back and notes it. *"Your call"* leaves the
question standing; no answer in five minutes files **99, other**. The Captain's Questions
card on the Ground Services page offers the same list as buttons. The code is added to the
movement message as *DL 15/0022*, to the debrief and to the Logbook's Delay column. The list
is `%LOCALAPPDATA%\ProsimCompanion\config\delay-codes.json` — add your airline's codes
and the words you say for them; your edits survive updates.

### Turbulence and the captain's PA

**Detect turbulence** (Settings → Voice & Crew → Cabin Crew → Turbulence, off by
default) watches the aircraft's vertical acceleration and judges the ride: none, light,
moderate or severe. A chip in the Flight Status hero shows the level while it is rough. The
raw value's unit is not documented by ProSim, so the app learns it while you are parked: the
reading at rest is about 1 for g, 9.8 for m/s², 32 for ft/s². If the chip is clearly wrong
(rough in smooth air, or never rough), set **Acceleration unit** by hand — the list also has
**G without gravity (about 0 at rest)**; the three thresholds sit under Advanced and are in g.

Two cabin reactions, each its own switch and off by default:

- **Seat-belt advice** — at light turbulence or worse with the sign not ON, the FO asks
  *"Seat belt signs, captain?"* once per episode. The switch stays yours.
  Answer *"Not yet"* (or *"Negative, not yet"*) and the FO says *"Copied."* When the sign is ON,
  you can say *"Seat belts on"* (or *"Seat belt signs on"*) and the FO answers *"Seat belts on."*
- **Purser call in turbulence** — at moderate the purser calls (chime, CAB as for every
  report): *"It's getting bumpy back here — should we secure the cabin?"*. The FO relays it as
  a question; answer *"yes"* / *"secure the cabin"* and the crew is seated — the cabin reports
  *"secured"* 30 to 90 seconds later — or *"carry on"* / *"no"* and the service continues.
  Silence for five minutes counts as no. At severe the crew seats itself and tells you.
  Two minutes after the ride settles the purser reports *"the cabin's back to normal"*.

**"Captain, your PA" prompts** (Settings → Voice & Crew → Cabin Crew → **Captain's PA**, off
by default) remind you of your own announcements:
ten minutes after take-off (setting), at the top-of-descent notice, and when you switch the
seat-belt sign on in cruise turbulence. Each time the FO says *"Captain, your PA"* and a
**Captain's PA** card appears in the Flight Status hero with a short airline-style script —
flight number, destination, flight time, cruise level, destination weather, ETA — for you to
read over the cabin PA. A fact the app does not have is left out. **Dismiss** hides the card;
the **PA script** button brings it back. Nothing reads the script aloud: the captain is a human.

**Purser PAs audible** (the same **Captain's PA** card, off by default) lets you hear the
purser's own announcements from the cabin, in the purser voice through the cabin filter:
*"Cabin crew, arm doors and cross-check"* when the beacon comes on, *"Cabin crew, prepare the
cabin for landing"* passing 10,000 feet in the descent, *"Cabin crew, doors to manual and
cross-check"* with the engines off on stand. The five turbulence lines and the three purser
PAs are editable under Cabin Wording.

### Rejected takeoff and engine failure after V1

**Rejected takeoff** (Settings → Flight Deck → Abnormals & Drills, off by default) gives
the FO the two most-trained takeoff events. On the roll, say *"stop"* or *"reject"* — the FO
hears that word before anything else — or pull both thrust levers to idle above 40 knots. Below
100 knots the FO goes straight to the calls; above it the FO first reads *"Stop!"* back. Then the
calls a pilot monitoring makes: *"reverse green"* when the reversers are out, *"decel"* once the
speed is coming down, *"seventy knots"*, and *"aircraft stopped — park brake"* when you stop. A
moment later, or as soon as the park brake is set, the FO offers the reason: *"ECAM — ENG 1 FIRE.
Your call, captain."* if a failure is open, or *"no ECAM — your assessment, captain"*. The
*"attention, crew at stations"* PA is yours, not the FO's. Say *"stop"* after lift-off and the FO
answers *"we're flying, captain"*. Nothing is reset: GSX and the departure carry on, you can taxi
back and go again on the same turnaround, and the Logbook counts the rejected takeoffs on that
flight.

**Engine failure after V1** (same card, off by default; needs failure detection on) adds the
memory drill. When one engine's N2 collapses while the other stays at takeoff thrust, after V1 and
below 400 feet, the FO calls *"engine failure"*, then *"rudder"*, *"rotate"* at VR, *"V2"*,
*"positive climb — gear up"*, and at 400 feet *"ECAM actions"* — which starts the ENG 1 or ENG 2
FAIL procedure line by line, as any cruise engine failure would. Each item waits for its cue in
the flight data and moves on after 25 seconds if the cue never comes. Rehearse the items on the
ground with *"engine failure after V1"*. The drill is a JSON file like the others
(`drill-engine-failure-after-v1.json`).

### The FO's own side: altimeter, ND and the cross-check

Three switches under Settings → Flight Deck → MCDU & FO Duties → **FO-side duties**, all off by
default. They let the FO do what a pilot monitoring does on their own side — and nothing on
yours.

One line needs no switch: load the next leg's OFP at a turnaround while the FMS
still holds the plan you just flew, and the FO says once *"Captain, the FMS still holds the
previous flight plan."* Clear the FMS first (the IOS **Reset FMS**, or ProSim's *Reset FMS
after landing or failure* option) or program the new route before the plan lands, and nothing
is said.

- **Baro follow** — the FO follows your altimeter. Set STD on your side in the climb and a
  moment later the FO says *"Standard."*, waits three seconds for a *"negative"*, pushes STD on
  its own side and confirms *"Standard set."*. Pull QNH in the descent and the FO says your QNH,
  waits, sets it on its side and confirms. Change your QNH after an ATIS update and the FO copies
  it the same way. The FO never goes first: if the two sides already differed before you touched
  anything, it leaves them. You can also say *"QNH one zero one three"* or *"your side
  standard"*; the bare *"set standard"* and *"set QNH"* are separate commands in your
  `commands.json`. If the FO's
  altimeter is set to inches the FO says so and touches nothing. *"Unable — your altimeter"*
  means the value did not read back twice; the FO then leaves the altimeter alone for the rest
  of the flight.
- **EFIS commands** — *"your range forty"*, *"range eighty on your side"*, *"ND to arc"*,
  *"your ND rose nav"*, *"plan on your side"*. Say *"your"*, *"your side"* or *"ND"* in the
  phrase; a bare *"range forty"* is yours, not the FO's. The FO sets its own ND and reads the
  knob back; *"Unable — your ND"* if it did not take.
- **ADIRS / FMGC cross-check** — say *"cross-check"* (or *"FMGC cross-check"*, *"ADIRS
  check"*), and the FO also does it once by itself when the FMGC init is in at the gate. It
  reads: *"ADIRS one, two and three aligned. INIT page: Heathrow to Rome Fiumicino. Cost index
  per the plan three five. Cruise flight level three seven zero. PERF: V one
  one four two, V R one four five, V two one four niner, flex five five. Cross-check complete."*
  A difference is named: *"The plan says … "*, *"The plan has flight level …"*, *"V one one four
  two — the computed figure is one four five."* Airports are said by name, as everywhere; an
  airport without a known name is spelled. Cost index has no dataref, so it is read from the
  plan, not checked. Nothing is pressed on the MCDU.

With the pilot seat set to right (Settings → Voice & Crew → First Officer), the FO's side is the
left one and all of this applies there.

### Check the box

Say *"check the box"* (or *"box check"*, *"check the MCDU"*) and the FO opens every page of
its own MCDU in the **D-I-F-S-R-I-P-P** order, compares what is entered with your flight
plan, the loadsheet and the computed takeoff figures, and reports the differences. Then it
offers to enter what it knows, one question at a time; answer *yes* or *no*. The check works
as soon as the MCDU voice features are on (Settings → Flight Deck → MCDU & FO Duties, **Enabled**, on by
default); corrections that need MCDU keys also need **Allow actuation**, which is off by
default. The pages, the report, the **MCDU CHECK** card and the corrections: see
[chapter 19](19-mcdu-box-check.md).

### Step-climb advice and the FDP warning

**Step-climb advice** (Settings → Flight Deck → Flow Monitor → In-flight
monitoring, off by default) reads the planned steps off your SimBrief navlog — every fix where
the planned altitude goes up after the top of climb. In the cruise, when the next step fix is
within the lead distance (20 nautical miles unless you change it) and you are still below the
planned level, the FO says once *"Planned step to flight level three seven zero at TOPLA,
captain."* With SayIntentions on, the FO adds *"say request climb when you want it"*, and
*"request climb"* asks ATC for the planned level. Ask *"when is our next step?"* at any time for
the level, the fix and the distance. The FO only advises; the climb is yours and ATC's.

**FDP warning** (Settings → Before Flight → Duty Day & Company → Company Day, off by default)
estimates your flight duty period in day mode. The report time is the one in your rotation file,
or the day's first session start minus the report lead (60 minutes unless you change it). The
maximum is the EASA ORO.FTL.205 basic table for the report hour and the number of sectors
including the next one. The Duty Day page shows *FDP h:mm of h:mm max* with the margin for the
next sector, and turns red when the next sector's scheduled on-blocks would run past the maximum;
at the turnaround the FO then adds one line: *"Flight duty check: the next sector would run to
19:01 zulu — past the 13 hours maximum for a 06:00 report with 2 sectors. Acclimatisation and
extensions are not counted."* It is advisory only: report times are taken in UTC and
acclimatisation, extensions, split duty and rest rules are not modelled. The table is
`%LOCALAPPDATA%\ProsimCompanion\config\ftl-easa.json` — edit it for your operator's scheme.

---

**Next:** [Voices](10-voices.md) · **See also:** [Speech recognition server](16-speech-recognition-server.md), [Language model](15-language-model.md) · [Manual contents](README.md)
