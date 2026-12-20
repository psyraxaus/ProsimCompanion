namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// SayIntentions AI ATC integration: voice ATC requests spoken via the sayAs API on COM1, a
/// departure-comms gate that takes the SI copilot's comms back near the runway so the user
/// controls departure timing, and optional frequency auto-tune from getWX comms data.
/// Disabled by default — everything requires SayIntentions running with an active flight.
/// </summary>
public sealed class SayIntentionsOptions : IOptionSection
{
    public static string SectionName => "sayIntentions";

    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.use")]
    public bool Enabled { get; set; }

    /// <summary>"auto" reads the api key from flight.json; "manual" uses <see cref="ManualApiKey"/>.</summary>
    [OptionField(FieldKind.Select, "speechSettings.common.apiKey", Hint = "speechSettings.sayIntentions.apiKeySourceHint", Choices = "apiKeySource", DependsOn = "Enabled", Normalize = FieldNormalization.TrimLower)]
    public string ApiKeySource { get; set; } = "auto";

    [OptionField(FieldKind.Text, "speechSettings.sayIntentions.manualKey", Password = true, DependsOn = "Enabled; ApiKeySource=manual", Normalize = FieldNormalization.Trim)]
    public string ManualApiKey { get; set; } = "";

    /// <summary>Auto-tune the matched station frequency before transmitting a request.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.autoTune", DependsOn = "Enabled")]
    public bool AutoTuneFrequency { get; set; }

    /// <summary>Legacy departure gate (Prosim2FO semantics): take comms back from the SI copilot
    /// when flight.json's <c>distance_to_runway</c> falls under <see cref="DepartureGateDistanceNm"/>.
    /// Ignored while <see cref="CommsHandover"/> is on — that flow uses the app's own runway
    /// geometry and the flight phase instead (issue #171: <c>distance_to_runway</c> was absent
    /// on both 2026-10-10 departures and the legacy gate never tripped).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.departureGate", DependsOn = "Enabled; !CommsHandover.Enabled")]
    public bool DepartureGatingEnabled { get; set; } = true;

    /// <summary>Distance to the runway (nm) at which the legacy departure gate trips.</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.gateDistance", Suffix = "nm", Step = "0.1", Min = "0", DependsOn = "Enabled; DepartureGatingEnabled; !CommsHandover.Enabled")]
    public double DepartureGateDistanceNm { get; set; } = 0.3;

    /// <summary>Comms hand-over by flight phase (issue #171).</summary>
    public CommsHandoverOptions CommsHandover { get; set; } = new();

    /// <summary>The FO works the radios instead of the SayIntentions copilot (owner request
    /// 2026-10-25): read-backs, hand-off tuning and check-ins in the FO's own voice.</summary>
    public FoRadiosOptions FoRadios { get; set; } = new();

    /// <summary>"icao", "faa" or "uk": the request template ("uk" uses the ICAO one) and how
    /// the FO says numbers on the radio (owner decision 2026-11-14 — see
    /// <see cref="Speech.RadioPhraseology"/>). Cockpit talk is the same in every style.</summary>
    [OptionField(FieldKind.Select, "speechSettings.sayIntentions.phraseology", Hint = "speechSettings.sayIntentions.phraseology.hint", Choices = "phraseology", DependsOn = "Enabled", Normalize = FieldNormalization.TrimLower)]
    public string Phraseology { get; set; } = "icao";

    /// <summary>The FO speaks the exact transmission text locally (in the FO voice) before it
    /// goes to sayAs — the audible half of the positive-feedback fix (issue #52; the silent
    /// pushback-clearance defect). Turn OFF if SayIntentions itself voices sayAs audibly on
    /// this setup (live-verify) — otherwise the call is heard twice. The FO's short "Roger —
    /// calling …" acknowledgement is not optional; it is the defect fix itself.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.foSpeaks", DependsOn = "Enabled")]
    public bool FoSpeaksTransmission { get; set; } = true;

