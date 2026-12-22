using System.Text.RegularExpressions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Localization;
using ProsimCompanion.Web.Components;
using ProsimCompanion.Web.Layout;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The settings rail (nine groups, every page at settings/{group}/{page}, the old addresses
/// redirected: rc.20, B1), the pack-driven rail search and the per-browser card folds
/// (hub-usability pass, issue #199).
/// </summary>
public sealed partial class SettingsHubTests
{
    // ---- SettingsNav: nine groups, every page at settings/{group}/{page} (rc.20, B1) ----

    [Theory]
    [InlineData("settings/crew/first-officer", "voiceCrew", "status")]
    [InlineData("settings/crew/voices/kokoro", "voiceCrew", "voices")]
    [InlineData("settings/crew/cabin-wording", "voiceCrew", "cabinWording")]
    [InlineData("settings/ground/link", "gsx", "status")]
    [InlineData("settings/ground/doors", "gsx", "doors")]
    [InlineData("settings/ground/deicing", "gsx", "questions")]
    [InlineData("settings/flight-deck/callouts", "flightDeck", "callouts")]
    [InlineData("settings/radio/link", "radio", "sayIntentions")]
    [InlineData("settings/radio/handover", "radio", "handover")]
    [InlineData("settings/radio/fo-radio", "radio", "foRadios")]
    [InlineData("settings/flight-deck/mcdu", "flightDeck", "mcdu")]
    [InlineData("settings/crew/ground-crew", "voiceCrew", "groundCrew")]
    [InlineData("settings/before-flight/techlog", "beforeFlight", "techlog")]
    [InlineData("settings/llm/model", "llm", "llm")]
    [InlineData("settings/flight-deck/placards", "flightDeck", "placards")]
    [InlineData("settings/flight-deck/flow", "flightDeck", "flow")]
    [InlineData("settings/flight-deck/briefings", "flightDeck", "briefing")]
    [InlineData("settings/flight-deck/steering", "flightDeck", null)]
    [InlineData("settings/ground/pushback", "gsx", "pushback")]
    [InlineData("settings/hardware/audio", "devices", "status")]
    [InlineData("settings/hardware/screen", "devices", "displays")]
    [InlineData("settings/hardware/skalarki", "devices", null)]
    [InlineData("settings/setup/connections", "setup", "connections")]
    [InlineData("settings/setup/web", "setup", "web")]
    [InlineData("settings/setup/appearance", "setup", null)]
    [InlineData("settings/before-flight/ofp", "beforeFlight", "ofp")]
    [InlineData("settings/before-flight/loadsheet", "beforeFlight", "loadsheet")]
    [InlineData("settings/before-flight/company", "beforeFlight", "company")]
    [InlineData("settings/flight-deck/checklists", "flightDeck", "checklists")]
    [InlineData("settings/radio/weather", "radio", "weather")]
    public void FindPage_GivesTheGroupAndTheSectionOfTheComponent(string path, string group, string? section)
    {
        var page = SettingsNav.FindPage(path);

        Assert.NotNull(page);
        Assert.Equal(group, page.Value.Group.Key);
        Assert.Equal(section, page.Value.Item.Section);
        Assert.Same(page.Value.Group, SettingsNav.GroupFor(path));
    }

    [Fact]
    public void TheHub_AndAnUnknownAddress_AreNoPage()
    {
        Assert.Null(SettingsNav.FindPage("settings"));
        Assert.Null(SettingsNav.GroupFor("settings"));
        Assert.Null(SettingsNav.FindPage("settings/ground"));
        Assert.Null(SettingsNav.FindPage("settings/speech/callouts"));
        Assert.Null(SettingsNav.FindPage("flight"));
    }

    [Fact]
    public void TheRail_IsNineGroups_InTheOrderOfAFlightDay()
    {
        Assert.Equal(
            ["setup", "beforeFlight", "gsx", "flightDeck", "radio", "voiceCrew", "llm", "devices", "diagnosticsLogs"],
            SettingsNav.Groups.Select(g => g.Key));
        Assert.All(SettingsNav.Groups, g => Assert.NotEmpty(g.Items));
        Assert.All(SettingsNav.Groups, g => Assert.Equal(g.Items[0].Href, g.Href));
    }

    [Fact]
    public void EveryPage_HasItsOwnAddress_UnderSettings_AndAComponent()
    {
        var hrefs = SettingsNav.AllItems.Select(i => i.Href).ToList();

        Assert.Equal(hrefs.Count, hrefs.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(SettingsNav.AllItems, i => Assert.Matches("^settings/[a-z-]+/[a-z-]+(/[a-z-]+)?$", i.Href));
        Assert.All(SettingsNav.AllItems, i => Assert.True(typeof(Microsoft.AspNetCore.Components.IComponent).IsAssignableFrom(i.Component), i.Href));
        // One address never lies under another page's address (a tab is a sub-path of its page).
        Assert.DoesNotContain(hrefs, a => hrefs.Any(b => b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>No two lines of one group read the same (naming rule 1 of the layout proposal):
    /// "Status" and "General" of the audio pages carry the page name in the mixed group.</summary>
    [Fact]
    public void NoTwoPagesOfOneGroup_ShowTheSameLabel()
    {
        var english = English().Strings;
        foreach (var group in SettingsNav.Groups)
        {
            var labels = group.Items
                .Select(i => english[i.LabelTextId])
                .ToList();
            Assert.True(labels.Count == labels.Distinct(StringComparer.OrdinalIgnoreCase).Count(), group.Key + ": " + string.Join(", ", labels));
        }
    }

    [Fact]
    public void AComponentWithSeveralPages_ResolvesItsSection_StatusFirst()
    {
        var sections = SettingsNav.SpeechSections.Select(s => s.Section).ToList();

        Assert.Equal(sections.Count, sections.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(19, sections.Count); // B3: 16 old sections on 14 pages; B4: + placards, flow, the briefings page; B5: + hand-over, FO on the radio
        Assert.Equal("status", SettingsNav.ResolveSection(SettingsNav.SpeechSections, null));
        Assert.Equal("status", SettingsNav.ResolveSection(SettingsNav.SpeechSections, "no-such-section"));
        Assert.Equal("callouts", SettingsNav.ResolveSection(SettingsNav.SpeechSections, "CALLOUTS"));
        Assert.Equal("status", SettingsNav.ResolveSection(SettingsNav.GsxSections, null));
        Assert.Equal(8, SettingsNav.GsxSections.Length); // 11 old sections on 8 pages since B3
        Assert.Equal("status", SettingsNav.ResolveSection(SettingsNav.AudioSections, null));
        Assert.Equal("displays", SettingsNav.ResolveSection(SettingsNav.DisplaySections, null));
    }

    [Fact]
    public void APage_CanShowSeveralSectionsOfTheOldLayout()
    {
        // The page shows all its blocks; a block id alone shows only that block (the render tests).
        var gsx = SettingsNav.GsxSections;
        Assert.True(SettingsNav.ShowsBlock(gsx, "status", "status"));
        Assert.True(SettingsNav.ShowsBlock(gsx, "status", "operators"));
        Assert.True(SettingsNav.ShowsBlock(gsx, "status", "connection"));
        Assert.False(SettingsNav.ShowsBlock(gsx, "status", "doors"));
        Assert.True(SettingsNav.ShowsBlock(gsx, "doors", "equipment"));
        Assert.True(SettingsNav.ShowsBlock(gsx, "operators", "operators"));
        Assert.False(SettingsNav.ShowsBlock(gsx, "operators", "status"));
        Assert.True(SettingsNav.ShowsBlock(gsx, null, "status"));
        Assert.True(SettingsNav.ShowsBlock(gsx, "no-such-section", "connection"));

        var speech = SettingsNav.SpeechSections;
        Assert.True(SettingsNav.ShowsBlock(speech, "status", "persona"));
        Assert.True(SettingsNav.ShowsBlock(speech, "voices", "providers"));
        Assert.False(SettingsNav.ShowsBlock(speech, "cabin", "cabinWording"));
        Assert.True(SettingsNav.ShowsBlock(speech, "cabinWording", "cabinWording"));

        // A link to an old section finds the page that shows it.
        Assert.Equal("settings/ground/link", SettingsNav.HrefOf<ProsimCompanion.Web.Pages.GsxSettings>("connection"));
        Assert.Equal("settings/crew/first-officer", SettingsNav.HrefOf<ProsimCompanion.Web.Pages.SpeechSettings>("persona"));
        Assert.Equal("settings/crew/voices", SettingsNav.HrefOf<ProsimCompanion.Web.Pages.SpeechSettings>("providers"));
    }

    /// <summary>The callouts and the flow checks are row types that many blocks of sop share,
    /// so no field description can name one of them. This holds each block to a line on its
    /// page: a new callout or check in SopOptions without a line fails here (rc.20, B4).</summary>
    [Fact]
    public void EveryCalloutAndFlowCheck_HasALineOnItsPage()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", "SpeechSettings.razor"));
        var english = English().Strings;
        var missing = new List<string>();

        void Walk(Type type, string path)
        {
            foreach (var property in type.GetProperties())
            {
                var at = path + "." + property.Name;
                if (typeof(CalloutSetting).IsAssignableFrom(property.PropertyType) || property.PropertyType == typeof(FlowCheckSetting))
                {
                    var line = System.Text.RegularExpressions.Regex.Match(page, @"\(""(?<id>flightDeck\.(?:names|checks)\.\w+)"", " + System.Text.RegularExpressions.Regex.Escape(at) + @"[,)]");
                    if (!line.Success || !english.ContainsKey(line.Groups["id"].Value))
                    {
                        missing.Add(at);
                    }
                }
                else if (property.PropertyType == typeof(FlowMonitorOptions) || property.PropertyType == typeof(SopWeatherOptions))
                {
                    Walk(property.PropertyType, at);
                }
            }
        }

        Walk(typeof(SopOptions), "_sop.Value");

        Assert.True(missing.Count == 0, "No line on Flight Deck for: " + string.Join(", ", missing));
        Assert.Contains("_sop.Value.OneThousandToGo", page, StringComparison.Ordinal);
        Assert.Contains("_sop.Value.AltitudeCallouts[i]", page, StringComparison.Ordinal);
    }

    /// <summary>Audio, Screen &amp; Hardware (B6): one page for each device family, and each
    /// page shows all the blocks of its component.</summary>
    [Fact]
    public void AudioAndScreen_AreOnePageEach_WithAllTheirBlocks()
    {
        var audio = Assert.Single(SettingsNav.AudioSections);
        Assert.Equal("settings/hardware/audio", audio.Href);
        Assert.Equal(["status", "general", "coreaudio", "voicemeeter", "mixer", "advanced"], audio.Blocks);
        var screen = Assert.Single(SettingsNav.DisplaySections);
        Assert.Equal("settings/hardware/screen", screen.Href);
        Assert.Equal(["displays", "apply", "multiwindow", "chaseplane"], screen.Blocks);

        foreach (var block in audio.Blocks!)
        {
            Assert.True(SettingsNav.ShowsBlock(SettingsNav.AudioSections, null, block), block);
            Assert.Equal("settings/hardware/audio", SettingsNav.Redirect("settings/audio/" + block));
        }

        // One block alone, for a test or a link that names it.
        Assert.True(SettingsNav.ShowsBlock(SettingsNav.AudioSections, "mixer", "mixer"));
        Assert.False(SettingsNav.ShowsBlock(SettingsNav.AudioSections, "mixer", "general"));

        // The vJoy relay is a card of the cockpit page, and no page of the Setup component.
        Assert.DoesNotContain(SettingsNav.SetupSections, page => page.Section == "relay");
        var web = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages");
        Assert.Contains("setup.inputRelay.title", File.ReadAllText(Path.Combine(web, "CockpitSettings.razor")), StringComparison.Ordinal);
        Assert.DoesNotContain("inputRelay", File.ReadAllText(Path.Combine(web, "SetupSettings.razor")), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Owner (2026-12-19): each card of the audio page has a real title: no two
    /// cards with one name, no card named only "Mappings", none with a bare "{0}".</summary>
    [Fact]
    public void EveryAudioCard_HasItsOwnTitle()
    {
        var english = English().Strings;
        string[] ids =
        [
            "audioSettings.general.title", "audioSettings.coreAudio.title", "audioSettings.coreAudio.mappings.title",
            "audioSettings.coreAudio.blacklist.title", "audioSettings.voiceMeeter.title", "audioSettings.voiceMeeter.acpMappings",
            "audioSettings.mixer.title", "audioSettings.mixer.agent.title", "audioSettings.mixer.agent.untitled",
            "audioSettings.mixer.mappings.title", "audioSettings.housekeeping.title", "audioSettings.voiceMeeter.rules",
            // The live status cards are on the same page since B6.
            "audioSettings.status.title", "audioSettings.status.appMappings.title", "audioSettings.status.voiceMeeterTargets.title", "audioSettings.remoteMixer.title",
        ];
        var titles = ids.Select(id => english[id]).ToList();

        Assert.Equal(titles.Count, titles.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(titles, title => Assert.True(title.Replace("{0}", "", StringComparison.Ordinal).Trim(' ', '—').Length >= 12, title));
        Assert.All(ids.Where(id => id.Contains(".coreAudio.", StringComparison.Ordinal)), id => Assert.StartsWith("CoreAudio ", english[id], StringComparison.Ordinal));
        Assert.All(ids.Where(id => id.Contains(".voiceMeeter.", StringComparison.Ordinal)), id => Assert.StartsWith("VoiceMeeter ", english[id], StringComparison.Ordinal));
        Assert.All(ids.Where(id => id.Contains(".mixer.", StringComparison.Ordinal)), id => Assert.StartsWith("Remote Mixer ", english[id], StringComparison.Ordinal));

        var page = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", "AudioSettings.razor"));
        Assert.DoesNotMatch(new Regex("<Section Title=\"[^@]"), page); // no title that is not a text of the packs
    }

    /// <summary>The steering page has one real setting since rc.21 (DE: the MSFS high-speed
    /// steering cap). The app's own steering function (C2) is not built: its planned fields
    /// are still greyed out and belong to no setting.</summary>
    [Fact]
    public void TheSteeringPage_HasTheCapSetting_AndThePlannedFieldsStayDisabled()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", "SteeringSettings.razor"));
        var english = English().Strings;

        // rc.22, EC: the switch of rc.21 is a choice of three, with one advanced number.
        Assert.Contains(@"<OptionField Draft=""_o"" For=""o => o.MsfsNosewheelSteering"" />", source, StringComparison.Ordinal);
        Assert.Contains(@"<OptionField Draft=""_o"" For=""o => o.FollowMarginDegrees"" />", source, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(source, "<OptionField ").Count);
        Assert.DoesNotContain("RemoveHighSpeedNosewheelSteering", source, StringComparison.Ordinal);

        // rc.21, DF: the live tile. Nine rows, each with a text; each state of the cap and of
        // the lab has a text; the tile has no input and no button (it only reads).
        Assert.Equal(
            ["tiller", "pedals", "pedalDisconnect", "prosimNosewheel", "msfsRudder", "msfsGear", "groundSpeed", "capMode", "cap", "lab"],
            ProsimCompanion.Web.Pages.SteeringSettings.LiveFields);
        Assert.All(ProsimCompanion.Web.Pages.SteeringSettings.LiveFields, field => Assert.True(english.ContainsKey("flightDeck.steering.live." + field), field));
        Assert.All(
            new[] { "off", "no-sim", "no-value", "no-angle", "armed", "capped", "following", "restore-waits", "foreign-writer", "write-mismatch" },
            state => Assert.True(english.ContainsKey("flightDeck.steering.live.capState." + state), state));
        Assert.All(
            new[] { "off", "ready", "holding", "restore-waits" },
            state => Assert.True(english.ContainsKey("flightDeck.steering.live.labState." + state), state));
        // Tiller and pedals are -1 to +1 with the sign shown (owner, probe flight).
        Assert.Equal("+1.00", 1.0.ToString(ProsimCompanion.Web.Pages.SteeringSettings.SignedFormat, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("-0.25", (-0.25).ToString(ProsimCompanion.Web.Pages.SteeringSettings.SignedFormat, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0.00", 0.0.ToString(ProsimCompanion.Web.Pages.SteeringSettings.SignedFormat, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("-1.00", english["flightDeck.steering.live.hint"], StringComparison.Ordinal);
        // rc.22, EB: the page has one button, "Restore normal steering". It goes through the
        // cap's control (one write with its read-back); the page itself writes nothing. Each
        // outcome of the button and the red banner have a text.
        Assert.Single(Regex.Matches(source, "<button"));
        Assert.Contains(@"@onclick=""RestoreNormal""", source, StringComparison.Ordinal);
        Assert.Contains("_control.RestoreNormalAsync()", source, StringComparison.Ordinal);
        Assert.Contains(@"disabled=""@(!status.CanRestore || _restoring)""", source, StringComparison.Ordinal);
        Assert.All(
            new[] { "button", "hint", "ok", "mismatch", "no-sim", "tug", "failed" },
            text => Assert.True(english.ContainsKey("flightDeck.steering.cap.restore." + text), text));
        Assert.True(english.ContainsKey("flightDeck.steering.cap.fault"));
        Assert.True(english.ContainsKey("layout.footer.steeringLimit"));
        Assert.Single(Regex.Matches(source, "<input "));
        Assert.DoesNotContain("WriteAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SetAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("@bind", source, StringComparison.Ordinal);
        Assert.Contains(@"<input class=""text-input"" type=""text"" disabled", source, StringComparison.Ordinal);
        Assert.Equal(8, ProsimCompanion.Web.Pages.SteeringSettings.PlannedFields.Length);
        Assert.All(ProsimCompanion.Web.Pages.SteeringSettings.PlannedFields, field => Assert.True(english.ContainsKey("flightDeck.steering." + field), field));
    }

    /// <summary>The live status cards above the settings start closed on the two pages that
    /// have them (owner, 2026-12-19); the card of the captain's questions stays open.</summary>
    [Fact]
    public void TheLiveStatusCards_StartFolded_ButNotTheCaptainsQuestions()
    {
        string Source(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot(), "src", "ProsimCompanion.Web", .. parts]));

        Assert.Matches(@"FoldedGroup\)"" Value=""true"" IsFixed=""true"">\s*<GsxStatusPanel />", Source("Pages", "GsxSettings.razor"));
        Assert.Matches(@"FoldedGroup\)"" Value=""true"" IsFixed=""true"">\s*<SpeechStatusPanel />", Source("Pages", "SpeechSettings.razor"));
        Assert.Matches(@"FoldedGroup\)"" Value=""false"" IsFixed=""true"">\s*<Section Title=""@T\[""gsxSettings\.captainsQuestions\.title""\]", Source("Components", "GsxStatusPanel.razor"));
        Assert.Contains("private bool StartsFolded => DefaultFolded || GroupFolded;", Source("Components", "Section.razor"), StringComparison.Ordinal);
        // The body of a card is display:flex: the hidden attribute alone does not hide it.
        Assert.Contains(".section-body[hidden] { display: none; }", Source("wwwroot", "css", "app.css"), StringComparison.Ordinal);
    }

    [Fact]
    public void ThePillarOffNotice_FollowsTheComponent_NotTheGroup()
    {
        Assert.All(SettingsNav.SpeechSections, i => Assert.Equal("speech", i.Pillar));
        Assert.All(SettingsNav.GsxSections, i => Assert.Equal("gsx", i.Pillar));
        Assert.All(SettingsNav.AudioSections, i => Assert.Equal("audio", i.Pillar));
        Assert.Null(SettingsNav.FindPage("settings/hardware/screen")!.Value.Item.Pillar);
        Assert.Null(SettingsNav.FindPage("settings/before-flight/loadsheet")!.Value.Item.Pillar);
        // The speech component's pages are in five groups now; each still says "switched off".
        Assert.Equal("speech", SettingsNav.FindPage("settings/before-flight/company")!.Value.Item.Pillar);
        Assert.Equal("speech", SettingsNav.FindPage("settings/radio/link")!.Value.Item.Pillar);
    }

    // ---- The old addresses (bookmarks, the manual, Stream Deck docs) ----

    [Theory]
    [InlineData("gsx", "settings/ground/link")]
    [InlineData("speech", "settings/crew/first-officer")]
    [InlineData("audio", "settings/hardware/audio")]
    [InlineData("profiles", "settings/setup/profiles")]
    [InlineData("logs", "settings/diagnostics/logs")]
    [InlineData("settings/gsx", "settings/ground/link")]
    [InlineData("settings/gsx/status", "settings/ground/link")]
    [InlineData("settings/gsx/operators", "settings/ground/link")]
    [InlineData("settings/gsx/connection", "settings/ground/link")]
    [InlineData("settings/gsx/equipment", "settings/ground/doors")]
    [InlineData("settings/gsx/questions", "settings/ground/deicing")]
    [InlineData("settings/speech/status", "settings/crew/first-officer")]
    [InlineData("settings/speech/persona", "settings/crew/first-officer")]
    [InlineData("settings/speech/providers", "settings/crew/voices")]
    [InlineData("settings/crew/no-such-page/x", "settings/crew/first-officer")]
    [InlineData("settings/gsx/pushback", "settings/ground/pushback")]
    [InlineData("settings/gsx/voices", "settings/ground/voices")]
    [InlineData("settings/gsx/no-such-section", "settings/ground/link")]
    [InlineData("settings/speech", "settings/crew/first-officer")]
    [InlineData("settings/speech/general", "settings/crew/first-officer")]
    [InlineData("settings/speech/callouts", "settings/flight-deck/callouts")]
    [InlineData("settings/speech/sterile", "settings/flight-deck/sterile")]
    [InlineData("settings/speech/sayIntentions", "settings/radio/link")]
    [InlineData("settings/speech/briefing", "settings/flight-deck/briefings")]
    [InlineData("settings/speech/groundCrew", "settings/crew/ground-crew")]
    [InlineData("settings/speech/company", "settings/before-flight/company")]
    [InlineData("settings/speech/techlog", "settings/before-flight/techlog")]
    [InlineData("settings/speech/providers/kokoro", "settings/crew/voices/kokoro")]
    [InlineData("settings/speech/crew", "settings/crew/voices")]
    [InlineData("settings/speech/elevenlabs", "settings/crew/voices/elevenlabs")]
    [InlineData("settings/speech/no-such-section", "settings/crew/first-officer")]
    [InlineData("settings/audio/mixer", "settings/hardware/audio")]
    [InlineData("settings/audio/status", "settings/hardware/audio")]
    [InlineData("settings/audio", "settings/hardware/audio")]
    [InlineData("settings/display", "settings/hardware/screen")]
    [InlineData("settings/hardware/vjoy", "settings/hardware/cockpit")]
    [InlineData("settings/display/chaseplane", "settings/hardware/screen")]
    [InlineData("settings/cockpit", "settings/hardware/cockpit")]
    [InlineData("settings/hardware", "settings/hardware/skalarki")]
    [InlineData("settings/app", "settings/before-flight/loadsheet")]
    [InlineData("settings/appearance", "settings/setup/appearance")]
    [InlineData("settings/profiles", "settings/setup/profiles")]
    [InlineData("settings/notifications", "settings/setup/notifications")]
    [InlineData("settings/flight-phase", "settings/diagnostics/phase-engine")]
    [InlineData("settings/logs", "settings/diagnostics/logs")]
    [InlineData("settings/diagnostics", "settings/diagnostics/pages")]
    [InlineData("settings/ground", "settings/ground/link")]
    [InlineData("settings/flight-deck", "settings/flight-deck/callouts")]
    [InlineData("settings/llm", "settings/llm/model")]
    [InlineData("settings/no-such-page", "settings")]
    [InlineData("settings/no/such/page", "settings")]
    [InlineData("settings/logs?level=debug", "settings/diagnostics/logs?level=debug")]
    [InlineData("/settings/gsx/doors/#jetway", "settings/ground/doors#jetway")]
    public void Redirect_SendsAnOldAddressToItsPage(string old, string expected)
    {
        Assert.Equal(expected, SettingsNav.Redirect(old));
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("settings/ground/pushback")]
    [InlineData("settings/crew/voices/kokoro")]
    [InlineData("settings/hardware/skalarki")]
    [InlineData("settings/setup/connections?x=1")]
    [InlineData("flight")]
    [InlineData("diagnostics/ecam")]
    public void Redirect_LeavesACurrentAddress_AndANonSettingsAddress_Alone(string path)
    {
        Assert.Null(SettingsNav.Redirect(path));
    }

    /// <summary>The walk over every address the layout before rc.20 had: each page's own old
    /// address lands on that page, and a redirect never points at another redirect.</summary>
    [Fact]
    public void EveryOldAddress_LandsOnARealPage_InOneStep()
    {
        var old = SettingsNav.AllItems.Where(i => i.OldHref.Length > 0).ToList();
        // No old address of their own: the Setup page had the hub's address, and the pages
        // cut out of the Setup page and the flight-data page (B2) are new.
        Assert.Equal(
            ["settings/setup/connections", "settings/setup/web", "settings/before-flight/ofp", "settings/flight-deck/placards",
                "settings/flight-deck/flow", "settings/flight-deck/checklists", "settings/flight-deck/steering",
                "settings/radio/handover", "settings/radio/fo-radio", "settings/radio/weather",
                "settings/crew/cabin-wording", "settings/llm/model"],
            SettingsNav.AllItems.Where(i => i.OldHref.Length == 0).Select(i => i.Href));

        foreach (var item in old)
        {
            var target = SettingsNav.Redirect(item.OldHref) ?? item.OldHref;
            Assert.Same(item, SettingsNav.FindPage(target)?.Item);
            Assert.Null(SettingsNav.Redirect(target));
        }
    }

    /// <summary>The routes against the sources: the settings components have no route of their
    /// own (SettingsPage hosts them), and no link in the web project names an address that
    /// needs a redirect — a link uses SettingsNav.HrefOf or a current address.</summary>
    [Fact]
    public void NoSettingsComponent_HasARoute_AndNoLink_NamesAnOldAddress()
    {
        var web = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web");
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            var source = File.ReadAllText(file);
            if (name is not ("SettingsPage.razor" or "SettingsRedirect.razor" or "SettingsHub.razor")
                && SettingsRoute().IsMatch(source))
            {
                problems.Add($"{name}: has a settings route of its own");
            }

            foreach (Match m in SettingsLink().Matches(source))
            {
                if (SettingsNav.Redirect(m.Groups["href"].Value) is { } moved)
                {
                    problems.Add($"{name}: links to {m.Groups["href"].Value}, which is {moved} now");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
        Assert.All(SettingsNav.AllItems, i => Assert.DoesNotContain("@page", File.ReadAllText(Path.Combine(web, "Pages", i.Component.Name + ".razor")), StringComparison.Ordinal));
    }

    [Fact]
    public void EveryRailNameOfThePack_IsAGroupOrAPage()
    {
        // B8 removed 37 names of pages that are gone; a name that no group and no page uses
        // is a text that seven languages carry for nothing.
        var used = SettingsNav.Groups.Select(g => g.LabelTextId)
            .Concat(SettingsNav.AllItems.Select(i => i.LabelTextId))
            .ToHashSet(StringComparer.Ordinal);

        var unused = English().Strings.Keys
            .Where(id => id.StartsWith("settings.nav.", StringComparison.Ordinal) && !used.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(unused.Count == 0, "Rail names that no group and no page uses:\n" + string.Join('\n', unused));
    }

    // ---- SettingsSearch ----

    [Fact]
    public void Search_FindsTheTransitionRemindersCard_UnderFlightDeckCallouts()
    {
        var index = SettingsSearch.Build(English().Strings);

        var hits = SettingsSearch.Find(index, "transition reminders");

        // The card is a hit, and each hit before it is a setting of the same page (B7).
        var card = Assert.Single(hits, h => h.Field is null && h.Title == "Transition Reminders");
        Assert.Equal("settings/flight-deck/callouts", card.Href);
        Assert.Equal("flightDeck", card.Group.Key);
        Assert.All(hits.TakeWhile(h => h != card), h => Assert.StartsWith("settings/flight-deck/callouts?find=", h.Href, StringComparison.Ordinal));
    }

    // ---- SettingsSearch at field level (rc.20, B7) ----

    [Theory]
    // A field under "Advanced" of its card.
    [InlineData("server timeout", "SpeechOptions.AsrTimeoutMs", "settings/crew/listening")]
    // One of the 22 cabin sentences: on Cabin Wording, not on Cabin Crew.
    [InlineData("purser arm doors", "CabinOptions.PaArmDoorsText", "settings/crew/cabin-wording")]
    [InlineData("turbulence severe", "CabinOptions.TurbulenceSevereText", "settings/crew/cabin-wording")]
    // The switches that are only on the Language Model page.
    [InlineData("free wording", "SpeechOptions.IntentTier", "settings/llm/model")]
    [InlineData("server model", "BriefingOptions.LlmModel", "settings/llm/model")]
    // A provider tab of the Voices page.
    [InlineData("kokoro model", "SpeechOptions.KokoroModel", "settings/crew/voices/kokoro")]
    public void Search_FindsOneSetting_OnThePageThatShowsIt(string query, string field, string page)
    {
        var index = SettingsSearch.Build(English().Strings);

        var hit = Assert.Single(SettingsSearch.Find(index, query, max: 200), h => h.Field == field);

        Assert.Equal($"{page}?find={field}", hit.Href);
        Assert.Equal(field, SettingsNav.FindSetting(hit.Href));
        Assert.NotNull(SettingsNav.FindPage(SettingsNav.NormalizePath(hit.Href)));
    }

    [Fact]
    public void Search_FindsARenamedSetting_ByItsOldName_AndShowsTheNewName()
    {
        var index = SettingsSearch.Build(English().Strings);

        var hits = SettingsSearch.Find(index, "FO works the radios");

        var setting = Assert.Single(hits, h => h.Field == "FoRadiosOptions.Enabled");
        Assert.Equal("First Officer works the radios", setting.Title);
        Assert.Equal("settings/radio/fo-radio?find=FoRadiosOptions.Enabled", setting.Href);
        // An old name is a hit on the name: before the hits on a hint.
        Assert.True(hits.ToList().IndexOf(setting) < 3, "the renamed setting is not among the first hits");
        // An old page name finds the page.
        Assert.Contains(SettingsSearch.Find(index, "briefings & llm"), h => h.IsNavLabel && h.Href == "settings/llm/model");
    }

    [Fact]
    public void Search_SharedLabel_HasTheCardNameBeforeIt()
    {
        var index = SettingsSearch.Build(English().Strings);

        var cabin = Assert.Single(index, e => e.Field == "CabinOptions.Enabled");

        Assert.Equal("Cabin Crew: Enabled", cabin.Title);
        Assert.StartsWith("settings/crew/cabin?", cabin.Href, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings/llm/model?find=BriefingOptions.LlmModel", "BriefingOptions.LlmModel", "settings/llm/model")]
    [InlineData("settings/llm/model?a=1&find=X.Y#top", "X.Y", "settings/llm/model?a=1#top")]
    [InlineData("settings/llm/model", null, "settings/llm/model")]
    [InlineData("settings/llm/model?find=", null, "settings/llm/model")]
    // The name goes into a selector in the browser: letters, digits and dots only.
    [InlineData("settings/llm/model?find=a%22%5D%2Cbody", null, "settings/llm/model")]
    public void FindSetting_ReadsTheNameFromTheAddress_AndWithoutFindRemovesIt(string address, string? name, string without)
    {
        Assert.Equal(name, SettingsNav.FindSetting(address));
        Assert.Equal(without, SettingsNav.WithoutFind(address));
    }

    [Fact]
    public void Search_RailLabelsRankFirst_EveryWordMustMatch_ShortQueriesAreEmpty()
    {
        var index = SettingsSearch.Build(English().Strings);

        var cabin = SettingsSearch.Find(index, "cabin crew");
        Assert.True(cabin.Count > 0);
        Assert.True(cabin[0].IsNavLabel);
        Assert.Equal("settings/crew/cabin", cabin[0].Href);

        Assert.Empty(SettingsSearch.Find(index, "c"));
        Assert.Empty(SettingsSearch.Find(index, ""));
        Assert.Empty(SettingsSearch.Find(index, "cabin zzzzqqq"));
        Assert.True(SettingsSearch.Find(index, "qnh", max: 3).Count <= 3);
    }

    [Theory]
    [InlineData("setup.prosim", "setup", "connections", "settings/setup/connections")]
    [InlineData("setup.web", "setup", "web", "settings/setup/web")]
    [InlineData("setup.wake", "setup", "web", "settings/setup/web")]
    [InlineData("setup.weather", "radio", "weather", "settings/radio/weather")]
    [InlineData("setup.inputRelay", "devices", null, "settings/hardware/cockpit")]
    [InlineData("appSettings.loadsheets", "beforeFlight", "loadsheet", "settings/before-flight/loadsheet")]
    [InlineData("appSettings.restart", "beforeFlight", "ofp", "settings/before-flight/ofp")]
    [InlineData("appSettings.checklists", "flightDeck", "checklists", "settings/flight-deck/checklists")]
    [InlineData("appSettings.aircraftLimits", "flightDeck", "placards", "settings/flight-deck/placards")]
    [InlineData("flightDeck.takeoff", "flightDeck", "callouts", "settings/flight-deck/callouts")]
    [InlineData("flightDeck.flow", "flightDeck", "flow", "settings/flight-deck/flow")]
    [InlineData("flightDeck.checks", "flightDeck", "flow", "settings/flight-deck/flow")]
    [InlineData("flightDeck.weather", "flightDeck", "flow", "settings/flight-deck/flow")]
    [InlineData("flightDeck.steering", "flightDeck", null, "settings/flight-deck/steering")]
    [InlineData("speechSettings.briefing", "flightDeck", "briefing", "settings/flight-deck/briefings")]
    [InlineData("appSettings.display", "setup", null, "settings/setup/appearance")]
    [InlineData("appSettings.flightStatus", "setup", null, "settings/setup/appearance")]
    [InlineData("appearance.theme", "setup", null, "settings/setup/appearance")]
    [InlineData("gsxSettings.simbrief", "beforeFlight", "ofp", "settings/before-flight/ofp")]
    [InlineData("gsxSettings.fuelMemory", "beforeFlight", "loadsheet", "settings/before-flight/loadsheet")]
    [InlineData("cockpit.general", "devices", null, "settings/hardware/cockpit")]
    [InlineData("flightPhase.speeds", "diagnosticsLogs", null, "settings/diagnostics/phase-engine")]
    [InlineData("logs.capture", "diagnosticsLogs", null, "settings/diagnostics/logs")]
    [InlineData("skalarkiSettings.link", "devices", null, "settings/hardware/skalarki")]
    [InlineData("speechStatus.fo", "voiceCrew", "status", "settings/crew/first-officer")]
    [InlineData("speechSettings.persona", "voiceCrew", "status", "settings/crew/first-officer")]
    [InlineData("speechSettings.providers", "voiceCrew", "voices", "settings/crew/voices")]
    [InlineData("gsxSettings.equipment", "gsx", "doors", "settings/ground/doors")]
    [InlineData("gsxSettings.deice", "gsx", "questions", "settings/ground/deicing")]
    [InlineData("gsxSettings.timeouts", "gsx", "status", "settings/ground/link")]
    [InlineData("speechSettings.smallTalk", "llm", "llm", "settings/llm/model")]
    [InlineData("languageModel.server", "llm", "llm", "settings/llm/model")]
    [InlineData("languageModel.model", "llm", "llm", "settings/llm/model")]
    [InlineData("speechSettings.sayIntentions", "radio", "sayIntentions", "settings/radio/link")]
    [InlineData("speechSettings.techLog", "beforeFlight", "techlog", "settings/before-flight/techlog")]
    [InlineData("gsxSettings.menuCard", "gsx", "status", "settings/ground/link")]
    [InlineData("audioSettings.housekeeping", "devices", "status", "settings/hardware/audio")]
    [InlineData("audioSettings.mixer", "devices", "status", "settings/hardware/audio")]
    [InlineData("display.multi", "devices", "displays", "settings/hardware/screen")]
    public void Locate_MapsBlocksToTheirRailPlace(string block, string group, string? section, string href)
    {
        var location = SettingsSearch.Locate(block);

        Assert.NotNull(location);
        Assert.Equal(group, location.Value.Group.Key);
        Assert.Equal(section, location.Value.Item?.Section);
        Assert.Equal(href, location.Value.Href);
    }

    [Fact]
    public void Locate_IgnoresPacksThatAreNotSettingsPages()
    {
        Assert.Null(SettingsSearch.Locate("flightStatus.hero"));
        Assert.Null(SettingsSearch.Locate("monitor.rows"));
    }

    /// <summary>The block table against the Razor sources: every pack block a sectioned page
    /// uses inside a <c>CurrentSection == "x"</c> branch must locate to a section that renders
    /// it — a card moved to another section, or a new block, fails here rather than sending a
    /// search hit to the wrong page.</summary>
    [Theory]
    [InlineData("SpeechSettings.razor", "speechSettings")]
    [InlineData("GsxSettings.razor", "gsxSettings")]
    [InlineData("AudioSettings.razor", "audioSettings")]
    [InlineData("DisplaySettings.razor", "display")]
    [InlineData("SetupSettings.razor", "setup")]
    [InlineData("AppSettings.razor", "appSettings")]
    public void EveryBlockOfASectionedPage_LocatesToASectionThatRendersIt(string page, string root)
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", page));
        var markup = source[..source.IndexOf("@code", StringComparison.Ordinal)];
        var usedBy = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var chunks = SectionBranch().Split(markup);
        for (var i = 1; i < chunks.Length; i += 2)
        {
            var section = chunks[i];
            // A bare "else" after the last branch is the page's remaining section (Housekeeping on
            // the Audio page): the regex cannot name it, so its texts are not attributed.
            var body = chunks[i + 1];
            var bareElse = BareElse().Match(body);
            if (bareElse.Success)
            {
                body = body[..bareElse.Index];
            }

            foreach (Match m in BlockLookup().Matches(body))
            {
                if (m.Groups["root"].Value != root)
                {
                    continue;
                }

                var block = $"{root}.{m.Groups["block"].Value}";
                if (!usedBy.TryGetValue(block, out var sections))
                {
                    sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    usedBy[block] = sections;
                }

                sections.Add(section);
            }
        }

        Assert.NotEmpty(usedBy);
        var problems = new List<string>();
        foreach (var (block, sections) in usedBy)
        {
            if (block is "speechSettings.common" or "speechSettings.options" or "gsxSettings.options")
            {
                continue; // shared wording / choice lists, deliberately not a card
            }

            if (SettingsSearch.BlockComponents.ContainsKey(block))
            {
                continue; // rendered inside another component's page (Appearance & Units): Locate_ covers it
            }

            var location = SettingsSearch.Locate(block);
            if (location is null || location.Value.Item?.Section is null || !sections.Any(location.Value.Item.Renders))
            {
                problems.Add($"{block}: located at {location?.Href ?? "nowhere"}, rendered in {string.Join("/", sections)}");
            }

            if (location is not null && location.Value.Item?.Component.Name + ".razor" != page)
            {
                problems.Add($"{block}: off the page ({location.Value.Href})");
            }
        }

        Assert.True(problems.Count == 0, "Search block table and the Razor page disagree:\n" + string.Join('\n', problems));
    }

    // ---- SectionFoldStore ----

    [Fact]
    public void Folds_DefaultUntilSet_PersistEveryChange_AndFoldAllCoversThePage()
    {
        var store = new SectionFoldStore { Page = "settings/speech/callouts" };
        var persisted = new List<IReadOnlyDictionary<string, bool>>();
        store.Persist += persisted.Add;
        var standard = store.IdFor("Standard Callouts");
        var transition = store.IdFor("Transition Reminders");
        store.Register(standard, defaultFolded: false);
        store.Register(transition, defaultFolded: true);

        Assert.False(store.IsFolded(standard, false));
        Assert.True(store.IsFolded(transition, true));
        Assert.True(store.AnyFolded);
        Assert.True(store.AnyUnfolded);

        store.Set(transition, false);
        Assert.False(store.IsFolded(transition, true));
        Assert.Equal(new Dictionary<string, bool> { [transition] = false }, persisted.Single());

        store.SetAll(true);
        Assert.True(store.IsFolded(standard, false));
        Assert.True(store.IsFolded(transition, true));
        Assert.False(store.AnyUnfolded);
        Assert.Equal(2, persisted[1].Count);

        // The browser's saved states win over the defaults; unknown ids are ignored.
        store.Load(new Dictionary<string, bool> { [standard] = false, ["other|card"] = true });
        Assert.False(store.IsFolded(standard, false));
        Assert.True(store.IsFolded(transition, true)); // back to its default — no saved state

        store.Unregister(transition);
        store.Set(standard, true);
        Assert.False(store.AnyUnfolded);
        Assert.Equal("settings/speech/callouts|Standard Callouts", standard);
    }

    private static LanguagePack English()
    {
        var folder = Path.Combine(RepoRoot(), "src", "ProsimCompanion.App", "config", "lang", "en");
        var parts = Directory.EnumerateFiles(folder, "*.json").OrderBy(f => f, StringComparer.Ordinal).Select(f => LanguagePack.Load(f, "en")).ToList();
        return LanguagePack.Combine("en", parts, out _);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("repo root not found");
    }

    [GeneratedRegex(@"^@page\s+""/(settings|gsx|speech|audio|profiles|logs)\b", RegexOptions.Multiline)]
    private static partial Regex SettingsRoute();

    [GeneratedRegex(@"(?:href=""|NavigateTo\(\$?"")(?<href>settings(?:/[A-Za-z-]+)*)[""?#/{]")]
    private static partial Regex SettingsLink();

    [GeneratedRegex(@"(?:CurrentSection\s*==\s*|Shows\()""(\w+)""")]
    private static partial Regex SectionBranch();

    [GeneratedRegex(@"T\[""(?<root>\w+)\.(?<block>\w+)(?:\.|"")")]
    private static partial Regex BlockLookup();

    [GeneratedRegex(@"\}\s*else\s*\{")]
    private static partial Regex BareElse();
}
