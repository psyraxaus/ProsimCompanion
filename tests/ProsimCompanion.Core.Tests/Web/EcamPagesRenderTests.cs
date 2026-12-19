using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics.Ecam;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Diagnostics.Ecam;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Web.Components.Diagnostics;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The five ECAM pages over the empty snapshot (every node XX, nothing throws) and over a
/// populated fixture (caution class on the amber node, links inherit the worse state), the
/// state → class map, the nav badge, and the /diagnostics route with its selector.
/// </summary>
public sealed class EcamPagesRenderTests
{
    private static readonly DateTimeOffset T0 = EcamTestSupport.T0;

    private static DiagnosticsSnapshot Populated()
    {
        var log = new DiagEventLog();
        var core = new DiagnosticsSnapshotCore(new CountingLogger());
        IDiagnosticsCollector[] collectors =
        [
            new DelegateCollector(DiagPageIds.Voice, (p, c) =>
            {
                p.Node("mic", DiagState.Normal, "-38 dB", "16 kHz", "SIM PC");
                p.Node("vad", DiagState.Normal, "SILENCE", "SILERO", "SIM PC");
                p.Node("stt", DiagState.Normal, "412 ms", "WHISPER", "MAC MINI");
                p.Node("llm", DiagState.Caution, "XX", "HOST DOWN", "RTX 3090");
                p.Node("tts", DiagState.Normal, "86 ms", "AF_HEART", "MAC MINI");
                p.Node("out", DiagState.Normal, "IDLE", "SPEAKERS", "SIM PC");
                p.Link("mic", "vad").Link("vad", "stt").Link("stt", "llm").Link("llm", "tts").Link("tts", "out");
                p.Gauge("e2e", 1840, 0, 5000, 2500, 4000, "MS");
                p.Readout("utt_text", "\"SET FLAPS ONE\"").Readout("intent", "COMMAND").Readout("ep_llm", "192.0.2.23:11434");
                p.CautionLine("LLM HOST SLEEPING · WOL SENT");
                c.Raise("VOICE", "LLM HOST NOT RESPONDING", DiagState.Caution, new DiagAction("WOL MAGIC PKT", "SENT 00:42"), new DiagAction("RETRY", "3 / 10"));
                c.Inop("LLM BRIEFING");
                p.Events.Push("SESSION START");
            }),
            new DelegateCollector(DiagPageIds.Sim, (p, c) =>
            {
                p.Node("prosim", DiagState.Normal, "CONN", "3.10");
                p.Node("simconnect", DiagState.Caution, "RECONN", "MSFS 2024");
                p.Node("gsx", DiagState.Normal, "CONN", "COUATL");
                p.Node("dataref_bus", DiagState.Normal, "DATAREF BUS");
                p.Node("simvar_bus", DiagState.Caution, "SIMVAR BUS");
                p.Link("prosim", "dataref_bus").Link("simconnect", "simvar_bus").Link("gsx", "simvar_bus");
                p.Node("phase", DiagState.Normal, "PREFLIGHT", "GATE B12");
                p.Readout("rate_datarefs", "20").Readout("subs_datarefs", "214").Readout("stale_datarefs", "0").Readout("sim_name", "MSFS 2024");
                p.CautionLine("SIMCONNECT LOST · RECONNECT AUTO");
                c.Raise("SIM", "SIMCONNECT LOST", DiagState.Warning, new DiagAction("RECONNECT", "AUTO"));
                c.Degraded("SIMVAR FEED");
            }),
            new DelegateCollector(DiagPageIds.Remote, (p, _) =>
            {
                p.Node("webhost", DiagState.Normal, "2 CLIENTS", "1.5 REQ/S");
                p.Node("display_1", DiagState.Normal, "CHROME · DESKTOP", "/BRIEFING");
                p.Readout("display_1_ms", "6").Readout("listen", "0.0.0.0:5320").Readout("tls", "ON").Readout("memo_clients", "2");
                p.Node("streamdeck", DiagState.Caution, "42 S", "PLUGIN 1.4.0");
                p.Node("mixer_1", DiagState.Normal, "VOICEMEETER", "POTATO 3.1");
                p.Readout("mixer_1_vm", "POTATO 3.1").Readout("mixer_1_ch", "2 CH").Readout("mixer_1_endpoint", "192.0.2.21:5088");
                p.Node("mixer_2", DiagState.Caution, "MAC MINI", "LOST 42 S");
                p.Readout("mixer_2_endpoint", "192.0.2.30:5088");
                p.Node("ch_1", DiagState.Normal, "ON", "-12 dB");
                p.Readout("ch_1_label", "VHF1").Readout("ch_1_device", "STRIP 0 · VOICEMEETER");
                p.CautionLine("MIXER AGENT 2 LOST · PA MUTED");
            }),
            new DelegateCollector(DiagPageIds.Gsx, (p, _) =>
            {
                p.Node("jetway", DiagState.Normal, "CONN", "DOOR 1L");
                p.Node("catering", DiagState.Caution, "REQ", "WAIT 02:14");
                p.NotApplicable("stairs", "NOT REQ");
                p.NotApplicable("deice", "NOT REQ");
                p.Readout("door_1l", "OPEN").Readout("door_fwd_cgo", "CLSD");
                p.Gauge("pax", 112, 0, 174, 175, 175, "PAX");
                p.Gauge("fuel", 7.9, 0, 9.2, 9.3, 9.3, "T");
                p.Readout("memo_gsx", "CONN").Readout("memo_smartbtn", "BOARDING").Readout("memo_turnaround", "00 H 23");
                p.CautionLine("CATERING QUEUED · NEXT SVC BOARDING");
            }),
            new DelegateCollector(DiagPageIds.Panels, (p, c) =>
            {
                p.Node("profiler", DiagState.Normal, "CONN", "192.0.2.21:53000", "SDK 5.1.0");
                p.Node("glare", DiagState.Normal, "CONN", "LAST 11:09 FCU");
                p.Node("rmp2", DiagState.Caution, "LOST", "42 S");
                p.Readout("memo_devices", "1/2").Readout("memo_link", "LINK UP");
                c.Raise("SKALARKI", "RMP 2 LOST", DiagState.Caution, new DiagAction("HW RESET", "AVAIL"));
            }),
        ];
        return core.ProcessTick(T0, collectors, new FixedMemoSource(), log, null);
    }

