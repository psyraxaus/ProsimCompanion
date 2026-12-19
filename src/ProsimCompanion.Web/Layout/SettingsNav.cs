using ProsimCompanion.Web.Pages;

namespace ProsimCompanion.Web.Layout;

/// <summary>One page of the settings rail at a URL. <paramref name="Label"/> is the English
/// text; the rendered label comes from the language pack under <see cref="LabelTextId"/>
/// (ADR-0014), and the pack guard test keeps the two equal.</summary>
public sealed record SettingsNavItem(string Key, string Label, string Href)
{
    /// <summary>Language-pack text id of this item's label.</summary>
    public string LabelTextId { get; init; } = "";

    /// <summary>The component that renders this page (<see cref="SettingsPage"/> hosts it).</summary>
    public Type Component { get; init; } = typeof(object);

    /// <summary>The section of <see cref="Component"/> this page shows, for a component that
    /// holds more than one page (its <c>Section</c> parameter); null for a one-page component.</summary>
    public string? Section { get; init; }

    /// <summary>The address this page had before the rail was grouped by what the pilot does
    /// (rc.20, 2026-12-19). <see cref="SettingsNav.Redirect"/> sends it to <see cref="Href"/>.</summary>
    public string OldHref { get; init; } = "";

    /// <summary>The feature switch this page depends on ("gsx", "speech", "audio"), or null.
    /// The layout shows one line while that feature is off.</summary>
    public string? Pillar { get; init; }

    /// <summary>Text id of a name shown before the label ("Audio Control · Status"), for a
    /// page whose own label says too little in a mixed group; null for most pages.</summary>
    public string? PrefixTextId { get; init; }
}

/// <summary>One group of the settings rail. The rail shows a group's pages only while one of
/// them is open.</summary>
public sealed record SettingsNavGroup(string Key, string Label, IReadOnlyList<SettingsNavItem> Items)
{
    /// <summary>Language-pack text id of this group's label: <c>settings.nav.{group}</c>.</summary>
    public string LabelTextId => "settings.nav." + Key;

    /// <summary>Where a click on the group goes: its first page.</summary>
    public string Href => Items[0].Href;

    /// <summary>The page of this group at <paramref name="path"/> (or above it: a provider
    /// tab is a sub-path of its page), or null.</summary>
    public SettingsNavItem? ActiveItem(string path)
        => Items
            .Where(item => item.Href.Equals(path, StringComparison.OrdinalIgnoreCase)
                           || path.StartsWith(item.Href + "/", StringComparison.OrdinalIgnoreCase))
            .MaxBy(item => item.Href.Length);
}

/// <summary>
/// The settings hub (ADR-0010). Since rc.20 (2026-12-19, owner-approved layout proposal) the
/// rail is nine groups that follow what the pilot is doing, and every page has the address
/// <c>settings/{group}/{page}</c>. This is step B1: the pages are still the components of the
/// old layout (one component can hold several pages — its <c>Section</c>), only their place
/// on the rail and their address are new. <see cref="SettingsPage"/> renders the component of
/// the page at the address; <see cref="Redirect"/> keeps every old address working.
/// </summary>
public static class SettingsNav
{
    /// <summary>The overview page: one tile for each group.</summary>
    public const string HubHref = "settings";

    private static SettingsNavItem Page<TComponent>(string group, string page, string label, string labelTextId, string oldHref,
        string? section = null, string? pillar = null, string? prefixTextId = null)
        => new(page, label, $"settings/{group}/{page}")
        {
            LabelTextId = labelTextId,
            Component = typeof(TComponent),
            Section = section,
            OldHref = oldHref,
            Pillar = pillar,
            PrefixTextId = prefixTextId,
        };

    private static SettingsNavItem Gsx(string section, string label)
        => Page<GsxSettings>("ground", section, label, "settings.nav.gsx." + section, "settings/gsx/" + section, section, "gsx");

    private static SettingsNavItem Speech(string group, string page, string section, string label)
        => Page<SpeechSettings>(group, page, label, "settings.nav.speech." + section, "settings/speech/" + section, section, "speech");

