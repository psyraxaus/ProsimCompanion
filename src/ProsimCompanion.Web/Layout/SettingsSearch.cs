using System.Collections.Concurrent;
using ProsimCompanion.Core.Localization;
using ProsimCompanion.Web.Pages;

namespace ProsimCompanion.Web.Layout;

/// <summary>One thing the settings search can land on: a rail entry, or a card of a page.</summary>
/// <param name="Group">The rail group.</param>
/// <param name="Item">The rail page, or null for the group's own entry.</param>
/// <param name="Title">What to show: the card title, else the rail label.</param>
/// <param name="Href">Where to go.</param>
/// <param name="Haystack">Every text of the card (or the label), lower-cased, for matching.</param>
/// <param name="IsNavLabel">True for the rail entry itself (ranked above a card hit).</param>
public sealed record SettingsSearchEntry(
    SettingsNavGroup Group,
    SettingsNavItem? Item,
    string Title,
    string Href,
    string Haystack,
    bool IsNavLabel);

/// <summary>
/// The settings rail search (hub-usability pass, issue #199): data-driven over the language
/// pack. Every page's pack file is one root (<c>speechSettings</c>, <c>gsxSettings</c>, …)
/// and every second-level block of it is one card (<c>speechSettings.callouts.*</c>), so the
/// index is the pack's own texts — labels, hints, the "more" paragraphs — attributed to the
/// rail item that renders the block. A block whose name is not a section key is mapped in
/// <see cref="BlockSections"/>; a source-scanning test keeps that table honest against the
/// Razor pages' <c>CurrentSection == "…"</c> branches. No markup is parsed at runtime.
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

    /// <summary>Pack blocks whose name is not the section that renders them
    /// (<c>root.block</c> → section key). Blocks named after their section need no entry.</summary>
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
        // The SimBrief and fuel-memory cards of the Ground Services pages are on Before Flight.
        // The wind limits are a card of the placards page (B4); the steering page is its own component.
        ["appSettings.aircraftLimits"] = typeof(SpeechSettings),
        ["flightDeck.steering"] = typeof(SteeringSettings),
        ["gsxSettings.simbrief"] = typeof(AppSettings),
        ["gsxSettings.fuelMemory"] = typeof(AppSettings),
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
            entries.Add(new SettingsSearchEntry(group, null, groupLabel, group.Href, groupLabel.ToLowerInvariant(), true));
            foreach (var item in group.Items)
            {
                var own = Text(strings, item.LabelTextId, item.Label);
                var label = item.PrefixTextId is null ? own : $"{Text(strings, item.PrefixTextId, "")} · {own}";
                entries.Add(new SettingsSearchEntry(group, item, label, item.Href, label.ToLowerInvariant(), true));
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

        foreach (var (card, (block, texts)) in cards.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (Locate(block) is not { } location)
            {
                continue;
            }

            var (group, item, href) = location;
            var title = strings.TryGetValue(card + ".title", out var t) && t.Length > 0 ? t
                : strings.TryGetValue(card + ".label", out var l) && l.Length > 0 ? l
                : item is null ? Text(strings, group.LabelTextId, group.Label) : Text(strings, item.LabelTextId, item.Label);
            var haystack = string.Join('\n', texts.Prepend(title)).ToLowerInvariant();
            entries.Add(new SettingsSearchEntry(group, item, title, href, haystack, false));
        }

        return entries;
    }

    /// <summary>The rail location of a pack block, or null for a root that is not a settings page.</summary>
    public static (SettingsNavGroup Group, SettingsNavItem? Item, string Href)? Locate(string block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var dot = block.IndexOf('.');
        var root = dot < 0 ? block : block[..dot];
        var name = dot < 0 ? "" : block[(dot + 1)..];
        var entry = Roots.FirstOrDefault(r => r.Root.Equals(root, StringComparison.Ordinal));
        if (entry.Root is null)
        {
            return null;
        }

        // The pages of the component, in the component's own order (its landing section first).
        var component = BlockComponents.TryGetValue(block, out var moved) ? moved : entry.Component;
        var pages = SettingsNav.AllItems.Where(i => i.Component == component)
            .OrderBy(i => i.Section == "status" ? 0 : 1)
            .ToList();

        // The root's own section, else the mapped section, else a block named after its
        // section (case-insensitive); a block that names no section lands on the first page.
        var section = entry.Section ?? (BlockSections.TryGetValue(block, out var mapped) ? mapped : name);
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

            var title = entry.Title.ToLowerInvariant();
            var rank = entry.IsNavLabel ? 0 : words.All(w => title.Contains(w, StringComparison.Ordinal)) ? 1 : 2;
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
