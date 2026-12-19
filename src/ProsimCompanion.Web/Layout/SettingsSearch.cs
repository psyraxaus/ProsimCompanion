using System.Collections.Concurrent;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Localization;
using ProsimCompanion.Web.Components;
using ProsimCompanion.Web.Pages;

namespace ProsimCompanion.Web.Layout;

/// <summary>One thing the settings search can land on: a rail entry, a card of a page, or
/// one setting of a card (rc.20, B7).</summary>
/// <param name="Group">The rail group.</param>
/// <param name="Item">The rail page, or null for the group's own entry.</param>
/// <param name="Title">What to show: the card title, else the rail label.</param>
/// <param name="Href">Where to go.</param>
/// <param name="Haystack">Every text of the card (or the label), lower-cased, for matching.</param>
/// <param name="IsNavLabel">True for the rail entry itself (ranked above a card hit).</param>
/// <param name="Field">For one setting: its name (<c>BriefingOptions.LlmModel</c>), which the
/// address carries as <c>?find=</c> so the page opens its card and marks the field.</param>
/// <param name="Names">The title and the old names of the entry (lower-cased): a word here
/// ranks as a hit on the name, so a setting is found by the label it had before a rename.</param>
public sealed record SettingsSearchEntry(
    SettingsNavGroup Group,
    SettingsNavItem? Item,
    string Title,
    string Href,
    string Haystack,
    bool IsNavLabel,
    string? Field = null,
    string Names = "");

/// <summary>
/// The settings rail search (hub-usability pass, issue #199): data-driven over the language
/// pack. Every page's pack file is one root (<c>speechSettings</c>, <c>gsxSettings</c>, …)
/// and every second-level block of it is one card (<c>speechSettings.callouts.*</c>), so the
/// index is the pack's own texts — labels, hints, the "more" paragraphs — attributed to the
/// rail item that renders the block. A block whose name is not a section key is mapped in
/// <see cref="BlockSections"/>; a source-scanning test keeps that table honest against the
/// Razor pages' <c>CurrentSection == "…"</c> branches. No markup is parsed at runtime.
/// <para>
/// Since rc.20 (B7) the index also has one entry for each setting: every property with an
/// <c>[OptionField]</c> description, by its label, hint and "More" text and by its old names
/// (<see cref="Aliases"/>). Its place is the place of its texts (<see cref="Locate"/>, with
/// the longest id prefix that the tables name), or the one <see cref="FieldPlaces"/> gives
/// it. A test reads the Razor pages and fails for a setting that the index puts on another
/// page than the one that shows it.
/// </para>
/// </summary>
public static class SettingsSearch
{
    /// <summary>Pack root → the component that renders its texts, and the one section of it
    /// for a root that belongs to a single section. A component with several pages resolves
    /// the page per block; a one-page component lands on its page. The rail place comes from
    /// <see cref="SettingsNav"/>, so a page that moves on the rail needs no change here.</summary>
    public static readonly IReadOnlyList<(string Root, Type Component, string? Section)> Roots =
    [
        ("setup", typeof(SetupSettings), null),
        ("gsxSettings", typeof(GsxSettings), null),
        ("speechSettings", typeof(SpeechSettings), null),
        ("speechStatus", typeof(SpeechSettings), "status"),
        ("flightDeck", typeof(SpeechSettings), null),
        ("languageModel", typeof(SpeechSettings), "llm"),
        ("audioSettings", typeof(AudioSettings), null),
        ("cockpit", typeof(CockpitSettings), null),
        ("display", typeof(DisplaySettings), null),
        ("skalarkiSettings", typeof(SkalarkiSettings), null),
        ("appSettings", typeof(AppSettings), null),
        ("appearance", typeof(AppearanceSettings), null),
        ("notifications", typeof(NotificationSettings), null),
        ("profiles", typeof(Profiles), null),
        ("flightPhase", typeof(FlightPhaseSettings), null),
        ("logs", typeof(Logs), null),
        ("diagnostics", typeof(DiagnosticsSettings), null),
    ];