    private static SettingsNavItem Audio(string section, string label)
        => Page<AudioSettings>("hardware", "audio/" + section, label, "settings.nav.audio." + section, "settings/audio/" + section, section, "audio", "settings.nav.audio");

    private static SettingsNavItem Screen(string section, string label)
        => Page<DisplaySettings>("hardware", "screen/" + section, label, "settings.nav.display." + section, "settings/display/" + section, section, null, "settings.nav.display");

    /// <summary>The rail: nine groups, in the order of a flight day. The page labels are the
    /// labels of the old layout until each page is rebuilt (B2 to B6); only the group names and
    /// "Connections" are new texts.</summary>
    public static readonly SettingsNavGroup[] Groups =
    [
        new("setup", "Setup",
        [
            // Was at "settings", which is the overview now: no old address to send on.
            Page<SetupSettings>("setup", "connections", "Connections", "settings.nav.setup.connections", ""),
            Page<AppearanceSettings>("setup", "appearance", "Appearance", "settings.nav.appearance", "settings/appearance"),
            Page<Profiles>("setup", "profiles", "Aircraft Profiles", "settings.nav.profiles", "settings/profiles"),
            Page<NotificationSettings>("setup", "notifications", "Notifications", "settings.nav.notifications", "settings/notifications"),
        ]),
        new("beforeFlight", "Before Flight",
        [
            // Loadsheets, fuel decision, checklists, limits and units share this page until B2.
            Page<AppSettings>("before-flight", "loadsheet", "Display & Flight Data", "settings.nav.app", "settings/app"),
            Speech("before-flight", "company", "company", "Company & Debrief"),
            Speech("before-flight", "techlog", "techlog", "Tech Log & Logbook"),
        ]),
        new("gsx", "Ground Services",
        [
            Gsx("status", "Status"),
            Gsx("connection", "Connection & Timeouts"),
            Gsx("operators", "Operators & Hubs"),
            Gsx("departure", "Departure Services"),
            Gsx("refuel", "Refuel & Boarding"),
            Gsx("doors", "Doors & Jetway"),
            Gsx("equipment", "Ground Equipment"),
            Gsx("questions", "GSX Questions"),
            Gsx("pushback", "Pushback"),
            Gsx("arrival", "Arrival"),
            // Every ground-service voice in one list (2026-11-14).
            Gsx("voices", "Voices"),
        ]),
        new("flightDeck", "Flight Deck",
        [
            Speech("flight-deck", "callouts", "callouts", "Callouts & Placards"),
            Speech("flight-deck", "abnormals", "abnormals", "Abnormals & Drills"),
            Speech("flight-deck", "mcdu", "mcdu", "MCDU"),
            Speech("flight-deck", "sterile", "sterile", "Sterile Cockpit"),
        ]),
        new("radio", "Radio & ATC",
        [
            Speech("radio", "link", "sayIntentions", "SayIntentions"),
        ]),
        new("voiceCrew", "Voice & Crew",
        [
            Speech("crew", "status", "status", "Status"),
            Speech("crew", "first-officer", "general", "General"),
            Speech("crew", "persona", "persona", "FO Persona"),
            Speech("crew", "listening", "listening", "Listening & PTT"),
            Speech("crew", "voices", "voices", "Voices"),
            Speech("crew", "providers", "providers", "Voice Providers"),
            Speech("crew", "cabin", "cabin", "Cabin Crew"),
            Speech("crew", "ground-crew", "groundCrew", "Ground Crew"),
        ]),
        new("llm", "Language Model (LLM)",
        [
            // The briefings share this page with the language model until B4 / B5.
            Speech("llm", "model", "briefing", "Briefings & LLM"),
        ]),
        new("devices", "Audio, Screen & Hardware",
        [
            Audio("status", "Status"),
            Audio("general", "General"),
            Audio("coreaudio", "CoreAudio"),
            Audio("voicemeeter", "VoiceMeeter"),
            // Remote mixer (VoicemeeterBridge on another PC, 2026-10-10).
            Audio("mixer", "Remote Mixer"),
            Audio("advanced", "Housekeeping"),
            // Screen & FOV (2026-10-28): the pilot's physical screens, the one-button cameras.cfg
            // rewrite, and the Multi Window / ChasePlane read-outs.
            Screen("displays", "Displays"),
            Screen("apply", "Apply FOV"),
            Screen("multiwindow", "Multi Window"),
            Screen("chaseplane", "ChasePlane"),
            // Cockpit switches (2026-10-24): the Stream Deck's Korry buttons, toggles and knobs.
            Page<CockpitSettings>("hardware", "cockpit", "Cockpit Switches", "settings.nav.cockpit", "settings/cockpit"),
            // The Skalarki Profiler link behind the PANELS diagnostics page (2026-10-27). Its
            // address did not move.
            Page<SkalarkiSettings>("hardware", "skalarki", "Skalarki Panels", "settings.nav.hardware.skalarki", "settings/hardware/skalarki"),
        ]),
        new("diagnosticsLogs", "Diagnostics & Logs",
        [
            Page<Logs>("diagnostics", "logs", "Logs", "settings.nav.advanced.logs", "settings/logs"),
            // The ECAM diagnostics pages' knobs (ADR-0016) and the steering probe.
            Page<DiagnosticsSettings>("diagnostics", "pages", "Diagnostics", "settings.nav.advanced.diagnostics", "settings/diagnostics"),
            Page<FlightPhaseSettings>("diagnostics", "phase-engine", "Flight Phase Engine", "settings.nav.advanced.flightPhase", "settings/flight-phase"),
        ]),
    ];

