using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Notifications;
using ProsimCompanion.Core.Profiles;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>The other settings pages, rendered the same way (see the Speech half).</summary>
public sealed partial class SettingsPagesRenderTests
{
    public static TheoryData<string, string> GsxSections()
    {
        var data = new TheoryData<string, string>();
        foreach (var fixture in new[] { "defaults", "configured" })
        {
            foreach (var section in new[] { "doors", "equipment", "departure", "refuel", "pushback", "arrival", "operators", "questions", "voices", "connection" })
            {
                data.Add(section, fixture);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(GsxSections))]
    public async Task GsxSettings_RendersEverySection_WithoutLeakingTextIds(string section, string fixture)
    {
        var configured = fixture == "configured";
        var services = new ServiceCollection();
        Options(services, new GsxOptions
        {
            DoorAutomationEnabled = !configured,
            DoorOpenOnBoardingActive = configured,
            AutoGroundEquipment = !configured,
            SmartButtonEnabled = !configured,
            GroundPrepActivation = configured ? GsxOptions.GroundPrepActivationVoiceThenAuto : "auto",
            RefuelSyncEnabled = !configured,
            RefuelMethod = configured ? "dynamicRate" : "fixedRate",
            RandomizePaxNoShows = configured,
            PushbackPreference = configured ? "ask" : "auto",
            BeaconPushbackSequenceEnabled = !configured,
            ResolveGatesFromProfiles = !configured,
            FuelSaveLoadFob = !configured,
            AnswerCrewQuestions = !configured,
            AutoDeIce = configured,
            Deice = { AutoRequest = configured ? GsxDeiceOptions.AutoRequestAsk : GsxDeiceOptions.AutoRequestOff, OatThresholdC = configured ? 12 : 3 },
            PcaMode = configured ? "onlyJetway" : "",
            AutoPca = configured,
            GroundVoicesEnabled = !configured,
        });
        // The Voices section shows the crew pages' own switches (2026-11-14).
        Options(services, new GroundCrewOptions { Enabled = !configured });
        Options(services, new CabinOptions { Enabled = !configured });
        AddProfileMirror(services);
        services.AddSingleton<SwitchCatalogStore>();

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.GsxSettings>(services, "settings/gsx/" + section, new Dictionary<string, object?> { ["Section"] = section });

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(LeakedTextId(), html);
        Dump($"gsx-{section}-{fixture}", html);
    }

    [Theory]
    [InlineData("general", "defaults")]
    [InlineData("general", "configured")]
    [InlineData("coreaudio", "defaults")]
    [InlineData("voicemeeter", "defaults")]
    [InlineData("mixer", "defaults")]
    [InlineData("mixer", "configured")]
    [InlineData("mixer", "legacy")]
    [InlineData("advanced", "defaults")]
    public async Task AudioSettings_RendersEverySection_WithoutLeakingTextIds(string section, string fixture)
    {
        var configured = fixture == "configured";
        var legacy = fixture == "legacy";
        var services = new ServiceCollection();
        Options(services, new AudioOptions { Backend = configured ? AudioBackend.VoiceMeeter : AudioBackend.CoreAudio, CoreAudioAcp = configured ? AcpSide.Observer : AcpSide.Captain });
        // "configured": two agents (#178) with a shared target (#179) so the warning renders;
        // "legacy": the pre-#178 flat host, lifted into agent block 1 on the page's first visit.
        Options(services, new MixerOptions
        {
            Enabled = configured || legacy,
            Host = legacy ? "10.0.1.40" : "",
            PanelStrips = legacy ? [0, 2] : [],
            Agents = configured
                ? [new MixerAgentOptions { Name = "PC1", Host = "10.0.1.40", PanelStrips = [0, 2] }, new MixerAgentOptions { Name = "PC2", Host = "10.0.1.41", Enabled = false }]
                : [],
            Mappings = configured
                ? [new MixerMapping { Acp = AcpSide.Captain, Channel = AudioChannel.Vhf1, Agent = "PC1", IsBus = true, StripIndex = 1 }, new MixerMapping { Acp = AcpSide.FirstOfficer, Channel = AudioChannel.Vhf1, Agent = "PC1", IsBus = true, StripIndex = 1 }]
                : [],
        });
        services.AddSingleton(Mock.Of<IAudioControl>(a => a.GetVoiceMeeterTargets() == new List<VoiceMeeterTargetView>()));
        var devices = new Mock<IAudioDeviceCatalog>();
        devices.Setup(d => d.GetRenderDeviceNames()).Returns(["Cockpit Speakers"]);
        services.AddSingleton(devices.Object);
        var mixers = new Mock<IMixerClients>();
        mixers.SetupGet(m => m.All).Returns([]);
        services.AddSingleton(mixers.Object);
        services.AddSingleton<MixerStatusStore>();

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.AudioSettings>(services, "settings/audio/" + section, new Dictionary<string, object?> { ["Section"] = section });

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(LeakedTextId(), html);
        Dump($"audio-{section}-{fixture}", html);
    }

    [Theory]
    [InlineData("defaults", "connections")]
    [InlineData("configured", "connections")]
    [InlineData("defaults", "web")]
    [InlineData("configured", "web")]
    [InlineData("defaults", "weather")]
    [InlineData("configured", "weather")]
    public async Task SetupSettings_Renders_WithoutLeakingTextIds(string fixture, string section)
    {
        var configured = fixture == "configured";
        var services = new ServiceCollection();
        Options(services, new GsxOptions { Enabled = !configured });
        Options(services, new SpeechOptions());
        Options(services, new AudioOptions());
        Options(services, new ProsimOptions { ApiKey = configured ? "secret" : null, SetupCheckEnabled = !configured });
        Options(services, new BriefingOptions());
        Options(services, new CommandApiOptions { Enabled = configured });
        Options(services, new WeatherOptions { UseActiveSkyApi = !configured });
        Options(services, new SayIntentionsOptions { WeatherEnabled = configured }); // the weather page's second card (B5)
        Options(services, new UpdateCheckOptions { Enabled = !configured });
        Options(services, new WakeTargetsOptions { Targets = configured ? [new WakeTarget { Name = "LLM box", MacAddress = "AA:BB:CC:DD:EE:FF" }, new WakeTarget { Enabled = false }] : [] });
        services.AddSingleton(Mock.Of<IWakeOnLanControl>());
        // vJoy relay card (2026-10-24): rows + the status pill in a non-Off state.
        AddProfileMirror(services);
        services.AddSingleton<WebListenerStatus>();
        services.AddSingleton<ProsimSetupStore>();
        services.AddSingleton(Mock.Of<IProsimSetupCheck>());
        services.AddSingleton<ConnectionStatusStore>();

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.SetupSettings>(services, ProsimCompanion.Web.Layout.SettingsNav.HrefOf<ProsimCompanion.Web.Pages.SetupSettings>(section), new Dictionary<string, object?> { ["Section"] = section });

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(LeakedTextId(), html);
        // Each page has its own cards and none of another page's (rc.20, B2).
        Assert.Equal(section == "connections", html.Contains("ProSim Connection", StringComparison.Ordinal));
        Assert.Equal(section == "web", html.Contains("External Tools", StringComparison.Ordinal));
        Assert.Equal(section == "weather", html.Contains("Weather Sources", StringComparison.Ordinal));
        Assert.Equal(section == "weather", html.Contains("SayIntentions Weather", StringComparison.Ordinal)); // both weather cards, one page (B5)
        Assert.Equal(section == "weather", html.Contains("SayIntentions is switched off", StringComparison.Ordinal)); // the fixture has it off
        Assert.DoesNotContain("vJoy relay", html, StringComparison.Ordinal); // on the cockpit page since B6
        Dump($"setup-{section}-{fixture}", html);
    }

    [Theory]
    [InlineData("defaults", "units", "Flight Status card")]
    [InlineData("configured", "units", "Flight Status card")]
    [InlineData("defaults", "ofp", "After a restart in flight")]
    [InlineData("configured", "ofp", "After a restart in flight")]
    [InlineData("defaults", "loadsheet", "Last-Minute Changes")]
    [InlineData("configured", "loadsheet", "Last-Minute Changes")]
    [InlineData("defaults", "checklists", "Checklists")]
    public async Task AppSettings_Renders_WithoutLeakingTextIds(string fixture, string section, string card)
    {
        var configured = fixture == "configured";
        var services = new ServiceCollection();
        Options(services, new FlightDataOptions { AutoPrelimAtStd = configured, AutoFinalOnBoardingComplete = !configured });
        Options(services, new ChecklistOptions());
        Options(services, new FlightStatusOptions { TileOrder = configured ? ["gsx", "hero"] : [] });
        Options(services, new FlightStateOptions { SnapshotEnabled = !configured });
        Options(services, new AircraftLimitsOptions { MaxCrosswindWetKt = configured ? 30 : 33 });
        Options(services, new FuelOptions { DecisionAdvice = configured });
        Options(services, new FlightOptions { DiversionEnabled = configured });
        // The SimBrief and fuel-memory cards edit the gsx block (rc.20, B2).
        Options(services, new GsxOptions { FuelSaveLoadFob = configured });
        AddProfileMirror(services);

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.AppSettings>(services, "settings/before-flight/" + section, new Dictionary<string, object?> { ["Section"] = section });

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(LeakedTextId(), html);
        Assert.Contains(card, html, StringComparison.Ordinal);
        Assert.Equal(section == "ofp", html.Contains("Diversion", StringComparison.Ordinal));
        Assert.Equal(section == "loadsheet", html.Contains("Fuel decision", StringComparison.Ordinal));
        Assert.Equal(section == "units", !html.Contains("<h1", StringComparison.Ordinal)); // inside the Appearance page: no second heading
        Dump($"app-{section}-{fixture}", html);
    }

    [Theory]
    [InlineData("defaults")]
    [InlineData("configured")]
    public async Task CockpitSettings_Renders_WithoutLeakingTextIds(string fixture)
    {
        var configured = fixture == "configured";
        var services = new ServiceCollection();
        Options(services, new CockpitSwitchesOptions
        {
            Enabled = configured,
            Rows = configured
                ?
                [
                    new CockpitSwitchRow { Id = "oh_hyd_lmv_blue", Name = "LEAK MEAS B", DataRef = "system.switches.S_OH_HYD_LMV_BLUE", LowerIndicator = "system.indicators.I_OH_HYD_LMV_BLUE_L", BezelColor = "#5fb4ff" },
                    new CockpitSwitchRow { Id = "oh_adirs_1", Name = "ADIRS 1", DataRef = "system.switches.S_OH_ADIRS_1", Look = CockpitSwitchLook.Knob, PressMode = CockpitPressMode.Cycle },
                    new CockpitSwitchRow { Id = "ghost", Name = "Ghost", DataRef = "system.switches.S_NOT_IN_LIST" },
                    new CockpitSwitchRow(),
                ]
                : [],
        });
        services.AddSingleton<SwitchCatalogStore>();
        var states = new CockpitSwitchStateStore();
        if (configured)
        {
            states.Update(_ => new CockpitSwitchesSnapshot(
            [
                new CockpitSwitchState("oh_hyd_lmv_blue", 1, "Pushed", false, true, false),
                new CockpitSwitchState("oh_adirs_1", null, null, false, false, true),
            ]));
        }

        services.AddSingleton(states);
        services.AddSingleton(Mock.Of<ICockpitSwitchControl>());
        // The camera views card (the vJoy relay) is on this page since B6.
        Options(services, new InputRelayOptions { Enabled = configured, Views = configured ? [new InputViewButton { Name = "Wing", Button = 5 }, new InputViewButton()] : [] });
        services.AddSingleton(Mock.Of<IInputRelay>(relay => relay.Snapshot() == (configured
            ? new InputRelaySnapshot(InputRelayState.Ready, "vJoy device 1 acquired — 32 buttons.", 32, DateTimeOffset.UtcNow, "Wing")
            : InputRelaySnapshot.Off)));

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.CockpitSettings>(services, "settings/cockpit", new Dictionary<string, object?>());

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.Contains("vJoy relay", html, StringComparison.Ordinal);
        Assert.Equal(configured, html.Contains("value=\"Wing\"", StringComparison.Ordinal));
        Assert.DoesNotMatch(LeakedTextId(), html);
        if (configured)
        {
            Assert.Contains("LEAK MEAS B", html, StringComparison.Ordinal);
            Assert.Contains("PUSHED", html, StringComparison.Ordinal);
        }

        Dump($"cockpit-{fixture}", html);
    }

    [Fact]
    public async Task FlightPhaseSettings_Renders_WithoutLeakingTextIds()
    {
        var services = new ServiceCollection();
        Options(services, new FlightStateOptions { TaxiSpeedMaxKt = 50 });

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.FlightPhaseSettings>(services, "settings/flight-phase", new Dictionary<string, object?>());

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(LeakedTextId(), html);
        Dump("flightPhase", html);
    }

    [Theory]
    [InlineData("defaults")]
    [InlineData("configured")]
    public async Task NotificationSettings_Renders_WithoutLeakingTextIds(string fixture)
    {
        var configured = fixture == "configured";
        var options = new NotificationOptions
        {
            Enabled = configured,
            Targets = configured
                ? [new NotificationTarget { Name = "My phone", Kind = NotificationTargetKind.Ntfy, Url = "https://ntfy.sh/x" }, new NotificationTarget { Kind = NotificationTargetKind.Discord }]
                : [],
        };
        var services = new ServiceCollection();
        Options(services, options);
        var sessions = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessions);
        services.AddSingleton(new NotificationDispatcher(new FixedOptionsMonitor<NotificationOptions>(options), new JsonlEventLog(sessions, NullLogger<JsonlEventLog>.Instance), NullLogger<NotificationDispatcher>.Instance));
        services.AddSingleton<OfpStore>();

        var html = await RenderPageAsync<ProsimCompanion.Web.Pages.NotificationSettings>(services, "settings/notifications", new Dictionary<string, object?>());

        Assert.Contains("<section", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(LeakedTextId(), html);
        Dump($"notifications-{fixture}", html);
    }

    /// <summary>The Language Model page (rc.20, B5): the server card, then one "Used by" card
    /// for each feature that calls the model; the note "switched off" only with the model off.
    /// The model list itself is read after the first render, which this renderer does not do:
    /// the page shows the typed field and "not read yet" (LanguageModelPageTests has the list).</summary>
    [Theory]
    [InlineData("defaults", false)]
    [InlineData("configured", true)]
    public async Task LanguageModelPage_HasTheServerCard_AndACardForEachUser(string fixture, bool modelOn)
    {
        var html = await RenderSpeechAsync("llm", null, fixture);

        Assert.Contains("Server &amp; Model", html, StringComparison.Ordinal);
        foreach (var user in new[] { "Ask the First Officer", "Region Facts", "Voice Commands (Free Wording)", "Briefings", "Post-flight Debrief", "Small Talk" })
        {
            Assert.Contains("Used by: " + user, html, StringComparison.Ordinal);
        }

        Assert.Contains("Refresh list", html, StringComparison.Ordinal);
        Assert.Contains("The model list is not read yet.", html, StringComparison.Ordinal);
        Assert.Contains("Free wording (language model)", html, StringComparison.Ordinal);
        Assert.Contains("Verify numbers in LLM output", html, StringComparison.Ordinal);
        Assert.Contains("Style with the language model", html, StringComparison.Ordinal);
        Assert.Equal(!modelOn, html.Contains("The language model is switched off.", StringComparison.Ordinal));
        Assert.DoesNotMatch(LeakedTextId(), html);
    }

    /// <summary>The feature's own page has no switch for the model and a line with a link to
    /// the Language Model page (owner decision, 2026-12-19).</summary>
    [Theory]
    [InlineData("listening", "Free wording (language model)")]
    [InlineData("company", "Style with the language model")]
    [InlineData("briefing", "The briefings can use the language model.")]
    public async Task AFeaturesOwnPage_LinksToTheLanguageModelPage(string section, string names)
    {
        var html = await RenderSpeechAsync(section, null, "configured");

        Assert.Contains(names, html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"settings/llm/model\">Language Model (LLM)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Verify numbers in LLM output", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Used by: ", html, StringComparison.Ordinal);
    }

    /// <summary>Radio &amp; ATC (B5): three pages of the speech component, each with its own card.</summary>
    [Theory]
    [InlineData("sayIntentions", "Link &amp; Frequency Monitor", "Wrong-frequency report")]
    [InlineData("handover", "Comms hand-over", "Hand the radios over by flight phase")]
    [InlineData("foRadios", "First Officer Works the Radios", "Tune COM1 on a hand-off")]
    public async Task RadioPages_EachHasItsOwnCard(string section, string card, string field)
    {
        var html = await RenderSpeechAsync(section, null, "configured");

        Assert.Contains(card, html, StringComparison.Ordinal);
        // By a field of each card: a hint on the link page names the hand-over card.
        foreach (var label in new[] { "Wrong-frequency report", "Hand the radios over by flight phase", "Tune COM1 on a hand-off" })
        {
            Assert.Equal(label == field, html.Contains(label, StringComparison.Ordinal));
        }

        Assert.DoesNotContain("SayIntentions Weather", html, StringComparison.Ordinal);
        Assert.Equal(section == "foRadios", html.Contains("Wait for ATC to finish", StringComparison.Ordinal));
    }

    /// <summary>The SayIntentions master switch is on the link page only. A card of another
    /// page that is grey because of it says so, with a link (B5).</summary>
    [Theory]
    [InlineData("handover", "defaults", false)]
    [InlineData("foRadios", "defaults", false)]
    [InlineData("handover", "configured", true)]
    [InlineData("foRadios", "configured", true)]
    [InlineData("sayIntentions", "defaults", false)]
    public async Task ARadioCard_SaysWhyItIsGrey_WhenSayIntentionsIsOff(string section, string fixture, bool sayIntentionsOn)
    {
        var html = await RenderSpeechAsync(section, null, fixture);

        var expected = !sayIntentionsOn && section != "sayIntentions";
        Assert.Equal(expected, html.Contains("SayIntentions is switched off", StringComparison.Ordinal));
        if (expected)
        {
            Assert.Contains("<a href=\"settings/radio/link\">Radio &amp; ATC", html, StringComparison.Ordinal);
        }
    }

    internal static void AddProfileMirror(IServiceCollection services)
    {
        var settingsFile = Path.Combine(Path.GetTempPath(), "ProsimCompanionTests", Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
        var file = new JsonSettingsFile(settingsFile);
        services.AddSingleton(file);
        services.AddSingleton(new SettingsWriter(file));
        var profiles = new AircraftProfileService(new FakeDataRefs(), new FixedOptionsMonitor<AircraftProfilesOptions>(new AircraftProfilesOptions()), new OfpStore(), NullLogger<AircraftProfileService>.Instance);
        services.AddSingleton(new ProfileGsxMirror(profiles, file, NullLogger<ProfileGsxMirror>.Instance));
    }
}