    /// <summary>Cockpit speech waits while ATC transmits on COM1 (2026-12-19; flight of
    /// 2026-12-18: the First Officer spoke checklist and crew lines, and read back a push
    /// clearance, over the controller). On: lines that are not safety callouts are deferred
    /// while <c>L:SIAI_COM1_RECEIVING</c> or <c>L:SIAI_RADIO_PTT</c> reads 1 (20 s at most),
    /// and a read-back waits up to 3 s for ATC's audio to start after its text arrives. With
    /// no readable L:var the length of ATC's text is the wait. Off by default.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.waitForAtc", DependsOn = "Enabled")]
    public bool WaitForAtcBeforeSpeaking { get; set; }

    /// <summary>With <see cref="WaitForAtcBeforeSpeaking"/> on: a reply to the pilot (a
    /// checklist response, "Checked", "Disregarded", an answer) waits for ATC only when ATC
    /// talks to this aircraft, 3 s at most (rc.21, DA; flight of 2026-12-19: 30 of 33 waits
    /// were for other traffic, a checklist response waited 10.2 s). The First Officer's own
    /// lines wait as before. Off by default.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.repliesSkipTraffic", DependsOn = "Enabled; WaitForAtcBeforeSpeaking")]
    public bool RepliesDoNotWaitForOtherTraffic { get; set; }

    /// <summary>With <see cref="RepliesDoNotWaitForOtherTraffic"/> on: a reply does not start
    /// in the first seconds of a transmission that is not known to be for this aircraft (it
    /// can be a call from ATC whose text has not arrived yet). 0 = a reply never waits for
    /// other traffic. A call from ATC that is longer than this and was not asked for is
    /// talked over.</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.trafficShortWait", Suffix = "s", Step = "0.1", Min = "0", Max = "5", DependsOn = "Enabled; WaitForAtcBeforeSpeaking; RepliesDoNotWaitForOtherTraffic")]
    public double OtherTrafficShortWaitSeconds { get; set; } = 1.5;

    /// <summary>No spoken line waits for ATC while the pilot cannot hear VHF1 (rc.21, DB):
    /// the speech queue's wait rule, the wait of the First Officer's advisory lines and the
    /// cabin chime. "Cannot hear" is read from <see cref="AtcAudibleSource"/>, never
    /// guessed: with no reading every line waits as before. The First Officer's own radio
    /// calls still wait for a clear frequency. Off by default.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.notAudibleNoWait", DependsOn = "Enabled")]
    public bool DoNotWaitWhenAtcNotAudible { get; set; }

    /// <summary>Where "can the pilot hear VHF1?" is read: <c>acp</c> (the VHF1 receive latch
    /// and volume of the pilot's Audio Control Panel in ProSim, seat from
    /// <c>speech.pilotSeat</c>), <c>voicemeeter</c> (the mute of the strip or bus that the
    /// Audio Control mapping binds to VHF1 of that panel, with the VoiceMeeter backend in
    /// use) or <c>both</c> (one that says "not audible" is enough).</summary>
    [OptionField(FieldKind.Select, "speechSettings.sayIntentions.audibleSource", Choices = "atcAudibleSource", DependsOn = "Enabled; DoNotWaitWhenAtcNotAudible", Normalize = FieldNormalization.TrimLower)]
    public string AtcAudibleSource { get; set; } = "acp";

    // ---- Wrong-frequency report ----

    /// <summary>The FO says once when COM1 has stayed off the frequency SayIntentions ATC
    /// last assigned (its "Contact … on …" instruction). SayIntentions itself never objects —
    /// it lets you check in with whichever station you tuned (live capture 2026-10-05).
    /// At the gate any station of the local airport counts as correct (2026-11-16: the report
    /// was quiet there and the pilot sat on a wrong frequency unnoticed). Quiet whenever the
    /// assignment, COM1 or — at the gate — the station list cannot be read.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.wrongFreq", DependsOn = "Enabled")]
    public bool FrequencyMonitorEnabled { get; set; } = true;