    /// <summary>Every page of the rail, in rail order.</summary>
    public static readonly SettingsNavItem[] AllItems = [.. Groups.SelectMany(group => group.Items)];

    private static SettingsNavItem[] PagesOf<TComponent>() => [.. AllItems.Where(item => item.Component == typeof(TComponent))];

    /// <summary>The pages each many-page component renders (its valid <c>Section</c> values).</summary>
    public static readonly SettingsNavItem[] GsxSections = PagesOf<GsxSettings>();

    /// <summary>The Voice First Officer component: status first (its landing section).</summary>
    public static readonly SettingsNavItem[] SpeechSections =
        [.. PagesOf<SpeechSettings>().OrderBy(item => item.Section == "status" ? 0 : 1)];

    public static readonly SettingsNavItem[] AudioSections = PagesOf<AudioSettings>();

    public static readonly SettingsNavItem[] DisplaySections = PagesOf<DisplaySettings>();

    /// <summary>Addresses that are not a page of their own, old and new: the old page roots
    /// (their landing section), the short old routes, the old single pages, and the roots of
    /// the new groups. A page's own old address comes from <see cref="SettingsNavItem.OldHref"/>.</summary>
    private static readonly Dictionary<string, string> Moved = BuildMoved();

    private static Dictionary<string, string> BuildMoved()
    {
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // The short routes of the predecessor apps and the old page roots.
            ["gsx"] = "settings/ground/status",
            ["speech"] = "settings/crew/status",
            ["audio"] = "settings/hardware/audio/status",
            ["profiles"] = "settings/setup/profiles",
            ["logs"] = "settings/diagnostics/logs",
            ["settings/gsx"] = "settings/ground/status",
            ["settings/speech"] = "settings/crew/status",
            ["settings/audio"] = "settings/hardware/audio/status",
            ["settings/display"] = "settings/hardware/screen/displays",
            ["settings/hardware"] = "settings/hardware/skalarki",
            ["settings/hardware/audio"] = "settings/hardware/audio/status",
            ["settings/hardware/screen"] = "settings/hardware/screen/displays",
            // The old "crew" and "elevenlabs" sections (manual, bookmarks, 2026-10-12).
            ["settings/speech/crew"] = "settings/crew/voices",
            ["settings/speech/elevenlabs"] = "settings/crew/providers",
        };
        foreach (var item in Groups.SelectMany(group => group.Items))
        {
            if (item.OldHref.Length > 0 && !item.OldHref.Equals(item.Href, StringComparison.OrdinalIgnoreCase))
            {
                moved[item.OldHref] = item.Href;
            }
        }