    /// <summary>The name of the address part and of the cascading value that carry the
    /// setting to open and mark: <c>settings/llm/model?find=BriefingOptions.LlmModel</c>.</summary>
    public const string FindParameter = "find";

    /// <summary>Pack blocks whose name is not the section that renders them
    /// (<c>root.block</c> → section key). Blocks named after their section need no entry.
    /// A longer id (<c>root.block.card</c>, <c>root.block.card.field</c>) is its own entry when
    /// that card or field is on another page than its block; the longest entry wins.</summary>
    public static readonly IReadOnlyDictionary<string, string> BlockSections = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Setup (SetupSettings.razor): blocks not named here are on Connections
        ["setup.streamDeck"] = "web",
        ["setup.wake"] = "web",
        // Flight data (AppSettings.razor)
        ["appSettings.loadsheets"] = "loadsheet",
        ["appSettings.fuelDecision"] = "loadsheet",
        ["appSettings.diversion"] = "ofp",
        ["appSettings.restart"] = "ofp",
        ["appSettings.aircraftLimits"] = "placards",
        // Voice First Officer (SpeechSettings.razor)
        ["speechSettings.techLog"] = "techlog",
        ["speechSettings.smallTalk"] = "llm",
        // Cards and fields that are on another page than their block (B3 to B5).
        ["speechSettings.briefing.llm"] = "llm",
        ["speechSettings.briefing.ask"] = "llm",
        ["speechSettings.briefing.regionFacts"] = "llm",
        ["speechSettings.briefing.wol"] = "llm",
        ["speechSettings.briefing.verify"] = "llm",
        ["speechSettings.listening.intentTier"] = "llm",
        ["speechSettings.company.debrief.style"] = "llm",
        ["speechSettings.cabin.wording"] = "cabinWording",
        ["appSettings.loadsheets.simbriefAttempts"] = "ofp",
        ["speechSettings.sayIntentions.handover"] = "handover",
        ["speechSettings.sayIntentions.foRadios"] = "foRadios",
        ["speechSettings.sayIntentions.waitForAtc"] = "foRadios",
        ["speechSettings.sayIntentions.weather"] = "weather",
        ["speechSettings.callouts.placards"] = "placards",
        ["speechSettings.callouts.gear"] = "placards",
        ["speechSettings.callouts.advisories"] = "placards",
        ["speechSettings.callouts.gates"] = "placards",
        ["speechSettings.callouts.monitoring"] = "flow",
        // The callout, flow-monitor and weather cards of Flight Deck (flightDeck.json)
        ["flightDeck.takeoff"] = "callouts",
        ["flightDeck.altitude"] = "callouts",
        ["flightDeck.approach"] = "callouts",
        ["flightDeck.names"] = "callouts",
        ["flightDeck.cols"] = "callouts",
        ["flightDeck.checks"] = "flow",
        ["flightDeck.priority"] = "flow",
        ["flightDeck.weather"] = "flow",
        ["speechSettings.foSide"] = "mcdu",
        ["speechSettings.scenario"] = "abnormals",
        ["speechSettings.devices"] = "listening",
        ["speechSettings.binding"] = "listening",
        ["speechSettings.capture"] = "listening",
        ["speechSettings.scan"] = "listening",
        ["speechSettings.voiceNotes"] = "voices",
        // Ground Services (GsxSettings.razor)
        ["gsxSettings.jetway"] = "doors",
        ["gsxSettings.automation"] = "departure",
        ["gsxSettings.coldDark"] = "departure",
        ["gsxSettings.serviceOrder"] = "departure",
        ["gsxSettings.simbrief"] = "ofp",
        ["gsxSettings.boarding"] = "refuel",
        ["gsxSettings.passengers"] = "refuel",
        ["gsxSettings.beaconDelays"] = "pushback",
        ["gsxSettings.pushbackSteps"] = "pushback",
        ["gsxSettings.voicesFo"] = "voices",
        ["gsxSettings.pushbackDirection"] = "pushback",
        ["gsxSettings.fuelMemory"] = "loadsheet",
        ["gsxSettings.standKnowledge"] = "arrival",
        ["gsxSettings.hubs"] = "operators",
        ["gsxSettings.deice"] = "questions",
        ["gsxSettings.activation"] = "connection",
        ["gsxSettings.constraint"] = "connection",
        ["gsxSettings.timeouts"] = "connection",
        ["gsxSettings.stage"] = "status",
        ["gsxSettings.arrivalGate"] = "status",
        ["gsxSettings.departureBoard"] = "status",
        ["gsxSettings.deiceStatus"] = "status",
        ["gsxSettings.captainsQuestions"] = "status",
        ["gsxSettings.diagnostics"] = "status",
        ["gsxSettings.services"] = "status",
        ["gsxSettings.menu"] = "status",
        ["gsxSettings.decisions"] = "status",
        ["gsxSettings.commands"] = "status",
        ["gsxSettings.menuCard"] = "status",
        // Audio Control (AudioSettings.razor)
        ["audioSettings.coreAudio"] = "coreaudio",
        ["audioSettings.voiceMeeter"] = "voicemeeter",
        ["audioSettings.housekeeping"] = "advanced",
        ["audioSettings.remoteMixer"] = "mixer",
        // Screen & FOV (DisplaySettings.razor)
        ["display.roleOptions"] = "displays",
        ["display.row"] = "displays",
        ["display.file"] = "apply",
        ["display.readout"] = "apply",
        ["display.realism"] = "apply",
        ["display.result"] = "apply",
        ["display.multi"] = "multiwindow",
        ["display.cp"] = "chaseplane",
    };

    /// <summary>Pack blocks that another component renders than the one of their root (rc.20,
    /// B2): a card that moved keeps its texts where they were, so no translation moves.</summary>
    public static readonly IReadOnlyDictionary<string, Type> BlockComponents = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        // The unit and Flight Status cards are the lower half of Appearance & Units.
        ["appSettings.display"] = typeof(AppearanceSettings),
        // The vJoy relay card is on the page of the cockpit switches (B6).
        ["setup.inputRelay"] = typeof(CockpitSettings),
        ["appSettings.flightStatus"] = typeof(AppearanceSettings),
        // The SayIntentions weather card is with the weather sources (B5).
        ["speechSettings.sayIntentions.weather"] = typeof(SetupSettings),
        // The SimBrief and fuel-memory cards of the Ground Services pages are on Before Flight.
        // The wind limits are a card of the placards page (B4); the steering page is its own component.
        ["appSettings.aircraftLimits"] = typeof(SpeechSettings),
        ["flightDeck.steering"] = typeof(SteeringSettings),
        ["gsxSettings.simbrief"] = typeof(AppSettings),
        ["gsxSettings.fuelMemory"] = typeof(AppSettings),
    };

    /// <summary>The provider tab of a block of the Voices page: the address of a hit there is
    /// the page's address and the tab.</summary>
    public static readonly IReadOnlyDictionary<string, string> BlockTabs = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["speechSettings.providers.kokoro"] = "kokoro",
        ["speechSettings.providers.elevenLabs"] = "elevenlabs",
        ["speechSettings.providers.google"] = "google",
        ["speechSettings.providers.windows"] = "windows",
        ["speechSettings.providers.cache"] = "windows",
    };

    /// <summary>A setting whose texts do not say where it is (a shared label, a text in a
    /// block of another page): its name → a pack id that <see cref="Locate"/> puts on the
    /// right page. SettingsFieldSearchTests names each setting that needs a line here.</summary>
    public static readonly IReadOnlyDictionary<string, string> FieldPlaces = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // The shared label "Enabled" (speechSettings.common.enabled): the card says which one.
        ["CabinOptions.Enabled"] = "speechSettings.cabin",
        ["CompanyOptions.Enabled"] = "speechSettings.company",
        ["DebriefOptions.Enabled"] = "speechSettings.company.debrief",
        ["TechLogOptions.Enabled"] = "speechSettings.techLog",
        ["LogbookOptions.Enabled"] = "speechSettings.techLog.logbook",
        ["PlacardAdvisoryOptions.Enabled"] = "speechSettings.callouts.advisories",
        ["SayIntentionsOptions.WeatherEnabled"] = "speechSettings.sayIntentions.weather",
        // Other shared labels
        ["GrossErrorCheckOptions.VSpeedToleranceKt"] = "speechSettings.callouts.monitoring",
        ["ReadbackOptions.VSpeedToleranceKt"] = "speechSettings.callouts.monitoring",
        ["GroundCrewOptions.CallOnCateringComplete"] = "speechSettings.groundCrew",
        ["GroundCrewOptions.CateringCompleteText"] = "speechSettings.groundCrew",
        ["GroundCrewOptions.HailReplyText"] = "speechSettings.groundCrew",
        ["SpeechOptions.KokoroModel"] = "speechSettings.providers.kokoro",
        ["BriefingOptions.LlmModel"] = "languageModel.server",
        // Its texts are with the gear placards; the field is with the other flow checks (B4).
        ["FlowMonitorOptions.GearUpAboveAglFt"] = "flightDeck.checks",
    };

    /// <summary>Settings that a page shows but that are no hit of their own (a line of a table
    /// that has the name of its row, not of the setting).</summary>
    public static readonly IReadOnlySet<string> NotASearchHit = new HashSet<string>(StringComparer.Ordinal)
    {
        // The rows of the switch table, of the camera view table and of the screen table:
        // the card is the hit.
        "CockpitSwitchRow.Id", "CockpitSwitchRow.Name", "CockpitSwitchRow.UpperLegend", "CockpitSwitchRow.LowerLegend",
        "CockpitSwitchRow.UpperIndicator", "CockpitSwitchRow.LowerIndicator", "CockpitSwitchRow.LowerLitAtZero",
        "CockpitSwitchRow.ShowUnlitLegend",
        "InputViewButton.Name", "InputViewButton.Button",
        "DisplayEntry.Name", "DisplayEntry.Role", "DisplayEntry.DiagonalInches", "DisplayEntry.AspectWidth",
        "DisplayEntry.AspectHeight", "DisplayEntry.DistanceMetres", "DisplayEntry.YawDegrees", "DisplayEntry.CentreAboveEyeMetres",
        // The remote mixer of before the agents (one host): no page shows these three; the
        // page shows the same fields of each agent.
        "MixerOptions.Host", "MixerOptions.Port", "MixerOptions.Token",
    };

    /// <summary>Old names: a setting (by its name), a card (by its pack id) or a rail page (by
    /// its address) is found by the name it had before a rename. English: the old names were
    /// the English labels of the manual and of the forum posts.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Aliases = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        // Pages (rc.20, B1 to B6)
        ["settings/flight-deck/callouts"] = ["Callouts & Placards"],
        ["settings/flight-deck/placards"] = ["Callouts & Placards", "Aircraft limits"],
        ["settings/flight-deck/briefings"] = ["Briefings & LLM"],
        ["settings/llm/model"] = ["Briefings & LLM", "LLM Styling"],
        ["settings/flight-deck/mcdu"] = ["MCDU"],
        ["settings/before-flight/loadsheet"] = ["Display & Flight Data"],
        ["settings/before-flight/company"] = ["Company & Debrief"],
        ["settings/radio/link"] = ["SayIntentions"],
        ["settings/hardware/audio"] = ["Audio Control Status", "Remote Mixer", "Housekeeping"],
        ["settings/hardware/cockpit"] = ["Cockpit Switches", "vJoy relay"],
        ["settings/diagnostics/logs"] = ["Logs"],
        ["settings/diagnostics/pages"] = ["Diagnostics"],
        // Cards
        ["speechSettings.sayIntentions"] = ["SayIntentions"],
        ["languageModel.server"] = ["LLM Styling"],
        ["speechSettings.sayIntentions.foRadios"] = ["FO works the radios"],
        ["audioSettings.coreAudio.mappings"] = ["App Mappings"],
        ["audioSettings.coreAudio.blacklist"] = ["Device Blacklist"],
        ["audioSettings.mixer"] = ["Remote Mixer"],
        ["audioSettings.housekeeping"] = ["Housekeeping"],
        // Settings
        ["FoRadiosOptions.Enabled"] = ["FO works the radios"],
    };

    /// <summary>Blocks that are shared wording or choice lists, not a card — never a hit.</summary>
    private static readonly HashSet<string> SkippedBlocks = new(StringComparer.Ordinal)
    {
        "speechSettings.common", "speechSettings.options", "gsxSettings.options", "setup.pageTitle",
        // The three cards that showed crew switches a second time on Ground Services → Voices
        // (removed in rc.20, B3). Their texts stay in the packs until B8.
        "gsxSettings.voicesGround", "gsxSettings.voicesCabin", "gsxSettings.voicesQuestions",
    };

    /// <summary>Builds the index over one language's strings (ids are <c>root.block.rest</c>).</summary>
    public static IReadOnlyList<SettingsSearchEntry> Build(IReadOnlyDictionary<string, string> strings)
    {
        ArgumentNullException.ThrowIfNull(strings);
        var entries = new List<SettingsSearchEntry>();

        // The rail itself: every group and item by its (translated) label.
        foreach (var group in SettingsNav.Groups)
        {
            var groupLabel = Text(strings, group.LabelTextId, group.Label);
            entries.Add(new SettingsSearchEntry(group, null, groupLabel, group.Href, groupLabel.ToLowerInvariant(), true, Names: groupLabel.ToLowerInvariant()));
            foreach (var item in group.Items)
            {
                var own = Text(strings, item.LabelTextId, item.Label);
                var label = item.PrefixTextId is null ? own : $"{Text(strings, item.PrefixTextId, "")} · {own}";
                var names = NamesOf(label, item.Href);
                entries.Add(new SettingsSearchEntry(group, item, label, item.Href, names, true, Names: names));
            }
        }

        // The cards: one entry per pack block, all of its texts as the haystack. A third-level
        // block with a title of its own (speechSettings.callouts.transition) is its own card
        // under the second-level block's rail place, so a nested card is found by its name.
        var cards = new Dictionary<string, (string Block, List<string> Texts)>(StringComparer.Ordinal);
        foreach (var (id, text) in strings)
        {
            var first = id.IndexOf('.');
            var second = first < 0 ? -1 : id.IndexOf('.', first + 1);
            if (second < 0)
            {
                continue;
            }

            var block = id[..second];
            if (SkippedBlocks.Contains(block))
            {
                continue;
            }

            var third = id.IndexOf('.', second + 1);
            var card = third > 0 && strings.ContainsKey(id[..third] + ".title") ? id[..third] : block;
            if (!cards.TryGetValue(card, out var entry))
            {
                entry = (block, []);
                cards[card] = entry;
            }

            entry.Texts.Add(text);
        }

        foreach (var (card, (_, texts)) in cards.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            // By the card's own id: a card that is on another page than its block has a line
            // of its own in the tables (the cabin wording, the cards of the language model).
            if (Locate(card) is not { } location)
            {
                continue;
            }

            var (group, item, href) = location;
            var title = strings.TryGetValue(card + ".title", out var t) && t.Length > 0 ? t
                : strings.TryGetValue(card + ".label", out var l) && l.Length > 0 ? l
                : item is null ? Text(strings, group.LabelTextId, group.Label) : Text(strings, item.LabelTextId, item.Label);
            var names = NamesOf(title, card);
            var haystack = string.Join('\n', texts.Prepend(names)).ToLowerInvariant();
            entries.Add(new SettingsSearchEntry(group, item, title, href, haystack, false, Names: names));
        }

        // The settings: one entry for each described property.
        foreach (var description in DescribedFields.Value)
        {
            var ids = OptionFieldTexts.Resolve(description, strings.ContainsKey);
            if (NotASearchHit.Contains(description.Name) || LocateField(description, ids) is not { } place || !strings.TryGetValue(ids.Label, out var label) || label.Length == 0)
            {
                continue;
            }

            // A shared label ("Enabled", "Model") says nothing alone: the card's name is before it.
            if (FieldPlaces.TryGetValue(description.Name, out var placeId) && strings.TryGetValue(placeId + ".title", out var cardTitle) && cardTitle.Length > 0)
            {
                label = cardTitle + ": " + label;
            }

            var names = NamesOf(label, description.Name);
            var texts = new[] { ids.Hint, ids.More }
                .Select(id => id is not null && strings.TryGetValue(id, out var text) ? text : "")
                .Prepend(names);
            var href = place.Href + "?" + FindParameter + "=" + Uri.EscapeDataString(description.Name);
            entries.Add(new SettingsSearchEntry(place.Group, place.Item, label, href, string.Join('\n', texts).ToLowerInvariant(), false, description.Name, names));
        }

        return entries;
    }

    /// <summary>Every property with an <c>[OptionField]</c> description (the upper bound of a
    /// range is a part of its lower bound's field).</summary>
    private static readonly Lazy<IReadOnlyList<OptionFieldDescription>> DescribedFields = new(() =>
        [.. typeof(OptionFieldAttribute).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsPublic: true })
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .SelectMany(OptionFieldCatalog.Describe)
            .Where(description => description.Kind != FieldKind.RangeUpper)]);

    /// <summary>The described settings, for the tests that hold each to its page.</summary>
    public static IReadOnlyList<OptionFieldDescription> Fields => DescribedFields.Value;

    /// <summary>The title and the old names of an entry, lower-cased.</summary>
    private static string NamesOf(string title, string aliasId)
        => (Aliases.TryGetValue(aliasId, out var old) ? string.Join('\n', old.Prepend(title)) : title).ToLowerInvariant();

    /// <summary>The rail place of one setting: the line <see cref="FieldPlaces"/> has for it,
    /// else the place of the first of its text ids that names a card of a settings page (the
    /// description's own id, then its hint, then its label: a shared label such as "Base URL"
    /// names no card).</summary>
    public static (SettingsNavGroup Group, SettingsNavItem? Item, string Href)? LocateField(OptionFieldDescription description, OptionFieldTextIds ids)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(ids);
        var candidates = FieldPlaces.TryGetValue(description.Name, out var given)
            ? [given]
            : new[] { description.TextId, ids.Hint, ids.Label };
        foreach (var id in candidates)
        {
            if (string.IsNullOrEmpty(id) || BlockOf(id) is not { } block || SkippedBlocks.Contains(block) || Locate(id) is not { } place)
            {
                continue;
            }

            return LongestPrefix(BlockTabs, id) is { } tab ? (place.Group, place.Item, place.Href + "/" + tab) : place;
        }

        return null;
    }

    /// <summary><c>root.block</c> of a pack id, or null for an id with one part.</summary>
    private static string? BlockOf(string id)
    {
        var first = id.IndexOf('.');
        if (first < 0)
        {
            return null;
        }

        var second = id.IndexOf('.', first + 1);
        return second < 0 ? id : id[..second];
    }

    /// <summary>The value of the longest prefix of <paramref name="id"/> (whole parts, two or
    /// more) that <paramref name="table"/> names.</summary>
    private static TValue? LongestPrefix<TValue>(IReadOnlyDictionary<string, TValue> table, string id)
        where TValue : class
    {
        for (var end = id.Length; end > 0; end = id.LastIndexOf('.', end - 1))
        {
            if (table.TryGetValue(id[..end], out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>The rail location of a pack block, card or text id, or null for a root that is
    /// not a settings page.</summary>
    public static (SettingsNavGroup Group, SettingsNavItem? Item, string Href)? Locate(string block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var dot = block.IndexOf('.');
        var root = dot < 0 ? block : block[..dot];
        var next = dot < 0 ? -1 : block.IndexOf('.', dot + 1);
        var name = dot < 0 ? "" : next < 0 ? block[(dot + 1)..] : block[(dot + 1)..next];
        var entry = Roots.FirstOrDefault(r => r.Root.Equals(root, StringComparison.Ordinal));
        if (entry.Root is null)
        {
            return null;
        }

        // The pages of the component, in the component's own order (its landing section first).
        var component = LongestPrefix(BlockComponents, block) ?? entry.Component;
        var pages = SettingsNav.AllItems.Where(i => i.Component == component)
            .OrderBy(i => i.Section == "status" ? 0 : 1)
            .ToList();

        // The root's own section, else the mapped section, else a block named after its
        // section (case-insensitive); a block that names no section lands on the first page.
        var section = entry.Section ?? LongestPrefix(BlockSections, block) ?? name;
        var page = pages.FirstOrDefault(i => i.Renders(section)) ?? pages[0];
        var group = SettingsNav.Groups.First(g => g.Items.Contains(page));
        return (group, page, page.Href);
    }

    /// <summary>The entries matching every word of <paramref name="query"/>, rail labels and
    /// card titles first, at most <paramref name="max"/>.</summary>
    public static IReadOnlyList<SettingsSearchEntry> Find(IReadOnlyList<SettingsSearchEntry> index, string? query, int max = 12)
    {
        ArgumentNullException.ThrowIfNull(index);
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant())
            .ToArray();
        if (words.Length == 0 || words.All(w => w.Length < 2))
        {
            return [];
        }

        var hits = new List<(SettingsSearchEntry Entry, int Rank)>();
        foreach (var entry in index)
        {
            if (!words.All(w => entry.Haystack.Contains(w, StringComparison.Ordinal)))
            {
                continue;
            }

            // A rail page first; then a setting by its name (or an old name); then a card by
            // its name; then a setting by its hint; last a card by any text of it.
            var named = words.All(w => entry.Names.Contains(w, StringComparison.Ordinal));
            var rank = entry.IsNavLabel ? 0
                : entry.Field is not null ? (named ? 1 : 3)
                : named ? 2 : 4;
            hits.Add((entry, rank));
        }

        return [.. hits
            .OrderBy(h => h.Rank)
            .ThenBy(h => Array.IndexOf(SettingsNav.Groups, h.Entry.Group))
            .ThenBy(h => h.Entry.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(h => h.Entry)
            .DistinctBy(e => (e.Href, e.Title))
            .Take(max)];
    }

    private static string Text(IReadOnlyDictionary<string, string> strings, string id, string fallback)
        => strings.TryGetValue(id, out var text) && text.Length > 0 ? text : fallback;
}

/// <summary>
/// The per-language search index, built on first use from the English pack overlaid with the
/// language's own strings (a missing translation stays findable by its English words) and
/// kept until the catalogue rescans.
/// </summary>
public sealed class SettingsSearchService
{
    private readonly LanguagePackCatalog _catalog;
    private readonly ConcurrentDictionary<(string Code, LanguagePack? Pack), IReadOnlyList<SettingsSearchEntry>> _indexes = new();

    public SettingsSearchService(LanguagePackCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
    }

    /// <summary>The matches for <paramref name="query"/> in <paramref name="languageCode"/>.</summary>
    public IReadOnlyList<SettingsSearchEntry> Find(string languageCode, string? query, int max = 12)
    {
        ArgumentNullException.ThrowIfNull(languageCode);
        var pack = _catalog.Find(languageCode);
        var index = _indexes.GetOrAdd((languageCode, pack), _ => SettingsSearch.Build(Merged(pack)));
        return SettingsSearch.Find(index, query, max);
    }

    private IReadOnlyDictionary<string, string> Merged(LanguagePack? pack)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_catalog.Find(LanguagePackCatalog.DefaultCode) is { } english)
        {
            foreach (var (id, text) in english.Strings)
            {
                merged[id] = text;
            }
        }

        if (pack is not null)
        {
            foreach (var (id, text) in pack.Strings)
            {
                merged[id] = text;
            }
        }

        return merged;
    }
}