    /// <summary>How long COM1 may stay on another frequency before the report — long enough
    /// for a normal hand-off and for dialling through channels. Floor 10 s.</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.waitBefore", Suffix = "s", Min = "10", DependsOn = "Enabled; FrequencyMonitorEnabled")]
    public int FrequencyMonitorWaitSeconds { get; set; } = 60;

    /// <summary>The report is a question with an offer — "… Shall I tune it?" — instead of a
    /// statement (owner request 2026-11-16). Yes tunes COM1 through the ProSim datarefs
    /// (standby, verify, swap); no, or no answer within a minute, leaves the radio alone. Also
    /// asked at once when the ATC push-to-talk is pressed on a wrong frequency. Off = the old
    /// statement. Works with the FO on the radios too (owner's rig 2026-11-16); a hand-off the
    /// FO is tuning itself is never asked about.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.offerToTune", DependsOn = "Enabled; FrequencyMonitorEnabled")]
    public bool OfferToTune { get; set; } = true;

    // ---- Arrival gate from ATC ----

    /// <summary>Take the gate SayIntentions ATC assigns (flight.json <c>assigned_gate</c>) as
    /// the GSX arrival gate (2026-10-08). Only a gate that differs from the departure stand
    /// and appears from the climb onward counts; a gate you queued yourself always wins; past
    /// the cruise entry the gate goes to GSX at once. Off by default — SayIntentions' gate
    /// pick may not exist in the loaded scenery, and GSX's own menu is then left for you.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.arrivalGate", DependsOn = "Enabled")]
    public bool ArrivalGateFromAtc { get; set; }

    /// <summary>Which ProSim push-to-talk switch keys SayIntentions (2026-10-10, the sidestick
    /// PTT on the second PC bound to a ProSim dataref): <c>none</c> (default),
    /// <c>captainSidestick</c>, <c>foSidestick</c>, <c>captainHandMic</c>, <c>foHandMic</c>,
    /// <c>observerHandMic</c>. Each edge writes <see cref="PttLvar"/> (1 pushed, 0 released)
    /// through SimConnect — the SayIntentions client's "Map PTT inside the sim with an LVAR".
    /// No joystick polling involved.</summary>
    [OptionField(FieldKind.Select, "speechSettings.sayIntentions.ptt", Choices = "pttSwitch", DependsOn = "Enabled")]
    public string PttSource { get; set; } = "none";

    /// <summary>The SayIntentions control LVAR to key: <c>L:SIAI_CONTROL_PTT_COM</c> (the
    /// selected radio), <c>…_COM1</c> / <c>…_COM2</c> (forced), <c>…_INTERCOM1..3</c>,
    /// <c>…_GROUP</c> — the names the client lists under Controls.</summary>
    [OptionField(FieldKind.Select, "speechSettings.sayIntentions.pttControl", Choices = "siPttLvar", DependsOn = "Enabled; !PttSource=none")]
    public string PttLvar { get; set; } = "L:SIAI_CONTROL_PTT_COM";

    // ---- Batch weather (ATIS/METAR/TAF) + CPDLC station ----
    // These need only the API key, NOT an active flight — a parked cockpit can still pull
    // weather while SayIntentions itself is between flights.

    /// <summary>Fetch ATIS/METAR/TAF + the CPDLC logon for the OFP airports (web Weather page,
    /// composite weather-provider backfill).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.common.enabled", DependsOn = "Enabled")]
    public bool WeatherEnabled { get; set; } = true;

    /// <summary>Cache TTL — entries younger than this are served without touching the API.</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.weather.cacheTtl", Suffix = "min", Min = "1", DependsOn = "Enabled; WeatherEnabled", Advanced = true)]
    public int WeatherCacheMinutes { get; set; } = 10;