        // A group's own address opens its first page (settings/ground, settings/flight-deck, …).
        foreach (var group in Groups)
        {
            var first = group.Items[0].Href;
            var root = first[..first.IndexOf('/', "settings/".Length)];
            moved.TryAdd(root, first);
        }

        return moved;
    }

    /// <summary>The old roots whose unknown sub-paths land on the root's landing page
    /// (settings/speech/no-such-section showed Status before, and still does).</summary>
    private static readonly string[] OldRoots = ["settings/gsx", "settings/speech", "settings/audio", "settings/display"];

    /// <summary>Base-relative path with query and fragment cut off, and no outer slashes.</summary>
    public static string NormalizePath(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var cut = relativePath.IndexOfAny(['?', '#']);
        return (cut >= 0 ? relativePath[..cut] : relativePath).Trim('/');
    }

    /// <summary>
    /// Where <paramref name="relativePath"/> lives now, or null when it is a current address
    /// (or not a settings address at all). The query and the fragment are kept, and so is a
    /// sub-path under a moved page (a provider tab). An unknown address under
    /// <c>settings/</c> goes to the hub.
    /// </summary>
    public static string? Redirect(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = NormalizePath(relativePath);
        var cut = relativePath.IndexOfAny(['?', '#']);
        var tail = cut >= 0 ? relativePath[cut..] : "";
        if (path.Equals(HubHref, StringComparison.OrdinalIgnoreCase) || FindPage(path) is not null)
        {
            return null;
        }

        if (Moved.TryGetValue(path, out var exact))
        {
            return exact + tail;
        }

        // The longest moved address above the path: settings/speech/providers/kokoro.
        var parent = Moved.Keys
            .Where(old => path.StartsWith(old + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(old => old.Length)
            .FirstOrDefault();
        if (parent is not null)
        {
            var isUnknownSection = OldRoots.Contains(parent, StringComparer.OrdinalIgnoreCase);
            return (isUnknownSection ? Moved[parent] : Moved[parent] + path[parent.Length..]) + tail;
        }

        return path.StartsWith("settings/", StringComparison.OrdinalIgnoreCase) ? HubHref + tail : null;
    }

    /// <summary>The group and page at <paramref name="path"/> (or above it), or null for the
    /// hub and for anything outside the rail.</summary>
    public static (SettingsNavGroup Group, SettingsNavItem Item)? FindPage(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        (SettingsNavGroup Group, SettingsNavItem Item)? best = null;
        foreach (var group in Groups)
        {
            if (group.ActiveItem(path) is { } item && (best is null || item.Href.Length > best.Value.Item.Href.Length))
            {
                best = (group, item);
            }
        }

        return best;
    }

    /// <summary>The group owning <paramref name="path"/>, or null on the hub.</summary>
    public static SettingsNavGroup? GroupFor(string path) => FindPage(path)?.Group;

    /// <summary>The current address of the page that renders <paramref name="section"/> of
    /// <typeparamref name="TComponent"/> — for links, so a link never names an old address.</summary>
    public static string HrefOf<TComponent>(string? section = null)
        => AllItems.First(item => item.Component == typeof(TComponent)
                                  && (section is null || string.Equals(item.Section, section, StringComparison.OrdinalIgnoreCase))).Href;

    /// <summary>Resolves a component's <c>Section</c> value against its pages — an unknown or
    /// missing value lands on the first (Status) section.</summary>
    public static string ResolveSection(IReadOnlyList<SettingsNavItem> sections, string? requested)
    {
        ArgumentNullException.ThrowIfNull(sections);
        return sections.FirstOrDefault(s => string.Equals(s.Section, requested, StringComparison.OrdinalIgnoreCase))?.Section
               ?? sections[0].Section
               ?? "";
    }
}
