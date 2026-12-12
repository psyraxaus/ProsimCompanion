namespace ProsimCompanion.Core.Configuration;

/// <summary>Where briefing procedure identifiers (runway/SID/STAR/approach) are resolved from
/// (Prosim2FO semantics).</summary>
public enum ProcedureSourceMode
{
    /// <summary>Per-field walk: FMS (flightPlanXml, then configured datarefs) → SayIntentions
    /// flight.json → the manual entries.</summary>
    Auto,

    /// <summary>Use only the manual entries.</summary>
    Manual,

    /// <summary>Use only SayIntentions flight.json.</summary>
    FlightJson,
}

/// <summary>Wake-on-LAN for the self-hosted LLM box (Prosim2FO parity). The app can only
/// SEND the magic packet — WoL must already be enabled in the target's BIOS/UEFI and NIC
/// driver (one-time manual setup), and the target needs wired Ethernet on this subnet
/// (directed broadcasts don't cross routers; WoL over WiFi is unreliable).</summary>
public sealed class WakeOnLanOptions
{
    /// <summary>Send a magic packet at startup to power on the host.</summary>
    public bool Enabled { get; set; }

    /// <summary>Target NIC MAC address; ':' or '-' separators (or none).</summary>
    public string MacAddress { get; set; } = "";

    /// <summary>"255.255.255.255" or the subnet broadcast, e.g. "192.168.1.255".</summary>
    public string BroadcastAddress { get; set; } = "255.255.255.255";

    /// <summary>UDP port for the magic packet (conventionally 9, the discard port).</summary>
    public int Port { get; set; } = 9;
}

/// <summary>Optional ProSim FMS dataref names for the per-field FMS procedure tier — blank
/// means that field is unavailable from a dedicated dataref (the flightPlanXml parse still
/// applies). Kept configurable because these names vary across ProSim builds.</summary>
public sealed class BriefingFmsDatarefs
{
    public string OriginIcao { get; set; } = "";
    public string DestinationIcao { get; set; } = "";
    public string DepartureRunway { get; set; } = "";
    public string Sid { get; set; } = "";
    public string ArrivalRunway { get; set; } = "";
    public string Star { get; set; } = "";
    public string Approach { get; set; } = "";
}

/// <summary>
/// Voice briefing settings (departure/arrival composition from Navigraph DFD + weather, with
/// optional LLM styling behind the number verifier). Every source is optional — missing DFD,
/// FMS plan, weather, or LLM each just thin out the briefing; the deterministic template is
/// always the floor.
/// </summary>
public sealed class BriefingOptions : IOptionSection
{
    public static string SectionName => "briefing";

    /// <summary>Path to the user-supplied Navigraph DFD SQLite database; empty disables
    /// nav-data facts (never redistributed).</summary>
    [OptionField(FieldKind.Text, "setup.navData.dfd", TextKind = TextFieldKind.FileOrFolderPath, BrowseStartIn = "ProSimNavdata", BrowseFilter = "Navigation database (*.s3db)|*.s3db|All files (*.*)|*.*", Normalize = FieldNormalization.Path)]
    public string DfdPath { get; set; } = "";

    /// <summary>How procedure identifiers are resolved (Auto = FMS → flight.json → manual,
    /// with per-field provenance logging).</summary>
    [OptionField(FieldKind.Select, "speechSettings.briefing.source", Choices = "procedureSource")]
    public ProcedureSourceMode ProcedureSource { get; set; } = ProcedureSourceMode.Auto;

    /// <summary>Per-field FMS dataref names for the FMS tier (all optional).</summary>
    public BriefingFmsDatarefs FmsDatarefs { get; set; } = new();