    /// <summary>Forced-refresh debounce — protects the API from button-spam and concurrent
    /// browser clients (predecessor-proven policy).</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.weather.debounce", Suffix = "s", Min = "0", DependsOn = "Enabled; WeatherEnabled", Advanced = true)]
    public int WeatherRefreshDebounceSeconds { get; set; } = 30;
}

/// <summary>
/// Who works the radios in each phase (issue #171, 2026-10-11; master off by default). The
/// SayIntentions copilot (<c>L:SIAI_COPILOT</c> = 1 through the setVar API) owns comms at the
/// gate, on the taxi out and from the climb to the descent; the captain takes them at the
/// holding point (takeoff clearance and the first departure hand-off are the captain's), and
/// again on the approach for the landing clearance; the copilot regains them at the climb and
/// on the taxi in. Every step is its own switch; every hand-over is one FO line and a
/// <c>sayintentions.comms</c> event, never more than one per phase edge. Replaces the legacy
/// <see cref="SayIntentionsOptions.DepartureGatingEnabled"/> gate, which depended on
/// flight.json's <c>distance_to_runway</c> — absent on both 2026-10-10 departures.
/// </summary>
public sealed class CommsHandoverOptions
{
    /// <summary>Master switch. Off = the legacy departure gate (if on) is the only automation.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.enabled", DependsOn = "../Enabled")]
    public bool Enabled { get; set; }

    /// <summary>(a) A new SayIntentions flight on the ground: the copilot owns clearance,
    /// push and start.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.gate", DependsOn = "../Enabled; Enabled")]
    public bool GateToCopilot { get; set; } = true;

    /// <summary>(b) While the copilot owns comms, the FO reads ATC's taxi clearance out to the
    /// captain and announces each "Contact … on …" hand-off (from getCommsHistory, polled
    /// every 20 s — a line may lag the exchange by that much).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.handoffs", DependsOn = "../Enabled; Enabled")]
    public bool AnnounceHandoffs { get; set; } = true;

    /// <summary>(b) The FO reads ATC's taxi instruction out (the English text, capped).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.taxi", DependsOn = "../Enabled; Enabled")]
    public bool ReadTaxiClearance { get; set; } = true;

    /// <summary>(c) Holding point: in TaxiOut within <see cref="HoldingPointDistanceNm"/> of the
    /// departure runway's threshold the captain takes comms (<c>SIAI_COPILOT</c> = 0).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.holding", DependsOn = "../Enabled; Enabled")]
    public bool HoldingPointToCaptain { get; set; } = true;

    /// <summary>(c) Distance to the departure runway threshold that counts as the holding
    /// point. The threshold comes from the gateway runway list or the DFD; the runway from the
    /// FMS (briefing procedure source), else flight.json.</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.handover.holdingDistance", Suffix = "nm", Step = "0.05", Min = "0.05", Max = "2", DependsOn = "../Enabled; Enabled; HoldingPointToCaptain")]
    public double HoldingPointDistanceNm { get; set; } = 0.3;

    /// <summary>(c) Tune Tower on COM1 when the captain takes comms at the holding point and a
    /// Tower frequency is known (ATC's last "Contact Tower on …", else the airport's comms
    /// list). Through the SayIntentions setFreq API, never a cockpit switch.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.tuneTower", DependsOn = "../Enabled; Enabled; HoldingPointToCaptain")]
    public bool TuneTowerAtHoldingPoint { get; set; } = true;

    /// <summary>(d) Climb phase edge: the copilot regains comms after the takeoff clearance and
    /// the first departure hand-off.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.climb", DependsOn = "../Enabled; Enabled")]
    public bool ClimbToCopilot { get; set; } = true;

    /// <summary>(f) Approach phase edge (or the first Tower hand-off heard in the descent): the
    /// captain takes comms for the landing clearance.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.approach", DependsOn = "../Enabled; Enabled")]
    public bool ApproachToCaptain { get; set; } = true;

