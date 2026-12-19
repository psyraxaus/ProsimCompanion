namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// Connection settings for the ProSim system. The SDK itself is loaded at runtime from the user's
/// ProSim installation and is never redistributed (see docs/integrations/prosim.md).
/// </summary>
public sealed class ProsimOptions : IOptionSection
{
    public static string SectionName => "prosim";

    /// <summary>Hostname or IP of the machine running ProSim System.</summary>
    [OptionField(FieldKind.Text, "setup.prosim.host", TextKind = TextFieldKind.Host, Normalize = FieldNormalization.Trim)]
    public string Host { get; set; } = "localhost";

    /// <summary>
    /// Directory containing ProSimSDK.dll (a full dll path is also accepted). No default on
    /// purpose: the installer prompts for it and writes it here; it can also be set on the web
    /// Settings page. While empty the ProSim subsystem stays disabled with guidance in the log.
    /// </summary>
    [OptionField(FieldKind.Text, "setup.prosim.sdk", TextKind = TextFieldKind.FolderPath, BrowseStartIn = "ProSimSdk", Normalize = FieldNormalization.Trim)]
    public string SdkPath { get; set; } = "";

    /// <summary>Optional SDK API key (newer ProSim builds); null/empty when not used.</summary>
    [OptionField(FieldKind.Text, "setup.prosim.api", Password = true, EmptyAsNull = true)]
    public string? ApiKey { get; set; }

    /// <summary>Delay between reconnect attempts when the connection is lost.</summary>
    [OptionField(FieldKind.Number, "setup.prosim.reconnect", Suffix = "ms", Min = "500", Advanced = true)]
    public int ReconnectIntervalMs { get; set; } = 2000;

    /// <summary>Hold time for a momentary switch press (write 1 → hold → write 0).</summary>
    [OptionField(FieldKind.Number, "setup.prosim.pressHold", Suffix = "ms", Min = "20", Advanced = true)]
    public int MomentaryPressHoldMs { get; set; } = 150;

    /// <summary>Minimum gap between serialized momentary presses.</summary>
    [OptionField(FieldKind.Number, "setup.prosim.pressGap", Suffix = "ms", Min = "0", Advanced = true)]
    public int MomentaryPressGapMs { get; set; } = 120;

    /// <summary>
    /// Seconds after which a blocked SDK registration round-trip or a blocked subscriber callback
    /// is declared wedged. A wedged registration rebuilds the whole SDK session; a wedged
    /// subscriber is only logged, because no reconnect can free a stuck callback (issue #35: the
    /// 2026-08-09 wedge froze every dataref cache silently for 12 minutes).
    /// </summary>
    [OptionField(FieldKind.Number, "setup.prosim.sdkStall", Suffix = "s", Min = "1", Advanced = true)]
    public int SdkStallSeconds { get; set; } = 15;

    /// <summary>
    /// Seconds of dataref-push silence while connected before a single warning is logged. Silence
    /// can be legitimate (sim paused, ProSim idle), so this warns for visibility and never forces
    /// a reconnect.
    /// </summary>
    [OptionField(FieldKind.Number, "setup.prosim.pushSilence", Suffix = "s", Min = "1", Advanced = true)]
    public int PushSilenceWarnSeconds { get; set; } = 30;

    /// <summary>
    /// Read ProSim's IOS options on every connection and show, on the Setup page, which ones
    /// differ from what this app wants (door logic, automatic ground power, datalink loading,
    /// refuelling rate). The check only reads; a write happens only on the card's "Apply
    /// recommended" click.
    /// </summary>
    [OptionField(FieldKind.Bool, "setup.setupCheck.enabled")]
    public bool SetupCheckEnabled { get; set; } = true;

    /// <summary>
    /// Warn about missing set-up (2026-12-19, off by default): no SimBrief pilot ID in
    /// ProSim's EFB (a ProSim reinstall clears it; no OFP can then be loaded), and no duty
    /// day open when an OFP is loaded or the boarding runs (the leg is then not in the
    /// logbook). A banner on Flight Status and on the GSX Status board, one spoken line for
    /// the pilot ID when a plan is in the MCDU with no OFP, and the First Officer's one-time
    /// offer to start the duty day.
    /// </summary>
    [OptionField(FieldKind.Bool, "setup.setupCheck.warnMissingSetup")]
    public bool WarnMissingSetup { get; set; }

    /// <summary>
    /// IOS options the pilot has decided to keep as they are, by dataref name (e.g.
    /// <c>system.config.Config.DOORS</c>). An ignored row shows greyed on the card and is never
    /// written by "Apply recommended". Edited with the per-row tick boxes on the Setup page.
    /// </summary>
    public List<string> SetupCheckIgnore { get; set; } = [];
}