    /// <summary>Manual procedure overrides used when the FMS plan doesn't resolve a field.</summary>
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.depAirport", TextKind = TextFieldKind.Icao, Normalize = FieldNormalization.TrimUpper)]
    public string DepartureAirport { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.depRunway", TextKind = TextFieldKind.Runway, Normalize = FieldNormalization.TrimUpper)]
    public string DepartureRunway { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.sid", Normalize = FieldNormalization.TrimUpper)]
    public string DepartureSid { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.arrAirport", TextKind = TextFieldKind.Icao, Normalize = FieldNormalization.TrimUpper)]
    public string ArrivalAirport { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.arrRunway", TextKind = TextFieldKind.Runway, Normalize = FieldNormalization.TrimUpper)]
    public string ArrivalRunway { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.star", Normalize = FieldNormalization.TrimUpper)]
    public string ArrivalStar { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.briefing.manual.approach", Normalize = FieldNormalization.TrimUpper)]
    public string ArrivalApproach { get; set; } = "";

    // ---- Missed-approach re-brief (Prosim2FO parity; safety content, never persona-styled) ----

    /// <summary>Speak the published missed-approach legs automatically after a go-around.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.missed.enabled", Label = "speechSettings.common.enabled")]
    public bool MissedApproachRebriefEnabled { get; set; } = true;

    /// <summary>Seconds after the go-around before the re-brief may speak (workload guard);
    /// it additionally waits for gear-up.</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.missed.delay", Suffix = "s", Min = "0", DependsOn = "MissedApproachRebriefEnabled", Advanced = true)]
    public int MissedApproachDelaySeconds { get; set; } = 15;

    /// <summary>Hard backstop: speak at this many seconds even if gear-up is never seen.</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.missed.hardCeiling", Suffix = "s", Min = "0", DependsOn = "MissedApproachRebriefEnabled", Advanced = true)]
    public int MissedApproachHardCeilingSeconds { get; set; } = 30;

    // ---- Takeoff emergency brief, go-around brief and threats (issue #180, 2026-10-24) ----

    /// <summary>Speak the emergency half of the takeoff briefing after the standard clauses:
    /// the rejected-takeoff split, engine failure after V1 with the engine-out routing, the
    /// acceleration and thrust-reduction altitudes, the MSA, the return intention and the
    /// composed threats of the day. Off keeps the pre-#180 departure template byte-identical.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.emergency.takeoff")]
    public bool TakeoffEmergencyBrief { get; set; }

    /// <summary>Add the missed-approach altitude, the MSA and the go-around split to the
    /// arrival briefing. Off keeps the pre-#180 arrival template byte-identical.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.emergency.arrival")]
    public bool ArrivalGoAroundBrief { get; set; }

    /// <summary>After the emergency section the FO asks "any other threats, captain?" — a
    /// captain's question whose free-text answer is recorded with the briefing. Needs the
    /// LAN transcription engine for free text; the closed-grammar engine times out to "no
    /// further threats".</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.emergency.askForThreats", DependsOn = "TakeoffEmergencyBrief")]
    public bool AskForThreats { get; set; } = true;

    /// <summary>After every briefing (and after the threats question on a departure) the FO
    /// asks "Any questions, captain?" — "no questions" closes with "Briefing complete.", a
    /// question is answered and the FO asks "Anything else, captain?", silence closes the
    /// same way (owner request 2026-11-01, issue #201). Free text needs the LAN
    /// transcription engine; the closed-grammar engine times out to "Briefing complete".</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.askForQuestions")]
    public bool AskForQuestions { get; set; } = true;

    /// <summary>Acceleration altitude above the aerodrome, feet. The takeoff performance
    /// calculator carries no such figure, so this operator default is the only source; the
    /// briefing adds the airport elevation (rounded to 100 ft) when the DFD knows it.</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.emergency.accelAlt", Suffix = "ft", Min = "400", DependsOn = "TakeoffEmergencyBrief", Advanced = true)]
    public int AccelerationAltitudeFt { get; set; } = 1500;

    /// <summary>Thrust reduction altitude above the aerodrome, feet (same source rule as the
    /// acceleration altitude).</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.emergency.thrustReductionAlt", Suffix = "ft", Min = "400", DependsOn = "TakeoffEmergencyBrief", Advanced = true)]
    public int ThrustReductionAltitudeFt { get; set; } = 1500;

    /// <summary>LEGACY (superseded 2026-10-08 by the <c>wakeOnLan.targets</c> list,
    /// <see cref="WakeTargetsOptions"/>): the single LLM-host magic packet. Still honoured at
    /// startup while enabled; the Setup page moves it into the list on its first visit and
    /// switches this off. Kept so an older settings.json keeps waking its PC.</summary>
    public WakeOnLanOptions LlmWakeOnLan { get; set; } = new();

    // ---- Interactive minima capture (arrival-brief sub-dialogue) ----

    /// <summary>Capture the minima by voice during the arrival brief (prompt → read-back →
    /// confirm). A value already entered on the web page skips the dialogue; disabled means
    /// the brief just echoes whatever the store holds.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.minima.interactive")]
    public bool MinimaCaptureEnabled { get; set; } = true;

    /// <summary>Listening window per capture attempt.</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.minima.listenTimeout", Suffix = "s", Min = "5", DependsOn = "MinimaCaptureEnabled", Advanced = true)]
    public int MinimaListenTimeoutSeconds { get; set; } = 15;

    /// <summary>Failed/unconfirmed attempts before the brief proceeds "not briefed".</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.minima.maxRetries", Min = "0", DependsOn = "MinimaCaptureEnabled", Advanced = true)]
    public int MinimaMaxRetries { get; set; } = 2;

    /// <summary>Ask a second time when the captured minimum is not plausible for the runway: a
    /// decision altitude or MDA less than 200 ft or more than 1,500 ft above the runway
    /// elevation, a decision height above 1,000 ft (EFHK 2026-12-10: 263 ft was captured for a
    /// chart 363 ft at a 163 ft runway). A second "confirmed" keeps the value. Off by default:
    /// an upgrade changes nothing.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.minima.heightCheck", DependsOn = "MinimaCaptureEnabled")]
    public bool MinimaHeightCheckEnabled { get; set; }

    /// <summary>Verify every number in LLM output against the source facts; a failed retry
    /// falls back to the deterministic template.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.verify")]
    public bool VerifyNumbers { get; set; } = true;

    // ---- Optional LLM (briefing prose only — numbers are verified) ----

    [OptionField(FieldKind.Bool, "speechSettings.common.enabled", Hint = "speechSettings.briefing.llm.enabledHint")]
    public bool LlmEnabled { get; set; }

    /// <summary>Speak LLM-styled briefings and the debrief WHILE the model writes them
    /// (issue #147): each sentence is verified and spoken as soon as it is complete, instead
    /// of after the whole reply. Off = the reply is awaited whole, verified once, then spoken
    /// (the pre-2026-10 behaviour). The streaming path always verifies numbers — spelled-out
    /// ones included — whatever <see cref="VerifyNumbers"/> says; a sentence that fails is
    /// dropped and the deterministic template finishes the narration.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.llm.stream", DependsOn = "LlmEnabled")]
    public bool StreamLlm { get; set; } = true;

    /// <summary>Which wire protocol the endpoint speaks: <see cref="LlmApiKind.OpenAi"/>
    /// (<c>{base}/chat/completions</c>) or <see cref="LlmApiKind.Ollama"/> (Ollama's native
    /// <c>{base}/api/chat</c>). Ollama native is REQUIRED to control thinking — the
    /// OpenAI-compatible endpoint has no way to pass <c>think</c>, and the <c>/no_think</c>
    /// prompt prefix stopped working with qwen3.6. Defaults to OpenAI so existing configs
    /// (Open WebUI, api.openai.com) keep working unchanged.</summary>
    [OptionField(FieldKind.Select, "speechSettings.briefing.llm.apiFlavour", Choices = "llmApi", DependsOn = "LlmEnabled")]
    public LlmApiKind LlmApi { get; set; } = LlmApiKind.OpenAi;

    /// <summary>API root. OpenAI flavour: e.g. <c>http://localhost:3000/api</c> or
    /// <c>https://api.openai.com/v1</c>. Ollama flavour: the server root, e.g.
    /// <c>http://localhost:11434</c> (no <c>/v1</c>).</summary>
    [OptionField(FieldKind.Text, "speechSettings.briefing.llm.baseUrl", Label = "speechSettings.common.baseUrl", TextKind = TextFieldKind.Url, Placeholder = "http://localhost:11434", DependsOn = "LlmEnabled", Normalize = FieldNormalization.Trim)]
    public string LlmBaseUrl { get; set; } = "http://localhost:3000/api";
    [OptionField(FieldKind.Text, "speechSettings.common.apiKey", Hint = "speechSettings.briefing.llm.apiKeyHint", Password = true, DependsOn = "LlmEnabled", Normalize = FieldNormalization.Trim)]
    public string LlmApiKey { get; set; } = "";
    [OptionField(FieldKind.Text, "speechSettings.common.model", Hint = "speechSettings.briefing.llm.modelHint", DependsOn = "LlmEnabled", Normalize = FieldNormalization.Trim)]
    public string LlmModel { get; set; } = "";
    [OptionField(FieldKind.Number, "speechSettings.briefing.llm.maxTokens", Min = "64", DependsOn = "LlmEnabled", Advanced = true)]
    public int LlmMaxTokens { get; set; } = 512;
    [OptionField(FieldKind.Number, "speechSettings.common.timeout", Hint = "speechSettings.briefing.llm.timeoutHint", Suffix = "s", Min = "5", DependsOn = "LlmEnabled", Advanced = true)]
    public int LlmTimeoutSeconds { get; set; } = 30;

    // ---- Airport extras (2026-12-13; contract: docs/integrations/airport-extras.md) ----

    /// <summary>Ask the user's own service for notes about the airport and say at most two of
    /// them after a briefing ("From your airport notes: ..."). Off by default: no request.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.extras.enabled")]
    public bool AirportExtrasEnabled { get; set; }

    /// <summary>The service's address, e.g. <c>http://localhost:8765</c>. The app adds
    /// <c>/v1/airport/{ICAO}</c>.</summary>
    [OptionField(FieldKind.Text, "speechSettings.briefing.extras.baseUrl", TextKind = TextFieldKind.Url, Placeholder = "http://localhost:8765", DependsOn = "AirportExtrasEnabled", Normalize = FieldNormalization.Trim)]
    public string AirportExtrasBaseUrl { get; set; } = "";

    /// <summary>Sent as <c>Authorization: Bearer</c>. DPAPI-protected on disk
    /// (<see cref="SecretProtector.SecretPaths"/>, <c>briefing:airportExtrasToken</c>), masked
    /// in a diagnostics bundle, never logged.</summary>
    [OptionField(FieldKind.Text, "speechSettings.briefing.extras.token", Password = true, DependsOn = "AirportExtrasEnabled", Normalize = FieldNormalization.Trim)]
    public string AirportExtrasToken { get; set; } = "";

    /// <summary>The longest a briefing waits for the service (1 to 10 s).</summary>
    [OptionField(FieldKind.Number, "speechSettings.briefing.extras.timeout", Suffix = "s", Min = "1", Max = "10", DependsOn = "AirportExtrasEnabled", Advanced = true)]
    public int AirportExtrasTimeoutSeconds { get; set; } = 2;

    /// <summary>Let a thinking-capable model (qwen3.x, deepseek-r1…) run its hidden reasoning
    /// phase before answering. Off by default: the phase adds 10 s+ before the first token,
    /// which is unusable for spoken briefings. Honoured only on the Ollama native API, and
    /// sent EXPLICITLY in both states because such models default thinking ON.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.briefing.llm.thinking", DependsOn = "LlmEnabled; LlmApi=ollama")]
    public bool LlmEnableThinking { get; set; }
}

/// <summary>Wire protocol of the configured LLM endpoint.</summary>
public enum LlmApiKind
{
    /// <summary>OpenAI chat-completions shape (OpenAI, Open WebUI, LM Studio, Ollama's /v1 shim).</summary>
    OpenAi,

    /// <summary>Ollama native <c>/api/chat</c> — the only shape that can switch thinking off.</summary>
    Ollama,
}
