namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The ONE allow-list of the settings guards (rc.20, CA; owner rule 2026-08-14: every option
/// ships with a web-UI control). Two lists, each entry with its reason:
/// <list type="bullet">
/// <item><see cref="NotOnAPage"/> — option properties that carry no <c>[OptionField]</c>
/// (<see cref="OptionFieldCompletenessTests"/>).</item>
/// <item><see cref="NotAnOptionFieldLine"/> — properties that carry an <c>[OptionField]</c>
/// but that no <c>&lt;OptionField For /&gt;</c> line renders
/// (<see cref="OptionFieldRenderedGuardTests"/>).</item>
/// </list>
/// A new entry is a visible review decision. "Part B: own cards" and "legacy, remove later"
/// are work lists, not fences to keep.
/// </summary>
internal static class OptionFieldAllowList
{
    /// <summary>Properties deliberately without a field, as <c>Type.Property</c> or <c>Type.*</c>.</summary>
    public static readonly IReadOnlyDictionary<string, string> NotOnAPage = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Edited on the no-dirty-bar pages with immediate writes (Logs, Appearance), not through a draft.
        ["LoggingOptions.*"] = "Logs page, immediate writes",
        ["DiagnosticsOptions.*"] = "Logs page, immediate writes",
        ["TelemetryApiOptions.*"] = "Logs page, immediate writes (both switches)",
        ["WebUiOptions.ShowAdvancedSettings"] = "the settings rail's own switch (AdvancedSettingsStore)",
        ["WebUiOptions.ShowNextServiceInHeader"] = "Appearance page, applies at once",
        ["WebUiOptions.Theme"] = "Appearance page theme grid, applies at once",
        ["WebUiOptions.Language"] = "Appearance page language picker, applies at once",
        ["WebUiOptions.AccessToken"] = "generated secret, never edited",
        // Written by other surfaces or by the app itself.
        ["FlightStatusOptions.TileOrder"] = "dragged on the Flight Status page itself",
        ["GsxOptions.CateringDoorLearned"] = "written by GsxDoorService from GSX's service-door toggle; the Catering door hint shows it",
        ["PttBindingOptions.*"] = "the Set / Clear capture row on the Listening card",
        ["NotificationEventSwitches.*"] = "the ten tick boxes of a target card, one row",
        ["ApproachGate.Name"] = "derived from the height (SopOptions.SyncApproachGateNames)",
        // Legacy fields: read only as a fallback for old settings files.
        ["GsxOptions.AutoPca"] = "legacy, remove later (old bool behind pcaMode, GsxPageRules.EffectivePcaMode)",
        ["SpeechOptions.PttKey"] = "legacy, remove later (flat PTT field, migrated into PttBinding)",
        ["SpeechOptions.PttJoystickDevice"] = "legacy, remove later (flat PTT field)",
        ["SpeechOptions.PttJoystickButton"] = "legacy, remove later (flat PTT field)",
        ["SpeechOptions.PttJoystickDeviceName"] = "legacy, remove later (flat PTT field)",
        ["SpeechOptions.AtcMuteKey"] = "legacy, remove later (flat PTT field)",
        ["SpeechOptions.AtcMuteJoystickDevice"] = "legacy, remove later (flat PTT field)",
        ["SpeechOptions.AtcMuteJoystickButton"] = "legacy, remove later (flat PTT field)",
        ["SpeechOptions.AtcMuteJoystickDeviceName"] = "legacy, remove later (flat PTT field)",
        ["WakeOnLanOptions.*"] = "legacy, remove later (briefing.llmWakeOnLan, migrated into wakeOnLan.targets)",
        // JSON-edited power-user structure; the Manual Procedure Overrides card names it.
        ["BriefingFmsDatarefs.*"] = "JSON-edited (dataref names vary per ProSim build); named in the Manual Procedure Overrides hint",
        // The SOP callout wording, altitude callouts and flow-monitor reminders: row types that
        // many blocks share, so a line of a table edits them, not a field component (rc.20, B4).
        // SettingsHubTests.EveryCalloutAndFlowCheck_HasALineOnItsPage holds each block to a line.
        ["CalloutSetting.*"] = "the callout lines on Flight Deck → Callouts",
        ["SpeedCalloutSetting.*"] = "the callout lines on Flight Deck → Callouts",
        ["RadioCalloutSetting.*"] = "the callout lines on Flight Deck → Callouts",
        ["AltitudeCallout.*"] = "the altitude table on Flight Deck → Callouts",
        ["OneThousandToGoSetting.*"] = "its line under the altitude table on Flight Deck → Callouts",
        ["FlowCheckSetting.*"] = "the check lines on Flight Deck → Flow Monitor (switch, and words and priority in the fold)",
        // List-row types edited by their own table rows, not field components.
        ["DepartureServiceStep.*"] = "the departure order table",
        ["FlapPlacard.*"] = "the flap placard table",
        ["AudioAppMapping.*"] = "the CoreAudio mapping table",
        ["VoiceMeeterTargetMapping.*"] = "the VoiceMeeter mapping table",
        ["MixerMapping.*"] = "the remote mixer mapping table",
        // Cockpit switches (2026-10-24): the dataref is picked from the catalogue dropdown, look
        // and press mode are the grid line's own dropdowns, the three colours are swatch inputs —
        // all custom controls on the Cockpit page's grid lines.
        ["CockpitSwitchRow.DataRef"] = "the catalogue picker on the Cockpit Switches page",
        ["CockpitSwitchRow.Look"] = "a dropdown on the Cockpit Switches page's grid line",
        ["CockpitSwitchRow.PressMode"] = "a dropdown on the Cockpit Switches page's grid line",
        ["CockpitSwitchRow.UpperColor"] = "a colour swatch on the Cockpit Switches page",
        ["CockpitSwitchRow.LowerColor"] = "a colour swatch on the Cockpit Switches page",
        ["CockpitSwitchRow.BezelColor"] = "a colour swatch on the Cockpit Switches page",
        ["SkalarkiOptions.EnabledDevices"] = "the board tick boxes on the Skalarki settings page",
        ["SkalarkiOptions.DeviceLabels"] = "the per-board label fields on the Skalarki settings page",
        ["MixerAgentOptions.PanelStrips"] = "the per-agent status-panel tick boxes (#178)",
        ["MixerAgentOptions.PanelBuses"] = "the per-agent status-panel tick boxes (#178)",
        // Screen & FOV (2026-10-28): the blend is a 0–100 % slider over a 0–1 double.
        ["DisplayOptions.Realism"] = "the realism slider on the Screen & FOV page's Apply section",
        ["AircraftProfile.*"] = "the Aircraft Profiles page's own editor",
    };

    /// <summary>A property with an <c>[OptionField]</c> that no <c>&lt;OptionField&gt;</c> line
    /// renders.</summary>
    /// <param name="Reason">Why there is no line.</param>
    /// <param name="Page">The Razor page (file name under <c>Pages/</c>) whose own control
    /// edits the property; the guard checks that the page still names it. Null for a property
    /// with no control at all (legacy).</param>
    public sealed record Entry(string Reason, string? Page = null);

    /// <summary>Described properties edited by a custom control (a table row, an own select),
    /// or legacy with no control, as <c>Type.Property</c>.</summary>
    public static readonly IReadOnlyDictionary<string, Entry> NotAnOptionFieldLine = new Dictionary<string, Entry>(StringComparer.Ordinal)
    {
        // The select shows the legacy autoPca value while pcaMode is unset.
        ["GsxOptions.PcaMode"] = new("own select on the Ground Equipment card (GsxPageRules.EffectivePcaMode)", "GsxSettings.razor"),
        // Setup → vJoy relay: one table row per view.
        ["InputViewButton.Name"] = new("the vJoy view table row", "CockpitSettings.razor"),
        ["InputViewButton.Button"] = new("the vJoy view table row", "CockpitSettings.razor"),
        // Cockpit Switches: the row editor's own inputs; the description gives the texts.
        ["CockpitSwitchRow.Id"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.Name"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.UpperLegend"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.LowerLegend"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.UpperIndicator"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.LowerIndicator"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.ShowUnlitLegend"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        ["CockpitSwitchRow.LowerLitAtZero"] = new("the Cockpit Switches row editor", "CockpitSettings.razor"),
        // Screen & FOV → Displays: one table row per screen.
        ["DisplayEntry.Name"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.Role"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.DiagonalInches"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.AspectWidth"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.AspectHeight"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.DistanceMetres"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.YawDegrees"] = new("the Your screens table row", "DisplaySettings.razor"),
        ["DisplayEntry.CentreAboveEyeMetres"] = new("the Your screens table row", "DisplaySettings.razor"),
        // The pre-#178 single remote-mixer agent; the Audio page moves it into mixer.agents.
        ["MixerOptions.Host"] = new("legacy, remove later (single agent, read only while mixer.agents is empty)"),
        ["MixerOptions.Port"] = new("legacy, remove later (single agent)"),
        ["MixerOptions.Token"] = new("legacy, remove later (single agent)"),
    };
}
