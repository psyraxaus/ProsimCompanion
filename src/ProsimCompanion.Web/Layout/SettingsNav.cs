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

    /// <summary>The sections of the old layout that this page shows, when it shows more than
    /// its own <see cref="Section"/> (rc.20, B3: "GSX Link &amp; Operators" is the old Status,
    /// Operators and Connection pages). Each one's old address lands on this page.</summary>
    public IReadOnlyList<string> Blocks { get; init; } = [];

    /// <summary>True when this page shows <paramref name="section"/> of its component.</summary>
    public bool Renders(string section)
        => string.Equals(Section, section, StringComparison.OrdinalIgnoreCase)
           || Blocks.Contains(section, StringComparer.OrdinalIgnoreCase);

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

    /// <summary>A Ground Services page that shows one or more sections of the old page; the
    /// first one is its Section.</summary>
    private static SettingsNavItem GsxPage(string page, string label, string labelTextId, params string[] blocks)
        => Page<GsxSettings>("ground", page, label, labelTextId, "settings/gsx/" + blocks[0], blocks[0], "gsx") with { Blocks = blocks };

    /// <summary>The same for a page of the voice component.</summary>
    private static SettingsNavItem SpeechPage(string group, string page, string label, string labelTextId, params string[] blocks)
        => Page<SpeechSettings>(group, page, label, labelTextId, "settings/speech/" + blocks[0], blocks[0], "speech") with { Blocks = blocks };

    /// <summary>The rail: nine groups, in the order of a flight day. A page keeps the label of
    /// the old layout until it is rebuilt: Setup and Before Flight are rebuilt (B2), the other
    /// groups follow (B3 to B6). A page that left the Setup or the flight-data page and waits
    /// for its group's commit shows its card title as its label (no new text).</summary>
    public static readonly SettingsNavGroup[] Groups =
    [
        new("setup", "Setup",
        [
            // Was at "settings", which is the overview now: no old address to send on.
            Page<SetupSettings>("setup", "connections", "Connections", "settings.nav.setup.connections", "", "connections"),
            Page<SetupSettings>("setup", "web", "Web Interface & Remote Access", "settings.nav.setup.web", "", "web"),
            // Theme, language and header, and the unit and Flight Status cards (AppSettings "units").
            Page<AppearanceSettings>("setup", "appearance", "Appearance & Units", "settings.nav.setup.appearance", "settings/appearance"),
            Page<Profiles>("setup", "profiles", "Aircraft Profiles", "settings.nav.profiles", "settings/profiles"),
            Page<NotificationSettings>("setup", "notifications", "Notifications", "settings.nav.notifications", "settings/notifications"),
        ]),
        new("beforeFlight", "Before Flight",
        [
            Page<AppSettings>("before-flight", "ofp", "Flight Plan (OFP)", "settings.nav.beforeFlight.ofp", "", "ofp"),
            // "Display & Flight Data" before rc.20: its old address lands here.
            Page<AppSettings>("before-flight", "loadsheet", "Loadsheet & Fuel", "settings.nav.beforeFlight.loadsheet", "settings/app", "loadsheet"),
            Page<SpeechSettings>("before-flight", "company", "Duty Day & Company", "settings.nav.beforeFlight.company", "settings/speech/company", "company", "speech"),
            Speech("before-flight", "techlog", "techlog", "Tech Log & Logbook"),
        ]),
        new("gsx", "Ground Services",
        [
            // The live status panel, the operators and the connection (three pages before B3).
            GsxPage("link", "GSX Link & Operators", "settings.nav.gsx.link", "status", "operators", "connection"),
            Gsx("departure", "Departure Services"),
            Gsx("refuel", "Refuel & Boarding"),
            GsxPage("doors", "Doors, Jetway & Equipment", "settings.nav.gsx.doorsEquipment", "doors", "equipment"),
            GsxPage("deicing", "De-icing & GSX Questions", "settings.nav.gsx.deicing", "questions"),
            Gsx("pushback", "Pushback"),
            Gsx("arrival", "Arrival"),
            // The master switch for every ground-service voice (2026-11-14) and the First
            // Officer's advisories; a crew's own switches are on that crew's page.
            GsxPage("voices", "Ground Voices & Questions", "settings.nav.gsx.voicesQuestions", "voices"),
        ]),
        new("flightDeck", "Flight Deck",
        [
            // "Callouts & Placards" before rc.20 is three pages (B4); its old address is Callouts.
            SpeechPage("flight-deck", "callouts", "Callouts", "settings.nav.flightDeck.callouts", "callouts"),
            Page<SpeechSettings>("flight-deck", "placards", "Placards, Limits & Approach Gates", "settings.nav.flightDeck.placards", "", "placards", "speech"),
            Page<SpeechSettings>("flight-deck", "flow", "Flow Monitor", "settings.nav.flightDeck.flow", "", "flow", "speech"),
            Page<AppSettings>("flight-deck", "checklists", "Checklists", "appSettings.checklists.title", "", "checklists"),
            // The briefing cards of "Briefings & LLM"; the cards that need the model are the LLM page.
            SpeechPage("flight-deck", "briefings", "Briefings", "settings.nav.flightDeck.briefings", "briefing"),
            Speech("flight-deck", "abnormals", "abnormals", "Abnormals & Drills"),
            SpeechPage("flight-deck", "mcdu", "MCDU & FO Duties", "settings.nav.flightDeck.mcdu", "mcdu"),
            Speech("flight-deck", "sterile", "sterile", "Sterile Cockpit"),
            // Reserved for the app's own nose-wheel steering (C2): every field greyed out.
            Page<SteeringSettings>("flight-deck", "steering", "Steering", "settings.nav.flightDeck.steering", ""),
        ]),
        new("radio", "Radio & ATC",
        [
            // SayIntentions is four pages here, and no page is named only "SayIntentions" (B5).
            SpeechPage("radio", "link", "SayIntentions Link", "settings.nav.radio.link", "sayIntentions"),
            Page<SpeechSettings>("radio", "handover", "Hand-over & Check-in", "settings.nav.radio.handover", "", "handover", "speech"),
            Page<SpeechSettings>("radio", "fo-radio", "First Officer on the Radio", "settings.nav.radio.foRadio", "", "foRadios", "speech"),
            // The SayIntentions weather card and the weather sources (from the Setup page, B2).
            Page<SetupSettings>("radio", "weather", "Weather", "settings.nav.radio.weather", "", "weather"),
        ]),
        new("voiceCrew", "Voice & Crew",
        [
            // The live status panel, the general cards and the persona (three pages before B3).
            SpeechPage("crew", "first-officer", "First Officer", "settings.nav.voiceCrew.firstOfficer", "status", "general", "persona"),
            SpeechPage("crew", "listening", "Listening & Push-to-Talk", "settings.nav.voiceCrew.listening", "listening"),
            // Who sounds like what, then one tab for each provider (settings/crew/voices/{tab}).
            SpeechPage("crew", "voices", "Voices", "settings.nav.speech.voices", "voices", "providers"),
            Speech("crew", "cabin", "cabin", "Cabin Crew"),
            // The card "Cabin Wording" of the Cabin Crew page: 22 sentences (no old address).
            Page<SpeechSettings>("crew", "cabin-wording", "Cabin Wording", "settings.nav.voiceCrew.cabinWording", "", "cabinWording", "speech"),
            Speech("crew", "ground-crew", "groundCrew", "Ground Crew"),
        ]),
        new("llm", "Language Model (LLM)",
        [
            // The server and the model, then one card for each feature that uses the model.
            Page<SpeechSettings>("llm", "model", "Language Model (LLM)", "settings.nav.llm", "", "llm", "speech"),
        ]),
        new("devices", "Audio, Screen & Hardware",
        [
            // One page for each device family (B6). Audio: the live status, the volume control,
            // the cards of CoreAudio, VoiceMeeter and the remote mixer (VoicemeeterBridge on
            // another PC, 2026-10-10), the housekeeping. Each old address lands on the page.
            Page<AudioSettings>("hardware", "audio", "Audio Control", "settings.nav.audio", "settings/audio/status", "status", "audio")
                with { Blocks = ["status", "general", "coreaudio", "voicemeeter", "mixer", "advanced"] },
            // Screen & FOV (2026-10-28): the pilot's physical screens, the one-button cameras.cfg
            // rewrite, and the Multi Window / ChasePlane read-outs.
            Page<DisplaySettings>("hardware", "screen", "Screen & FOV", "settings.nav.display", "settings/display/displays", "displays")
                with { Blocks = ["displays", "apply", "multiwindow", "chaseplane"] },
            // Cockpit switches (2026-10-24): the Stream Deck's Korry buttons, toggles and knobs;
            // and the vJoy relay for the camera views (from the Setup page, B2 / B6).
            Page<CockpitSettings>("hardware", "cockpit", "Cockpit Switches & Camera Views", "settings.nav.hardware.cockpit", "settings/cockpit"),
            // The Skalarki Profiler link behind the PANELS diagnostics page (2026-10-27). Its
            // address did not move.
            Page<SkalarkiSettings>("hardware", "skalarki", "Skalarki Panels", "settings.nav.hardware.skalarki", "settings/hardware/skalarki"),
        ]),
        new("diagnosticsLogs", "Diagnostics & Logs",
        [
            Page<Logs>("diagnostics", "logs", "Logs & Export", "settings.nav.diagnosticsLogs.logs", "settings/logs"),
            // The ECAM diagnostics pages' knobs (ADR-0016) and the steering probe.
            Page<DiagnosticsSettings>("diagnostics", "pages", "Diagnostics Pages", "settings.nav.diagnosticsLogs.pages", "settings/diagnostics"),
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

    /// <summary>The Setup component: Connections first.</summary>
    public static readonly SettingsNavItem[] SetupSections = PagesOf<SetupSettings>();

    /// <summary>The flight-data component (AppSettings). Its "units" section is not a page: it
    /// is the lower half of Appearance &amp; Units.</summary>
    public static readonly SettingsNavItem[] FlightDataSections = PagesOf<AppSettings>();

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
            ["gsx"] = "settings/ground/link",
            ["speech"] = "settings/crew/first-officer",
            ["audio"] = "settings/hardware/audio",
            ["profiles"] = "settings/setup/profiles",
            ["logs"] = "settings/diagnostics/logs",
            ["settings/gsx"] = "settings/ground/link",
            ["settings/speech"] = "settings/crew/first-officer",
            ["settings/audio"] = "settings/hardware/audio",
            // The vJoy relay had its own page from B2 to B5 (never in a release).
            ["settings/hardware/vjoy"] = "settings/hardware/cockpit",
            ["settings/display"] = "settings/hardware/screen",
            ["settings/hardware"] = "settings/hardware/skalarki",
            // The old "crew" and "elevenlabs" sections (manual, bookmarks, 2026-10-12).
            ["settings/speech/crew"] = "settings/crew/voices",
            ["settings/speech/elevenlabs"] = "settings/crew/voices/elevenlabs",
        };
        foreach (var item in Groups.SelectMany(group => group.Items))
        {
            if (item.OldHref.Length > 0 && !item.OldHref.Equals(item.Href, StringComparison.OrdinalIgnoreCase))
            {
                moved[item.OldHref] = item.Href;
            }

            // A page that shows more than one old section takes the old address of each.
            var oldRoot = item.OldHref.Contains('/', StringComparison.Ordinal) ? item.OldHref[..item.OldHref.LastIndexOf('/')] : "";
            foreach (var block in item.Blocks.Skip(1))
            {
                moved[oldRoot + "/" + block] = item.Href;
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

    /// <summary>The roots whose unknown sub-paths land on the root's landing page: the old
    /// page roots (settings/speech/no-such-section showed Status before, and still does) and
    /// the roots of the groups (settings/crew/no-such-page opens the group's first page).</summary>
    private static readonly string[] OldRoots =
    [
        "settings/gsx", "settings/speech", "settings/audio", "settings/display",
        .. Groups.Select(group => group.Items[0].Href[..group.Items[0].Href.IndexOf('/', "settings/".Length)]).Distinct(),
    ];

    /// <summary>Base-relative path with query and fragment cut off, and no outer slashes.</summary>
    public static string NormalizePath(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var cut = relativePath.IndexOfAny(['?', '#']);
        return (cut >= 0 ? relativePath[..cut] : relativePath).Trim('/');
    }

    /// <summary>The setting that an address of the settings search names
    /// (<c>settings/llm/model?find=BriefingOptions.LlmModel</c>), or null. Only letters, digits
    /// and dots: the name goes to the browser as a part of a selector.</summary>
    public static string? FindSetting(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var prefix = SettingsSearch.FindParameter + "=";
        var query = relativePath.IndexOf('?');
        if (query < 0)
        {
            return null;
        }

        var end = relativePath.IndexOf('#', query);
        foreach (var part in relativePath[(query + 1)..(end < 0 ? relativePath.Length : end)].Split('&'))
        {
            if (part.StartsWith(prefix, StringComparison.Ordinal))
            {
                var name = Uri.UnescapeDataString(part[prefix.Length..]);
                return name.Length is > 0 and <= 120 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? name : null;
            }
        }

        return null;
    }

    /// <summary>The address without its <c>find</c> part (other parts stay).</summary>
    public static string WithoutFind(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var query = relativePath.IndexOf('?');
        if (query < 0)
        {
            return relativePath;
        }

        var end = relativePath.IndexOf('#', query);
        var fragment = end < 0 ? "" : relativePath[end..];
        var kept = relativePath[(query + 1)..(end < 0 ? relativePath.Length : end)].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith(SettingsSearch.FindParameter + "=", StringComparison.Ordinal))
            .ToArray();
        return relativePath[..query] + (kept.Length > 0 ? "?" + string.Join('&', kept) : "") + fragment;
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
        => AllItems.First(item => item.Component == typeof(TComponent) && (section is null || item.Renders(section))).Href;

    /// <summary>
    /// True when a many-page component shows <paramref name="block"/> (a section of the old
    /// layout) for the <c>Section</c> value <paramref name="requested"/>. The value names a
    /// page: the page shows all its blocks. It can also name one block of a page: then only
    /// that block shows. An unknown or missing value is the first page.
    /// </summary>
    public static bool ShowsBlock(IReadOnlyList<SettingsNavItem> sections, string? requested, string block)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(block);
        var page = sections.FirstOrDefault(s => string.Equals(s.Section, requested, StringComparison.OrdinalIgnoreCase));
        if (page is not null)
        {
            return page.Renders(block);
        }

        return requested is not null && sections.Any(s => s.Renders(requested))
            ? string.Equals(requested, block, StringComparison.OrdinalIgnoreCase)
            : sections[0].Renders(block);
    }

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