    /// <summary>(g) TaxiIn phase edge after the rollout: the copilot regains comms.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.taxiIn", DependsOn = "../Enabled; Enabled")]
    public bool TaxiInToCopilot { get; set; } = true;

    /// <summary>Voice override: "I have the radios" (captain takes) / "you have the radios"
    /// (copilot takes) flips the owner at any time.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.handover.voiceOverride", DependsOn = "../Enabled; Enabled")]
    public bool VoiceOverride { get; set; } = true;

    /// <summary>The FO's line when the captain takes comms at the holding point.</summary>
    [OptionField(FieldKind.Text, "speechSettings.sayIntentions.handover.holdingLine", DependsOn = "../Enabled; Enabled")]
    public string HoldingPointLine { get; set; } = "Comms are yours, Captain — call the takeoff request when ready.";

    /// <summary>The FO's line when the captain takes comms for the landing.</summary>
    [OptionField(FieldKind.Text, "speechSettings.sayIntentions.handover.approachLine", DependsOn = "../Enabled; Enabled")]
    public string ApproachLine { get; set; } = "Comms are yours for the landing, Captain.";

    /// <summary>The FO's line whenever the copilot takes the radios.</summary>
    [OptionField(FieldKind.Text, "speechSettings.sayIntentions.handover.copilotLine", DependsOn = "../Enabled; Enabled")]
    public string CopilotLine { get; set; } = "I have the radios.";

    /// <summary>The FO's line when the captain takes the radios by voice.</summary>
    [OptionField(FieldKind.Text, "speechSettings.sayIntentions.handover.captainLine", DependsOn = "../Enabled; Enabled")]
    public string CaptainLine { get; set; } = "Your radios.";
}

/// <summary>
/// The FO works the radios (owner request 2026-10-25): with the SayIntentions copilot switched
/// off (<c>SIAI_COPILOT</c> = 0) the FO reads every ATC instruction back through sayAs, in
/// its own voice, tunes COM1 on a hand-off and checks in on the new frequency with the SID /
/// STAR — the copilot's own pattern from the 2026-10-25 transcript. While this is on, the comms
/// hand-over by flight phase and the legacy departure gate are inert; "I have the radios" /
/// "you have the radios" still flip who answers. Off by default — unverified live.
/// </summary>
public sealed class FoRadiosOptions
{
    /// <summary>Master switch.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.foRadios.enabled", DependsOn = "../Enabled")]
    public bool Enabled { get; set; }

    /// <summary>Comms-history poll while the FO works the radios. A new ATC line is in the
    /// history 1–4 s after ATC speaks (measured 2026-10-25); the copilot answered in 3 s.</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.foRadios.poll", Suffix = "s", Min = "3", Max = "20", Step = "1", DependsOn = "../Enabled; Enabled", Advanced = true)]
    public int PollSeconds { get; set; } = 4;

    /// <summary>Tune COM1 (standby then swap, ProSim datarefs) on ATC's "contact … on …".</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.foRadios.tune", DependsOn = "../Enabled; Enabled")]
    public bool TuneOnHandoff { get; set; } = true;

    /// <summary>Call the new station after a hand-off ("Good evening, Testair 972, climbing
    /// through FL180 for FL210 on KEMA5C").</summary>
    [OptionField(FieldKind.Bool, "speechSettings.sayIntentions.foRadios.checkIn", DependsOn = "../Enabled; Enabled")]
    public bool CheckIn { get; set; } = true;

    /// <summary>Seconds between the hand-off read-back and the check-in — the frequency change
    /// and a breath (4 since 2026-11-01: SayIntentions answered a check-in within a second, 8 was dead air).</summary>
    [OptionField(FieldKind.Number, "speechSettings.sayIntentions.foRadios.checkInDelay", Suffix = "s", Min = "3", Max = "30", Step = "1", DependsOn = "../Enabled; Enabled; CheckIn", Advanced = true)]
    public int CheckInDelaySeconds { get; set; } = 4;
}
