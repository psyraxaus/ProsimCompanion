using System.Text.Json;
using ProsimCompanion.Core.Logging;
using ProsimCompanion.Reduce;
using Xunit;

namespace ProsimCompanion.Core.Tests.Reduce;

/// <summary>
/// The reducer's <c>gsx</c> section (2026-12-08): the GSX channel of the wire trace reduced to
/// verbs and result codes, unanswered commands, patches per state entry, unknown entries,
/// engine / startup events, every <c>startup.sid</c> with its JSON type, and gate.select
/// warnings. The fixture is a synthetic session made of the manual's own example frames (GSX
/// manual 4.1.2 p.270 hello, p.271 snapshot, p.276 gate.select, p.280 events, p.281 results,
/// p.290 §24.2 restart, p.291 App. E) — not a recorded flight.
/// </summary>
public sealed class GsxWireReducerTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 10, 0, 0, TimeSpan.FromMinutes(660));

    private readonly string _dir = Directory.CreateTempSubdirectory("pc-reduce-wire-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>One wire-trace line exactly as WireTraceService writes it: the direction and
    /// the frame as quoted strings, every quote of the frame preceded by a backslash.</summary>
    private static string Line(int second, string direction, string frame, string channel = GsxWireReducer.Channel)
        => CmTraceFormat.Line(
            Start.AddSeconds(second),
            $"\"{direction}\" \"{frame.Replace("\"", "\\\"", StringComparison.Ordinal)}\"",
            channel,
            $"Wire.{channel}",
            CmTraceFormat.SeverityInfo,
            7);

    private static string Fold(int second, int count)
        => CmTraceFormat.Line(
            Start.AddSeconds(second),
            $"\"<<\" (previous frame repeated {count} more times)",
            GsxWireReducer.Channel,
            $"Wire.{GsxWireReducer.Channel}",
            CmTraceFormat.SeverityInfo,
            7);

    /// <summary>The fixture trace. Two connections around an announced restart; the sid is a
    /// number in the first and — to show the type column — a string in the second.</summary>
    internal static string[] FixtureLines() =>
    [
        Line(0, "<<", """{"v":1,"type":"hello","ts":1718700000,"protocol":1,"engine":"couatl","sim":"MSFS","gsxRunning":true,"authRequired":false,"capabilities":["state","services","menu","prompts","billing","settings","handlerData","handlerSet","handlerAttributes","gate"]}"""),
        Line(0, ">>", """{"type":"subscribe","channels":["state"]}"""),
        Line(0, "<<", """{"v":1,"type":"result","ts":1718700000,"ok":true}"""),
        Line(1, "<<", """{"v":1,"type":"snapshot","ts":1718700000,"services":[{"id":"Refueling","state":"available","stateRaw":1}],"menuShown":false,"menu":{"title":"","entries":[]},"message":{"text":"","visible":false},"simbrief":{"status":"loaded","error":"","gen":3},"simBrief":{"origin":"LIML"},"commandIcons":{"RESTART_COUATL":"data:image/png(812 bytes)"},"statusHtml":"<div class=\"status-line\">Parked</div>","receipt":null,"settings":{"tabs":[]},"prompt":null,"search":{"active":false,"session":0},"startup":{"active":false,"bars":[],"sid":1718700000123},"handlerData":{"airport":{"icao":"LIML"},"gate":null},"state":5,"stateText":"Parked","airport":{"icao":"LIML"},"parking":"Gate 3","aircraft":"Airbus A320","airline":"","operators":{},"billing":{},"gateProperties":{},"weatherRadar":{"on":true}}"""),
        Line(5, ">>", """{"type":"command","id":"s-1","verb":"service.trigger","args":{"service":"Refueling"}}"""),
        Line(5, "<<", """{"v":1,"type":"result","ts":1718700005,"id":"s-1","ok":true}"""),
        Line(5, "<<", """{"v":1,"type":"patch","ts":1718700005,"path":"/menuShown","value":true}"""),
        Line(6, "<<", """{"v":1,"type":"patch","ts":1718700006,"path":"/services","value":[{"id":"Refueling","state":"requested","stateRaw":4}]}"""),
        Line(7, "<<", """{"v":1,"type":"patch","ts":1718700007,"path":"/services","value":[{"id":"Refueling","state":"performing","stateRaw":5,"progress":{"current":0,"total":100,"unit":"%"}}]}"""),
        Fold(9, 4),
        Line(10, "<<", """{"v":1,"type":"event","ts":1718700010,"topic":"menu","action":"shown"}"""),
        Line(11, ">>", """{"type":"command","id":"m-2","verb":"menu.pick","args":{"index":2}}"""),
        Line(11, "<<", """{"v":1,"type":"result","ts":1718700011,"id":"m-2","ok":false,"error":{"code":"disabled","message":"entry is disabled"}}"""),
        Line(12, ">>", """{"type":"command","id":"g-3","verb":"gate.select","args":{"gate":12,"revokeServices":false,"force":false}}"""),
        Line(12, "<<", """{"v":1,"type":"result","ts":1718700012,"id":"g-3","ok":true,"payload":{"code":"ok","status":"prepared","gate":{"uiName":"Gate A12","gate":"A12","number":12,"bglName":"Parking 12"},"warnings":["too_small"]}}"""),
        Line(13, ">>", """{"type":"command","id":"g-4","verb":"gate.select","args":{"gate":"Gate Z9","revokeServices":false,"force":false}}"""),
        Line(13, "<<", """{"v":1,"type":"result","ts":1718700013,"id":"g-4","ok":false,"error":{"code":"not_found","message":"no parking matched"}}"""),
        Line(14, ">>", """{"type":"command","id":"m-5","verb":"menu.close"}"""),
        Line(15, "<<", """{"v":1,"type":"patch","ts":1718700015,"path":"/futureThing","value":{"x":1}}"""),
        Line(20, "<<", """{"v":1,"type":"event","ts":1718700020,"topic":"engine","gsxRunning":false,"restarting":true}"""),
        Line(22, "<<", """{"v":1,"type":"hello","ts":1718700022,"protocol":1,"engine":"couatl","sim":"MSFS","gsxRunning":false,"authRequired":false,"capabilities":["state","gate","handlerData"]}"""),
        Line(22, ">>", """{"type":"subscribe","channels":["state"]}"""),
        Line(22, "<<", """{"v":1,"type":"result","ts":1718700022,"ok":true}"""),
        Line(22, "<<", """{"v":1,"type":"snapshot","ts":1718700022,"services":[],"startup":{"active":true,"bars":[{"i":1,"label":"Loading airports","progress":40}],"sid":"B-2"}}"""),
        Line(23, "<<", """{"v":1,"type":"event","ts":1718700023,"topic":"startup","model":{"active":true,"bars":[{"i":1,"label":"Loading airports","progress":100}],"sid":"B-2"}}"""),
        Line(24, "<<", """{"v":1,"type":"event","ts":1718700024,"topic":"startup","model":{"active":false,"bars":[]}}"""),
        Line(25, "<<", """{"v":1,"type":"event","ts":1718700025,"topic":"engine","gsxRunning":true}"""),
        Line(26, "<<", """{"v":1,"type":"patch","ts":1718700026,"path":"/menu","value":{"title":"Activate Serv"""), // a frame cut short
        Line(27, "<<", """{"data":{"dataRef":{"writeBool":false}}}""", channel: "Gateway"), // another channel: not GSX
    ];

    private static GsxWireReport Reduced()
        => GsxWireReducer.Reduce(CmTraceParser.Parse(string.Join("\r\n", FixtureLines())))!;

    [Fact]
    public void Frames_AreCounted_ByDirection_AndTheOtherChannelIsLeftOut()
    {
        var gsx = Reduced();

        Assert.Equal(7, gsx.FramesSent);     // 2 subscribe + 5 command
        Assert.Equal(20, gsx.FramesReceived); // the Gateway line is not counted
        Assert.Equal(4, gsx.RepeatedFramesFolded);
        Assert.Equal(Start.ToUniversalTime(), gsx.FirstFrame);
        Assert.Equal(Start.AddSeconds(26).ToUniversalTime(), gsx.LastFrame);
        Assert.Equal(2, gsx.Snapshots);
        Assert.Contains(gsx.Notes, n => n.StartsWith("1 frame(s) did not parse", StringComparison.Ordinal));
    }

    [Fact]
    public void Verbs_CarryTheirResultCodes_AndTheUnansweredCommandIsListed()
    {
        var gsx = Reduced();

        Assert.Equal(["gate.select", "menu.close", "menu.pick", "service.trigger"], gsx.Verbs.Keys);
        Assert.Equal(2, gsx.Verbs["gate.select"].Sent);
        Assert.Equal(1, gsx.Verbs["gate.select"].Results["ok"]);
        Assert.Equal(1, gsx.Verbs["gate.select"].Results["not_found"]);
        Assert.Equal(1, gsx.Verbs["menu.pick"].Results["disabled"]);
        Assert.Equal(1, gsx.Verbs["service.trigger"].Results["ok"]);
        Assert.Equal(1, gsx.Verbs["menu.close"].Sent);
        Assert.Empty(gsx.Verbs["menu.close"].Results);

        var open = Assert.Single(gsx.CommandsWithoutResult);
        Assert.Equal("menu.close", open.Verb);
        Assert.Equal("m-5", open.Id);
        Assert.Null(open.Args);
        Assert.Equal(Start.AddSeconds(14).ToUniversalTime(), open.At);
    }

    [Fact]
    public void Patches_AreCountedPerStateEntry_AndUndocumentedEntriesAreNamed()
    {
        var gsx = Reduced();

        Assert.Equal(2, gsx.PatchesByStateEntry["services"]);
        Assert.Equal(1, gsx.PatchesByStateEntry["menuShown"]);
        Assert.Equal(1, gsx.PatchesByStateEntry["futureThing"]);
        Assert.False(gsx.PatchesByStateEntry.ContainsKey("menu")); // the cut frame did not parse

        // Only what the manual does not list: "simbrief" AND "simBrief" are both documented.
        Assert.Equal(["futureThing", "weatherRadar"], gsx.UnknownStateEntries.Keys);
        Assert.Equal(1, gsx.UnknownStateEntries["weatherRadar"]);
    }

    [Fact]
    public void EngineAndStartupEvents_AndHellos_AreReported()
    {
        var gsx = Reduced();

        Assert.Equal(2, gsx.Hellos.Count);
        Assert.True(gsx.Hellos[0].GsxRunning);
        Assert.False(gsx.Hellos[0].AuthRequired);
        Assert.Equal(10, gsx.Hellos[0].Capabilities.Count);
        Assert.False(gsx.Hellos[1].GsxRunning);

        Assert.Equal(2, gsx.EngineEvents.Count);
        Assert.True(gsx.EngineEvents[0].Restarting);
        Assert.False(gsx.EngineEvents[0].GsxRunning);
        Assert.False(gsx.EngineEvents[1].Restarting);
        Assert.True(gsx.EngineEvents[1].GsxRunning);
        Assert.Equal(2, gsx.StartupEvents);
        Assert.Equal(1, gsx.OtherEvents["menu"]);
    }

    [Fact]
    public void EveryStartupSid_IsListedOncePerChange_WithItsJsonType()
    {
        var gsx = Reduced();

        Assert.Equal(2, gsx.StartupSids.Count);
        Assert.Equal(("1718700000123", "number", "snapshot"), (gsx.StartupSids[0].Value, gsx.StartupSids[0].JsonType, gsx.StartupSids[0].Source));
        Assert.Equal(("B-2", "string", "snapshot"), (gsx.StartupSids[1].Value, gsx.StartupSids[1].JsonType, gsx.StartupSids[1].Source));
        Assert.Equal(Start.AddSeconds(22).ToUniversalTime(), gsx.StartupSids[1].At);
    }

    [Fact]
    public void GateSelectWarnings_AreQuoted_WithTheGateGsxNamed()
    {
        var warning = Assert.Single(Reduced().GateSelectWarnings);

        Assert.Equal(["too_small"], warning.Warnings);
        Assert.Equal("Gate A12", warning.Gate);
        Assert.Equal("""{"gate":12,"revokeServices":false,"force":false}""", warning.Args);
    }

    [Fact]
    public void NoGsxLine_GivesNoSection()
    {
        Assert.Null(GsxWireReducer.Reduce([]));
        Assert.Null(GsxWireReducer.Reduce(CmTraceParser.Parse(Line(0, "<<", """{"data":{}}""", channel: "Gateway"))));
    }

    [Theory]
    [InlineData("""{"a":"x"}""")]
    [InlineData("""{"statusHtml":"<div class=\"status-line\">Parked</div>"}""")] // an escaped quote inside a JSON string
    [InlineData("""{"path":"C:\\Program Files\\GSX\\"}""")]                        // a backslash before the closing quote
    public void TheWritersQuoting_IsUndoneExactly(string frame)
    {
        var entry = Assert.Single(CmTraceParser.Parse(Line(0, "<<", frame)));

        Assert.True(GsxWireReducer.TryReadLine(entry.Message, out var direction, out var read, out _));
        Assert.Equal("<<", direction);
        Assert.Equal(frame, read);
    }

    [Fact]
    public void Bundle_WithAWireTrace_GetsTheGsxSection_AndWithoutOneDoesNot()
    {
        var logs = Directory.CreateDirectory(Path.Combine(_dir, "logs")).FullName;
        File.WriteAllText(
            Path.Combine(logs, "ProsimCompanion-20261208.log"),
            CmTraceFormat.Line(Start, "Connected to GSX Remote API at ws://127.0.0.1:8744/", "GsxRemoteApiClient", "ProsimCompanion.Gsx.GsxRemoteApiClient", CmTraceFormat.SeverityInfo, 7) + "\r\n");

        using (var bare = BundleReader.Open(_dir))
        {
            Assert.Empty(bare.WireLogFiles);
            var without = Reducer.Run(bare, [], maxKb: 400);
            Assert.Null(without.Gsx);
            Assert.DoesNotContain("\"gsx\"", JsonSerializer.Serialize(without, ReduceReport.Json), StringComparison.Ordinal);
        }

        File.WriteAllText(Path.Combine(logs, "ProsimCompanion-wire-20261208.log"), string.Join("\r\n", FixtureLines()) + "\r\n");
        using var bundle = BundleReader.Open(_dir);
        Assert.Single(bundle.WireLogFiles);
        Assert.Single(bundle.LogFiles); // the wire trace is not an app log

        var report = Reducer.Run(bundle, [], maxKb: 400);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(report, ReduceReport.Json));
        var gsx = doc.RootElement.GetProperty("gsx");

        foreach (var name in new[] { "firstFrame", "lastFrame", "framesSent", "framesReceived", "repeatedFramesFolded", "hellos", "verbs", "commandsWithoutResult", "snapshots", "patchesByStateEntry", "unknownStateEntries", "engineEvents", "startupEvents", "otherEvents", "startupSids", "gateSelectWarnings", "notes" })
        {
            Assert.True(gsx.TryGetProperty(name, out _), $"gsx.{name} missing");
        }

        Assert.Equal("number", gsx.GetProperty("startupSids")[0].GetProperty("jsonType").GetString());
        Assert.Equal(1, gsx.GetProperty("verbs").GetProperty("gate.select").GetProperty("results").GetProperty("not_found").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("bundle").GetProperty("logFileCount").GetInt32());
    }
}