    private static async Task<string> RenderAsync<TComponent>(IDictionary<string, object?> parameters, Action<IServiceCollection>? configure = null)
        where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddTestLocalizer();
        configure?.Invoke(services);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters));
            return System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
        });
    }

    public static TheoryData<Type> Pages() =>
    [
        typeof(EcamVoicePage), typeof(EcamSimPage), typeof(EcamRemotePage), typeof(EcamGsxPage), typeof(EcamPanelsPage), typeof(EcamStatusPage),
    ];

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task EveryPage_RendersTheEmptySnapshot_WithAmberXX(Type page)
    {
        var html = await RenderByType(page, DiagnosticsSnapshot.Empty);

        Assert.Contains("ecam-memo", html, StringComparison.Ordinal);
        if (page != typeof(EcamStatusPage))
        {
            Assert.Contains("st-nodata", html, StringComparison.Ordinal);
            Assert.Contains(">XX<", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("NORMAL", html, StringComparison.Ordinal);
            Assert.Contains("NONE", html, StringComparison.Ordinal);
        }

        // No colour literal leaks into the markup: every colour comes through a class.
        Assert.DoesNotContain("#33ff33", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("#ffbf00", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task EveryPage_RendersThePopulatedSnapshot(Type page)
    {
        var html = await RenderByType(page, Populated());
        Assert.Contains("st-caution", html, StringComparison.Ordinal);
        Assert.Contains("st-normal", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoicePage_CautionNodeAndItsLinks_CarryTheCautionClass()
    {
        var html = await RenderAsync<EcamVoicePage>(new Dictionary<string, object?> { ["Snap"] = Populated() });

        Assert.Contains("ecam-node-wrap st-caution", html, StringComparison.Ordinal);
        Assert.Contains("RTX 3090", html, StringComparison.Ordinal);
        Assert.Contains("LLM HOST SLEEPING · WOL SENT", html, StringComparison.Ordinal);
        // Five links: the two touching the LLM node are amber, the other three green.
        Assert.Equal(2, CountOf(html, "ecam-link st-caution"));
        Assert.Equal(3, CountOf(html, "ecam-link st-normal"));
        Assert.Contains("\"SET FLAPS ONE\"", html, StringComparison.Ordinal);
        Assert.Contains("H 05", html, StringComparison.Ordinal); // the fixture memo is 5 minutes up
    }

    [Fact]
    public async Task SimPage_BusTieIsAmber_WhenEitherBusIs()
    {
        var html = await RenderAsync<EcamSimPage>(new Dictionary<string, object?> { ["Snap"] = Populated() });
        Assert.Contains("busbar st-caution", html, StringComparison.Ordinal);
        Assert.Contains("busbar st-normal", html, StringComparison.Ordinal);
        Assert.Contains("SIMCONNECT LOST · RECONNECT AUTO", html, StringComparison.Ordinal);
        Assert.Contains("GATE B12", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GsxPage_CateringBox_FollowsTheServiceDoor()
    {
        var forward = Flat(await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = Populated() }));
        // Row 0 of the right column is y = 56; row 3 is y = 56 + 3 × 84 = 308.
        Assert.Contains("left:546px;top:56px\"><div class=\"svc-title\">CATERING", forward, StringComparison.Ordinal);

        var snap = Populated();
        var aft = snap with { Gsx = snap.Gsx with { Readouts = new Dictionary<string, string>(snap.Gsx.Readouts) { ["catering_door"] = "4R" } } };
        var html = Flat(await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = aft }));
        Assert.Contains("left:546px;top:308px\"><div class=\"svc-title\">CATERING", html, StringComparison.Ordinal);
        // BOARDING heads the left column; PUSHBACK and GPU sit above the nose. The fixture's
        // stairs are "not required", so the STAIRS box is hidden altogether.
        Assert.Contains("left:14px;top:56px\"><div class=\"svc-title\">BOARDING", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">STAIRS<", html, StringComparison.Ordinal);

        // With nothing known (the empty snapshot) the stairs show as amber XX in row 2.
        var empty = Flat(await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = DiagnosticsSnapshot.Empty }));
        Assert.Contains("left:14px;top:224px\"><div class=\"svc-title\">STAIRS", empty, StringComparison.Ordinal);
        Assert.Contains("left:236px;top:6px\"><div class=\"svc-title\">PUSHBACK", html, StringComparison.Ordinal);
        Assert.Contains("left:384px;top:6px\"><div class=\"svc-title\">GPU", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GsxPage_GpuBox_IsASwitchOnlyWhenAServiceControlIsWired()
    {
        var plain = Flat(await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = Populated() }));
        Assert.DoesNotContain("clickable", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("role=\"button\"", plain, StringComparison.Ordinal);

        var control = new Mock<IGsxServiceControl>();
        var html = Flat(await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = Populated() },
            services => services.AddSingleton(control.Object)));
        Assert.Contains("svc-box top-box st-nodata clickable", html, StringComparison.Ordinal);
        Assert.Contains("role=\"button\"", html, StringComparison.Ordinal);
        Assert.Contains("Click to connect the ground power", html, StringComparison.Ordinal);   // XX reads as not connected

        var snap = Populated();
        var on = snap with { Gsx = snap.Gsx with { Nodes = new Dictionary<string, DiagNode>(snap.Gsx.Nodes) { ["gpu"] = new DiagNode("gpu", DiagState.Normal, "CONN", "EXT PWR", null) } } };
        html = Flat(await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = on },
            services => services.AddSingleton(control.Object)));
        Assert.Contains("Click to disconnect the ground power", html, StringComparison.Ordinal);
    }

    /// <summary>Markup with the whitespace between tags removed, so an assertion can span tags.</summary>
    private static string Flat(string html) => System.Text.RegularExpressions.Regex.Replace(html, ">\\s+<", "><");

    /// <summary>Owner screenshot 2026-10-27: the connector dot sat on the door marker and hid
    /// its colour, and "FWD CGO" wrapped onto the marker. The fuselage sides are x = 348 and
    /// x = 380 on the stage (drawing 730 / 907 × 294 / 1593, from 213); the dots now end 12 px
    /// outside them, and every label is one 56 px line.</summary>
    [Fact]
    public async Task GsxPage_DoorDotsSitOutsideTheFuselage_AndLabelsNeverWrap()
    {
        var html = await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = Populated() });

        // Door 1L: marker at x = 349, y = 109; the jetway dot (8 px) ends at x = 340, clear of it.
        Assert.Contains("class=\"abs door open st-caution\" style=\"left:349px;top:109px\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"abs link-dot st-normal\" style=\"left:332px;top:109px\"", html, StringComparison.Ordinal);
        // Door 1R (catering, forward): the dot starts at x = 388, past the marker's right edge (385).
        Assert.Contains("style=\"left:388px;top:109px\"", html, StringComparison.Ordinal);

        // The 1L label ends on the marker's right edge, one line wide, never 36 px.
        Assert.Contains("class=\"abs door-label c-amber\" style=\"left:304px;top:96px;width:56px;text-align:right\">1L<", html, StringComparison.Ordinal);
        Assert.DoesNotContain("width:36px", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GsxPage_OpenDoorIsAmber_NotRequiredIsWhiteDashes_BarsHaveFigures()
    {
        var html = await RenderAsync<EcamGsxPage>(new Dictionary<string, object?> { ["Snap"] = Populated() });
        Assert.Contains("door open st-caution", html, StringComparison.Ordinal);
        Assert.Contains("svc-box right-side st-na", html, StringComparison.Ordinal);   // DEICE not required
        Assert.Contains("- - -", html, StringComparison.Ordinal);
        Assert.Contains("112 / 174", html, StringComparison.Ordinal);
        Assert.Contains("7.9 / 9.2", html, StringComparison.Ordinal);
        Assert.Contains("CATERING QUEUED", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusPage_ListsCautionsInopDegradedRecent_AndTheBundleLink()
    {
        var snap = Populated();
        var html = await RenderAsync<EcamStatusPage>(new Dictionary<string, object?> { ["Snap"] = snap, ["BundleHref"] = "api/diagnostics/bundle?sessions=5" });

        Assert.Contains("LLM HOST NOT RESPONDING", html, StringComparison.Ordinal);
        Assert.Contains("- WOL MAGIC PKT", html, StringComparison.Ordinal);
        Assert.Contains("SENT 00:42", html, StringComparison.Ordinal);
        Assert.Contains("LLM BRIEFING", html, StringComparison.Ordinal);
        Assert.Contains("SIMVAR FEED", html, StringComparison.Ordinal);
        Assert.Contains("href=\"api/diagnostics/bundle?sessions=5\"", html, StringComparison.Ordinal);
        Assert.Contains("grp-ttl st-warning", html, StringComparison.Ordinal); // SIMCONNECT LOST is a warning, listed first
        Assert.Contains("SESSION START", html, StringComparison.OrdinalIgnoreCase) ;
    }

    // ---- issue #245: the scenario row stays above the memo strip's green rule ----

    [Fact]
    public async Task StatusPage_ScenarioRow_AndFullLists_StayAboveTheMemoRule_Issue245()
    {
        // The worst case: both lists full to their limit.
        var full = Populated() with
        {
            Cautions = [.. Enumerable.Range(0, 12).Select(i => new DiagCaution(
                "VOICE", $"CAUTION {i}", DiagState.Caution, [new DiagAction("CHECK", "IT"), new DiagAction("AND", "THIS")], T0))],
            InopSystems = ["A", "B", "C", "D", "E", "F", "G"],
            Degraded = ["H", "I", "J", "K", "L"],
            Recent = [.. Enumerable.Range(0, 12).Select(i => new DiagEvent(T0.AddMinutes(i), $"EVENT {i}", DiagState.Normal))],
        };
        var html = await RenderAsync<EcamStatusPage>(new Dictionary<string, object?> { ["Snap"] = full });
        var css = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "wwwroot", "css", "pages", "diagnostics.css"));

        var rule = int.Parse(Regex.Match(css, @"\.ecam-memo-rule \{[^}]*top: (\d+)px").Groups[1].Value, CultureInfo.InvariantCulture);
        var boxHeight = int.Parse(Regex.Match(css, @"\.svc-box\.scn-box \{[^}]*height: (\d+)px").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal(EcamStatusPage.MemoRuleTop, rule);

        // The box: "FAILURES" and "CLEAR ALL" in the one-line variant, wholly above the rule.
        var box = Regex.Match(html, @"class=""abs svc-box scn-box[^""]*"" style=""left:466px;top:(\d+)px""");
        Assert.True(box.Success, "the scenario box has the scn-box class");
        var boxTop = int.Parse(box.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.True(boxTop + boxHeight <= rule, $"box {boxTop}+{boxHeight} must end above the rule at {rule}");

        // Every text line of the page body (22 px at most) starts early enough to end above the rule.
        var tops = Regex.Matches(html, @"class=""abs (?:grp-ttl|act|head-u|c-green)[^""]*"" style=""[^""]*?top:(\d+)px")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        Assert.NotEmpty(tops);
        Assert.All(tops, top => Assert.True(top + 22 <= rule, $"a line at top {top} crosses the rule at {rule}"));

        // The lists stop above the scenario row: no list line begins inside it.
        var listTops = Regex.Matches(html, @"class=""abs (?:grp-ttl st-|act (?!c-grey))[^""]*"" style=""left:(?:24|42|466)px;top:(\d+)px")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        Assert.All(listTops, top => Assert.True(top + 22 <= EcamStatusPage.ScenarioRowTop, $"a list line at top {top} runs into the scenario row"));
        Assert.Contains("SCENARIO", html, StringComparison.Ordinal);
        Assert.Contains("CLEAR ALL", html, StringComparison.Ordinal);
    }

    // ---- owner report 2026-12-19: long caution lines ran across the divider ----

    private static readonly DiagCaution LongCaution = new(
        "VOICE", "Recognition server does not answer on the configured address and the fallback is off",
        DiagState.Caution,
        [new DiagAction("Check the recognition endpoint in Settings and the server", "No reply for 120 s"), new DiagAction("WOL", "SENT")],
        T0);

    [Fact]
    public void CautionLayout_LongTitleAndAction_WrapInTheColumn_AndTheNextCautionStartsBelow()
    {
        var next = new DiagCaution("SIM", "SimConnect lost", DiagState.Warning, [], T0);
        var layout = EcamPresentation.LayoutCautions([LongCaution, next], 24, 58, 454);

        Assert.False(layout.Clipped);
        var titles = layout.Lines.Where(l => l.CssClass.StartsWith("grp-ttl", StringComparison.Ordinal)).ToList();
        var actions = layout.Lines.Where(l => l.CssClass.StartsWith("act", StringComparison.Ordinal)).ToList();
        Assert.All(titles, l => Assert.True(l.Text.Length <= EcamPresentation.CautionTitleChars, l.Text));
        Assert.All(actions, l => Assert.True(l.Text.Length <= EcamPresentation.CautionActionChars, l.Text));

        // The long title takes more than one line; the lines after the first are indented.
        var first = layout.Lines.TakeWhile(l => l.CssClass.StartsWith("grp-ttl", StringComparison.Ordinal)).ToList();
        Assert.True(first.Count >= 2, "the long title wraps");
        Assert.StartsWith("VOICE   RECOGNITION", first[0].Text, StringComparison.Ordinal);
        Assert.All(first.Skip(1), l => Assert.StartsWith("  ", l.Text, StringComparison.Ordinal));
        // The long action wraps too, indented under the action's start ("- ").
        Assert.Contains(actions, l => l.Text.StartsWith("- CHECK THE RECOGNITION", StringComparison.Ordinal));
        Assert.Contains(actions, l => l.Text.StartsWith("  ", StringComparison.Ordinal));
        // No word is lost.
        Assert.Equal(
            "- CHECK THE RECOGNITION ENDPOINT IN SETTINGS AND THE SERVER .. NO REPLY FOR 120 S",
            string.Join(" ", actions.TakeWhile(l => !l.Text.StartsWith("- WOL", StringComparison.Ordinal)).Select(l => l.Text.Trim())));

        // Every line starts below the one before it, by at least a line of its own size.
        for (var i = 1; i < layout.Lines.Count; i++)
        {
            var step = layout.Lines[i - 1].CssClass.StartsWith("act", StringComparison.Ordinal) ? 16 : 18;
            Assert.True(layout.Lines[i].Top >= layout.Lines[i - 1].Top + step, $"line {i} overlaps the line above");
        }

        // The next caution starts below all the wrapped text of the first one.
        var second = layout.Lines.Single(l => l.IsTitleStart && l.Text.StartsWith("SIM", StringComparison.Ordinal));
        var lastOfFirst = layout.Lines[layout.Lines.ToList().IndexOf(second) - 1];
        Assert.True(second.Top >= lastOfFirst.Top + 22 + 14, "the gap between two cautions stays");
        Assert.Equal(58, layout.Lines[0].Top);
        Assert.Equal(42, actions[0].Left);
    }

    [Fact]
    public void CautionLayout_ShortLines_KeepTheOldPositions()
    {
        var layout = EcamPresentation.LayoutCautions(
            [new DiagCaution("LLM", "Host not responding", DiagState.Caution, [new DiagAction("WOL magic pkt", "Sent 00:42")], T0),
             new DiagCaution("SIM", "SimConnect lost", DiagState.Warning, [], T0)], 24, 58, 454);

        Assert.Equal([58, 82, 118], layout.Lines.Select(l => l.Top));
        Assert.Equal("LLM   HOST NOT RESPONDING", layout.Lines[0].Text);
        Assert.Equal("grp-ttl st-warning", layout.Lines[2].CssClass);
    }

    [Fact]
    public void CautionLayout_CutAtMaxY_KeepsTheFirstItems_AndEndsWithMore()
    {
        var cautions = Enumerable.Range(0, 12).Select(i => i == 1
            ? LongCaution
            : new DiagCaution("SYS", $"Caution {i}", i == 0 ? DiagState.Warning : DiagState.Caution, [new DiagAction("Check", "It")], T0)).ToList();
        var layout = EcamPresentation.LayoutCautions(cautions, 24, 58, 454);

        Assert.True(layout.Clipped);
        Assert.Equal("SYS   CAUTION 0", layout.Lines[0].Text);                       // the first item always shows
        Assert.Equal("grp-ttl st-warning", layout.Lines[0].CssClass);
        Assert.All(layout.Lines, l => Assert.True(l.Top <= 454, $"a line starts at {l.Top}, below the limit"));
        var shown = layout.Lines.Count(l => l.IsTitleStart);
        Assert.InRange(shown, 2, 11);
        Assert.Equal(12 - shown, layout.HiddenCautions);
        Assert.Equal($"+{12 - shown} MORE", layout.Lines[^1].Text);
        Assert.Equal("grp-ttl more-cue", layout.Lines[^1].CssClass);
        Assert.True(layout.Lines[^1].Top > layout.Lines[^2].Top, "MORE is below the last shown line");

        // Nothing hidden = no MORE line.
        Assert.DoesNotContain(EcamPresentation.LayoutCautions([cautions[0]], 24, 58, 454).Lines, l => l.Text.Contains("MORE", StringComparison.Ordinal));
        // Only action lines cut (the one caution's title shows): MORE with no count.
        var tall = new DiagCaution("SYS", "One", DiagState.Caution, [.. Enumerable.Range(0, 30).Select(i => new DiagAction($"Step {i}", "Do"))], T0);
        var cut = EcamPresentation.LayoutCautions([tall], 24, 58, 454);
        Assert.Equal(0, cut.HiddenCautions);
        Assert.Equal("MORE", cut.Lines[^1].Text);
    }

    [Fact]
    public void Wrap_CutsAWordLongerThanALine_AndNeverReturnsNothing()
    {
        var lines = EcamPresentation.Wrap("AB " + new string('X', 30), 12);
        Assert.All(lines, l => Assert.True(l.Length <= 12, l));
        Assert.Equal("AB" + new string('X', 30), string.Concat(lines.Select(l => l.Trim())));
        Assert.Equal([""], EcamPresentation.Wrap("", 12));
        Assert.Equal(["SHORT"], EcamPresentation.Wrap("SHORT", 12));
    }

    [Fact]
    public async Task StatusPage_LongCaution_IsDrawnAsBoundedLines_LeftOfTheDivider()
    {
        var snap = Populated() with { Cautions = [LongCaution, .. Enumerable.Range(0, 12).Select(i => new DiagCaution("SYS", $"Caution {i}", DiagState.Caution, [new DiagAction("Check", "It")], T0))] };
        var html = await RenderAsync<EcamStatusPage>(new Dictionary<string, object?> { ["Snap"] = snap });

        // Each line of the left column has a width that ends at 428, left of the divider at 440.
        var lines = Regex.Matches(html, @"class=""abs (?:grp-ttl (?:st-|more-cue)|act c-(?:cyan|green))[^""]*"" style=""left:(24|42)px;top:(\d+)px;width:(\d+)px;white-space:pre;overflow:hidden"">([^<]*)<");
        Assert.True(lines.Count > 6);
        Assert.All(lines, m => Assert.Equal(428, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) + int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)));
        Assert.All(lines, m => Assert.True(System.Net.WebUtility.HtmlDecode(m.Groups[4].Value).Length <= EcamPresentation.CautionActionChars));
        Assert.DoesNotContain("RECOGNITION SERVER DOES NOT ANSWER ON THE CONFIGURED ADDRESS", html, StringComparison.Ordinal); // not on one line
        Assert.Contains("VOICE   RECOGNITION SERVER DOES NOT ANSWER", html, StringComparison.Ordinal);
        Assert.Matches(@">\+\d+ MORE<", html);
        Assert.All(lines, m => Assert.True(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) + 22 <= EcamStatusPage.ScenarioRowTop));

        // The right column's lines and the scenario lines are bounded too (466 + 240 = 706 of 720).
        Assert.DoesNotMatch(@"class=""abs grp-ttl st-caution"" style=""left:466px;top:\d+px""", html);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ProsimCompanion.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Fact]
    public void Presentation_ClassMap_AndTextRules()
    {
        Assert.Equal("st-normal", EcamPresentation.StateClass(DiagState.Normal));
        Assert.Equal("st-caution", EcamPresentation.StateClass(DiagState.Caution));
        Assert.Equal("st-warning", EcamPresentation.StateClass(DiagState.Warning));
        Assert.Equal("st-na", EcamPresentation.StateClass(DiagState.NotApplicable));
        Assert.Equal("st-nodata", EcamPresentation.StateClass(DiagState.NoData));
        Assert.Equal(("0.8.0-", "RC.10"), EcamPresentation.VersionParts("0.8.0-rc.10"));
        Assert.Equal(("1.0.0", ""), EcamPresentation.VersionParts("1.0.0"));
        Assert.Equal(("02", "14"), EcamPresentation.UptimeParts(TimeSpan.FromMinutes(134)));
        Assert.Equal("- WOL MAGIC PKT ....... SENT 00:42", EcamPresentation.DottedAction(new DiagAction("WOL MAGIC PKT", "SENT 00:42")));

        var geometry = EcamPresentation.Gauge(new DiagGauge("e2e", 1840, 0, 5000, 2500, 4000, "MS"));
        Assert.NotNull(geometry.Needle);
        Assert.NotNull(geometry.WarningArcPath);
        Assert.Equal("1840", geometry.ValueText);
        Assert.Equal("st-normal", geometry.ValueClass);
        var empty = EcamPresentation.Gauge(new DiagGauge("gpu", null, 0, 100, 90, 100, "%"));
        Assert.Null(empty.Needle);
        Assert.Null(empty.WarningArcPath);
        Assert.Equal("XX", empty.ValueText);
    }

    [Fact]
    public async Task NavBadge_ShowsOnlyWithCautions_RedWithWarnings()
    {
        var none = await RenderAsync<EcamNavBadge>(new Dictionary<string, object?> { ["Memo"] = DiagnosticsSnapshot.Empty.Memo });
        Assert.DoesNotContain("side-badge", none, StringComparison.Ordinal);

        var amber = await RenderAsync<EcamNavBadge>(new Dictionary<string, object?> { ["Memo"] = DiagnosticsSnapshot.Empty.Memo with { CautionCount = 3 } });
        Assert.Contains("side-badge", amber, StringComparison.Ordinal);
        Assert.DoesNotContain("is-warning", amber, StringComparison.Ordinal);
        Assert.Contains(">3<", amber, StringComparison.Ordinal);

        var red = await RenderAsync<EcamNavBadge>(new Dictionary<string, object?> { ["Memo"] = DiagnosticsSnapshot.Empty.Memo with { CautionCount = 2, WarningCount = 1 } });
        Assert.Contains("side-badge is-warning", red, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "VOICE")]
    [InlineData("sim", "SIM")]
    [InlineData("status", "STATUS")]
    [InlineData("nonsense", "VOICE")]
    public async Task DiagnosticsRoute_RendersTheRequestedPage_WithTheSelector(string? page, string expectedTitle)
    {
        var store = new DiagnosticsStore();
        store.Publish(Populated());
        var html = await RenderAsync<ProsimCompanion.Web.Pages.Diagnostics>(
            new Dictionary<string, object?> { ["Page"] = page },
            services =>
            {
                services.AddSingleton(store);
                services.AddSingleton<IOptionsMonitor<DiagnosticsOptions>>(new FixedOptionsMonitor<DiagnosticsOptions>(new DiagnosticsOptions()));
                services.AddSingleton(Mock.Of<IJSRuntime>());
            });

        Assert.Contains($"ecam-title\" style=\"left:", html, StringComparison.Ordinal);
        Assert.Contains($">{expectedTitle}</div>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"diagnostics/voice\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"diagnostics/status\"", html, StringComparison.Ordinal);
        Assert.Contains("sel-active", html, StringComparison.Ordinal);
        Assert.Contains("id=\"ecam-stage\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnostics.pageTitle", html, StringComparison.Ordinal);
    }

    [Fact]
    public void A320Anchors_LieInsideTheDrawing_AndOnTheRightSurfaces()
    {
        foreach (var (name, point) in A320Anchors.All)
        {
            Assert.InRange(point.X, 0, A320TopView.ViewBoxWidth);
            Assert.InRange(point.Y, 0, A320TopView.ViewBoxHeight);
        }

        // Doors sit between the fuselage lines; the refuel panel is outboard of the fuselage on
        // the right wing (the wing spans x 910–1581, y 565–997 in the trace).
        foreach (var door in new[] { A320Anchors.Door1L, A320Anchors.Door4L })
        {
            Assert.InRange(door.X, A320TopView.FuselageLeft, A320TopView.FuselageLeft + 40);
        }

        foreach (var door in new[] { A320Anchors.Door1R, A320Anchors.Door4R })
        {
            Assert.InRange(door.X, A320TopView.FuselageRight - 40, A320TopView.FuselageRight);
        }

        Assert.InRange(A320Anchors.RefuelPanel.X, 910, 1581);
        Assert.InRange(A320Anchors.RefuelPanel.Y, 565, 997);
        Assert.True(A320Anchors.NoseTip.Y < A320Anchors.GpuReceptacle.Y && A320Anchors.GpuReceptacle.Y < A320Anchors.Door1R.Y);
    }

    [Fact]
    public async Task RemotePage_OneBoxPerMixerAgent_WithVoicemeeterAndChannels()
    {
        var html = Flat(await RenderAsync<EcamRemotePage>(new Dictionary<string, object?> { ["Snap"] = Populated() }));

        // Numbered square + name in the state colour, the state word under the name.
        Assert.Contains("sq agent-sq st-normal", html, StringComparison.Ordinal);
        Assert.Contains("agent-name st-normal\" style=\"left:568px;top:188px\">VOICEMEETER", html, StringComparison.Ordinal);
        Assert.Contains("agent-state c-cyan\" style=\"left:568px;top:208px\">CONNECTED", html, StringComparison.Ordinal);
        Assert.Contains("sq agent-sq st-caution", html, StringComparison.Ordinal);
        Assert.Contains("agent-name st-caution\" style=\"left:568px;top:226px\">MAC MINI", html, StringComparison.Ordinal);
        Assert.Contains("agent-state st-caution\" style=\"left:568px;top:246px\">LOST 42 S", html, StringComparison.Ordinal);
        Assert.Contains("LISTEN", html, StringComparison.Ordinal);
        Assert.Contains("· TLS", html, StringComparison.Ordinal);
        Assert.DoesNotContain("agent-box", html, StringComparison.Ordinal);
    }

    private static async Task<string> RenderByType(Type page, DiagnosticsSnapshot snap)
    {
        var parameters = new Dictionary<string, object?> { ["Snap"] = snap };
        return page == typeof(EcamVoicePage) ? await RenderAsync<EcamVoicePage>(parameters)
            : page == typeof(EcamSimPage) ? await RenderAsync<EcamSimPage>(parameters)
            : page == typeof(EcamRemotePage) ? await RenderAsync<EcamRemotePage>(parameters)
            : page == typeof(EcamGsxPage) ? await RenderAsync<EcamGsxPage>(parameters)
            : page == typeof(EcamPanelsPage) ? await RenderAsync<EcamPanelsPage>(parameters)
            : await RenderAsync<EcamStatusPage>(parameters);
    }

    private static int CountOf(string html, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
