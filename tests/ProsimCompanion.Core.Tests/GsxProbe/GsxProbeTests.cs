using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx;
using ProsimCompanion.GsxProbe;
using ProsimCompanion.Reduce;
using Xunit;

namespace ProsimCompanion.Core.Tests.GsxProbe;

/// <summary>
/// tools/GsxProbe (2026-12-08): the read-only capture the owner runs once on the sim PC. Its
/// logic files are compiled into this project (linked), so the rules that make it safe are
/// tested here: it sends nothing but <c>subscribe</c> and <c>state.get</c>, it keeps no
/// text-type setting value, and its shapes and summary are what the next features will read.
/// Fixtures are built from the manual's examples (GSX manual 4.1.2 p.270-276, §8.9, §8.13).
/// </summary>
public sealed class GsxProbeTests
{
    private const string SecretUser = "MY-SIMBRIEF-USER";
    private const string SecretPath = "C:\\\\Users\\\\secret\\\\GSX";

    // ---- read-only on the wire ----

    [Fact]
    public void AllowedSends_AreSubscribeAndStateGet_AndNothingElse()
        => Assert.Equal(["subscribe", "state.get"], GsxProbeWire.AllowedSends);

    [Theory]
    [InlineData("settings.set")]
    [InlineData("settings.action")]
    [InlineData("settings.get")]
    [InlineData("settings.audioCheck")]
    [InlineData("menu.open")]
    [InlineData("menu.home")]
    [InlineData("menu.toggle")]
    [InlineData("menu.close")]
    [InlineData("menu.pick")]
    [InlineData("menu.search")]
    [InlineData("prompt.answer")]
    [InlineData("gate.select")]
    [InlineData("handler.set")]
    [InlineData("command.run")]
    [InlineData("input.submit")]
    [InlineData("input.cancel")]
    [InlineData("invoice.seen")]
    [InlineData("service.trigger")]
    [InlineData("service.bypass")]
    [InlineData("pair")]
    [InlineData("unsubscribe")]
    [InlineData("STATE.GET")]
    [InlineData("")]
    public void Frame_RefusesEverythingElse(string send)
    {
        var refusal = Assert.Throws<InvalidOperationException>(() => GsxProbeWire.Frame(send));
        Assert.Contains("read-only", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Frame_TheTwoAllowedSends_AreExactlyTheseFrames()
    {
        Assert.Equal("""{"type":"subscribe","channels":["state","prompts","toasts"]}""", GsxProbeWire.Frame("subscribe"));
        Assert.Equal("""{"type":"command","id":"probe-state-get","verb":"state.get"}""", GsxProbeWire.Frame("state.get"));
        Assert.All(GsxProbeWire.AllowedSends, send => Assert.True(GsxProbeWire.IsAllowedFrame(GsxProbeWire.Frame(send))));
    }

    [Theory]
    [InlineData("""{"type":"command","id":"x","verb":"settings.set","args":{"key":"a","value":1}}""")]
    [InlineData("""{"type":"command","id":"x","verb":"menu.open"}""")]
    [InlineData("""{"type":"command","id":"x","verb":"gate.select","args":{"gate":12}}""")]
    [InlineData("""{"type":"command","id":"x","verb":"handler.set","args":{"target":"gate","name":"a","value":true}}""")]
    [InlineData("""{"type":"command","id":"x","verb":"command.run","args":{"command":"RESTART_COUATL"}}""")]
    [InlineData("""{"type":"command","id":"x","verb":"input.submit","args":{"gen":1,"text":"a"}}""")]
    [InlineData("""{"type":"command","id":"x","verb":"state.get","args":{}}""")] // state.get takes no arguments
    [InlineData("""{"type":"command","id":"x"}""")]
    [InlineData("""{"type":"pair","token":"t"}""")]
    [InlineData("""{"type":"unsubscribe","channels":["state"]}""")]
    [InlineData("""{"type":"subscribe","verb":"menu.open"}""")]
    [InlineData("""["subscribe"]""")]
    [InlineData("not json")]
    public void IsAllowedFrame_RefusesAnyOtherFrame(string frame)
        => Assert.False(GsxProbeWire.IsAllowedFrame(frame));

    [Fact]
    public void TheToolsSource_HasOneSocketSend_AndNoSimConnectWrite()
    {
        // The proof by reading: the only socket write is the guarded one, and the SimConnect
        // side defines no data to set and sends no event.
        var folder = Path.Combine(RepoRoot(), "tools", "GsxProbe");
        var sources = Directory.GetFiles(folder, "*.cs").ToDictionary(file => Path.GetFileName(file)!, File.ReadAllText);
        Assert.Equal(["GsxProbeCore.cs", "GsxProbeSession.cs", "Program.cs"], sources.Keys.Order(StringComparer.Ordinal));

        var all = string.Concat(sources.Values);
        foreach (var forbidden in new[] { "SetDataOnSimObject", "TransmitClientEvent", "MapClientEventToSimEvent", "SetClientData", "MenuAddItem", "AddClientEventToNotificationGroup" })
        {
            Assert.DoesNotContain(forbidden + "(", all, StringComparison.Ordinal);
        }

        Assert.Equal(1, Occurrences(all, "socket.SendAsync("));
        Assert.Equal(1, Occurrences(sources["GsxProbeSession.cs"], "socket.SendAsync("));
        Assert.Contains("GsxProbeWire.Frame(send)", sources["GsxProbeSession.cs"], StringComparison.Ordinal);
        // Self-contained: the tool references no app project (no hosting, no DI, no Gsx assembly).
        Assert.DoesNotContain("ProjectReference", File.ReadAllText(Path.Combine(folder, "GsxProbe.csproj")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[gsx]\nremote_server_port = 9123\n", 9123)]
    [InlineData("[other]\nremote_server_port = 9123\n[GSX]\nRemote_Server_Port=8800 ; note\n", 8800)]
    [InlineData("[gsx]\nremote_server_port = zero\n", 8744)]
    [InlineData("", 8744)]
    public void ParsePort_IsTheAppsRule(string ini, int expected)
    {
        Assert.Equal(expected, GsxProbeWire.ParsePort(ini));
        Assert.Equal(ProsimCompanion.Gsx.Transport.CouatlPortLocator.ParsePort(ini), GsxProbeWire.ParsePort(ini));
    }

    // ---- what is kept ----

    private const string SettingsJson =
        """
        { "tabs": [
            { "id": "simulation", "label": "Simulation", "subtabs": [
              { "id": "services", "label": "Services", "fields": [
                { "type": "toggle", "key": "multiple_trips", "label": "Multiple Trips", "tooltip": "…", "value": 1 },
                { "type": "range", "key": "cargo_load_scale", "label": "ULD/Cargo load realism", "value": 0.75, "min": 0, "max": 1, "step": 0.05, "unit": "%", "float": true },
                { "type": "choice", "key": "refuel_mode", "label": "Refueling", "value": "progressive", "choices": [["instant","Instant"],["progressive","Progressive"]] },
                { "type": "text", "key": "simbrief_username", "label": "SimBrief username", "value": "MY-SIMBRIEF-USER", "maxlength": 64, "placeholder": "your SimBrief alias" },
                { "type": "separator", "label": "Paths" },
                { "type": "info", "label": "Profiles folder", "value": "C:\\Users\\secret\\GSX", "buttons": [ { "key": "open_profiles", "button": "Open", "disabled": false } ] },
                { "type": "action", "key": "reset_diag", "label": "Reset diagnostics", "button": "Reset", "disabled": true }
              ] } ] },
            { "id": "diagnostic", "label": "Diagnostic", "fields": [
                { "type": "toggle", "key": "logging", "label": "Logging", "value": 0 } ] }
        ] }
        """;

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Settings_KeepsSwitchNumberAndChoiceValues_AndDropsText()
    {
        var fields = GsxProbeShapes.Settings(Parse(SettingsJson));
        JsonObject Field(string id) => fields.Select(f => f!.AsObject()).Single(f => f["field"]?.GetValue<string>() == id);

        Assert.Equal(8, fields.Count);
        Assert.Equal(1, Field("multiple_trips")["value"]!.GetValue<int>());
        Assert.Equal("services", Field("multiple_trips")["subtab"]!.GetValue<string>());
        Assert.Equal(0.75, Field("cargo_load_scale")["value"]!.GetValue<double>());
        Assert.Equal(1, Field("cargo_load_scale")["max"]!.GetValue<int>());
        Assert.Equal("%", Field("cargo_load_scale")["unit"]!.GetValue<string>());
        Assert.Equal("progressive", Field("refuel_mode")["value"]!.GetValue<string>());
        Assert.Equal("""[["instant","Instant"],["progressive","Progressive"]]""", Field("refuel_mode")["choices"]!.ToJsonString());
        Assert.Equal(0, Field("logging")["value"]!.GetValue<int>());
        Assert.Null(Field("logging")["subtab"]);

        // A text field: its name, type and label — never its value.
        var text = Field("simbrief_username");
        Assert.Equal("text", text["type"]!.GetValue<string>());
        Assert.Null(text["value"]);
        Assert.False(text["valueKept"]!.GetValue<bool>());
        Assert.Equal("string", text["valueType"]!.GetValue<string>());
        Assert.Equal(64, text["maxlength"]!.GetValue<int>());

        // An info row's value (a folder) is dropped too; its buttons are kept by name.
        var info = fields.Select(f => f!.AsObject()).Single(f => f["type"]!.GetValue<string>() == "info");
        Assert.Null(info["value"]);
        Assert.Equal("""["open_profiles"]""", info["buttons"]!.ToJsonString());
        Assert.True(Field("reset_diag")["disabled"]!.GetValue<bool>());

        var json = fields.ToJsonString();
        Assert.DoesNotContain(SecretUser, json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("your SimBrief alias", json, StringComparison.Ordinal); // placeholders are text as well

        Assert.Equal(
            new SortedDictionary<string, int>(StringComparer.Ordinal) { ["action"] = 1, ["choice"] = 1, ["info"] = 1, ["range"] = 1, ["separator"] = 1, ["text"] = 1, ["toggle"] = 2 },
            GsxProbeShapes.SettingsCountByType(fields));
    }

    [Theory]
    [InlineData("""{ "tabs": [ { "id": "a", "fields": [ { "type": "newkind", "key": "k", "label": "L", "value": "free text" } ] } ] }""")]
    [InlineData("""{ "tabs": [ { "id": "a", "fields": [ { "type": "toggle", "key": "k", "label": "L", "value": { "nested": "free text" } } ] } ] }""")]
    public void Settings_AnUnknownType_OrAStructuredValue_IsNotKept(string json)
    {
        var field = Assert.Single(GsxProbeShapes.Settings(Parse(json)))!.AsObject();

        Assert.Null(field["value"]);
        Assert.False(field["valueKept"]!.GetValue<bool>());
        Assert.DoesNotContain("free text", field.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_ThatIsNotTheDocumentedShape_IsAnEmptyList()
    {
        Assert.Empty(GsxProbeShapes.Settings(Parse("null")));
        Assert.Empty(GsxProbeShapes.Settings(Parse("""{ "tabs": "x" }""")));
    }

    [Fact]
    public void Shape_IsTheMemberTree_TwoLevelsDeep()
    {
        var value = Parse(
            """
            { "icao": "KJFK", "elevation": 13, "open": true, "nothing": null,
              "position": { "lat": 40.6, "lon": -73.7, "datum": { "name": "WGS84", "epoch": { "y": 2026 } } },
              "parkings": [ { "uiName": "Gate 1", "number": 1, "size": { "w": 36 } }, { "uiName": "Gate 2" } ],
              "runways": [], "codes": ["A", "B"] }
            """);

        Assert.Equal(
            """{"icao":"string","elevation":"number","open":"boolean","nothing":"null","position":{"lat":"number","lon":"number","datum":"object{2}"},"parkings":{"$array":2,"$of":{"uiName":"string","number":"number","size":"object{1}"}},"runways":"array[0]","codes":{"$array":2,"$of":"string"}}""",
            GsxProbeShapes.Shape(value, 2).ToJsonString());

        Assert.Equal("\"object{8}\"", GsxProbeShapes.Shape(value, 0).ToJsonString());
        Assert.Equal("\"string\"", GsxProbeShapes.Shape(Parse("\"secret text\""), 2).ToJsonString());
    }

    [Fact]
    public void Shape_WithNumbersAndBools_KeepsThoseValues_NeverText()
    {
        var billing = Parse("""{ "running": true, "total": 214.5, "currency": "USD", "items": [ { "name": "Fuel", "amount": 200 } ] }""");

        Assert.Equal(
            """{"running":true,"total":214.5,"currency":"string","items":{"$array":1,"$of":{"name":"string","amount":200}}}""",
            GsxProbeShapes.Shape(billing, 2, keepNumbersAndBools: true).ToJsonString());
    }

    private const string HandlerDataJson =
        """
        { "aircraft": { "icaoType": "A320", "title": "ProSim A320 SECRET LIVERY", "handlerName": "ProSim_Handler", "refueling": false,
                        "maxPassengers": 180, "isCargo": false, "exits": [ {}, {} ], "fuelPos": [1.0, 2.0, 3.0] },
          "handler": { "waterTruckSkew": 30, "friendlyName": "SECRET NAME" },
          "airport": { "icao": "KJFK", "name": "John F Kennedy Intl", "parkings": [ { "uiName": "Gate 1" } ] },
          "gate": { "uiName": "Terminal 1 | Gate 1", "uiGateName": "Gate 1", "bglName": "Gate 1", "number": 1, "hasJetway": true, "operator": "SECRET OPERATOR" },
          "simbrief": { "callsign": "DAL123", "icao_airline": "DAL", "flight_number": "123", "originICAO": "KJFK", "destinationICAO": "KBOS",
                        "passengers": 180, "plan_ramp": 18230.0, "route": "SECRET ROUTE", "cpt": "SECRET CAPTAIN" },
          "future": null }
        """;

    [Fact]
    public void HandlerData_KeepsFieldNamesAndTypes_AndOnlyTheNamedValues()
    {
        var described = GsxProbeShapes.HandlerData(Parse(HandlerDataJson));

        Assert.Equal(
            """{"icaoType":"string","title":"string","handlerName":"string","refueling":"boolean","maxPassengers":"number","isCargo":"boolean","exits":"array[2]","fuelPos":"array[3]"}""",
            described["aircraft"]!["fields"]!.ToJsonString());
        Assert.Equal(
            """{"icaoType":"A320","handlerName":"ProSim_Handler","refueling":false,"maxPassengers":180,"isCargo":false}""",
            described["aircraft"]!["values"]!.ToJsonString());
        Assert.Equal(
            """{"callsign":"DAL123","icao_airline":"DAL","flight_number":"123","originICAO":"KJFK","destinationICAO":"KBOS","passengers":180}""",
            described["simbrief"]!["values"]!.ToJsonString());
        Assert.Equal(
            """{"uiName":"Terminal 1 | Gate 1","uiGateName":"Gate 1","bglName":"Gate 1","number":1}""",
            described["gate"]!["values"]!.ToJsonString());

        // airport and handler: names and types only.
        Assert.Null(described["airport"]!["values"]);
        Assert.Equal("""{"icao":"string","name":"string","parkings":"array[1]"}""", described["airport"]!["fields"]!.ToJsonString());
        Assert.Null(described["handler"]!["values"]);
        Assert.Equal("null", described["future"]!.GetValue<string>());

        Assert.DoesNotContain("SECRET", described.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("John F Kennedy", described.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Hello_IsKeptByAllowList()
    {
        var hello = GsxProbeShapes.Hello(Parse(
            """{ "v": 1, "type": "hello", "ts": 1, "protocol": 1, "engine": "couatl", "sim": "MSFS", "gsxRunning": true, "authRequired": false, "capabilities": ["state","gate"], "pairToken": "SECRET-TOKEN", "session": "SECRET" }"""));

        Assert.Equal("""{"protocol":1,"engine":"couatl","sim":"MSFS","gsxRunning":true,"authRequired":false,"capabilities":["state","gate"]}""", hello.ToJsonString());
    }

    [Fact]
    public void PatchValue_IsInFull_ExceptSettingsAndHandlerData_AndWithoutDataUris()
    {
        Assert.Equal(
            """{"title":"Activate Services","entries":["Request Refueling"],"icons":["data:image/png(3 bytes)"]}""",
            GsxProbeShapes.PatchValue("menu", Parse("""{"title":"Activate Services","entries":["Request Refueling"],"icons":["data:image/png;base64,QUJD"]}"""))!.ToJsonString());
        Assert.Equal("true", GsxProbeShapes.PatchValue("menuShown", Parse("true"))!.ToJsonString());

        Assert.DoesNotContain(SecretUser, GsxProbeShapes.PatchValue("settings", Parse(SettingsJson))!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", GsxProbeShapes.PatchValue("handlerData", Parse(HandlerDataJson))!.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"icons":["data:image/png;base64,QUJD","","data:image/svg+xml;base64,PHN2Zy8+"]}""")]
    [InlineData("""{"value":"<img src=\"data:image/svg+xml;base64,PHN2Zy8+\">"}""")]
    [InlineData("""{"v":1,"type":"result","ok":true}""")]
    public void StripDataUris_IsTheAppsRule(string frame)
        => Assert.Equal(ProsimCompanion.Gsx.Protocol.GsxWireText.StripDataUris(frame), GsxProbeShapes.StripDataUris(frame));

    // ---- the summary ----

    /// <summary>A snapshot built from the manual's example (p.270-271): the API entries and
    /// most inherited ones — without <c>gateProperties</c>, <c>receipt</c>, <c>prompt</c> and
    /// <c>commandIconsSvg</c>, and with one entry the manual does not have.</summary>
    private static string ManualSnapshot() =>
        $$"""
        { "v": 1, "type": "snapshot", "ts": 1718700000,
          "services": [ { "id": "Refueling", "displayName": "Refuel", "state": "available", "stateRaw": 1, "canTrigger": true, "progressText": "" } ],
          "menuShown": false,
          "menu": { "title": "", "entries": [] },
          "message": { "text": "", "visible": false },
          "simbrief": { "status": "loaded", "error": "", "gen": 3 },
          "commandIcons": { "RESTART_COUATL": "data:image/png;base64,QUJD" },
          "statusHtml": "<div class=\"status-line\">Parked</div>",
          "settings": {{SettingsJson}},
          "search": { "active": false, "session": 0 },
          "startup": { "active": false, "bars": [], "sid": 1718700000123 },
          "handlerData": {{HandlerDataJson}},
          "state": 5, "stateText": "Boarding",
          "airport": { "icao": "KJFK" }, "parking": "Gate A1",
          "aircraft": "Boeing 737-800", "airline": "American Airlines",
          "simBrief": { "origin": "KJFK", "destination": "KBOS" }, "operators": { "handling": "Menzies" }, "billing": { "total": 214.5, "running": true },
          "weatherRadar": { "on": true } }
        """;

    [Fact]
    public void Summary_ListsDocumentedButMissing_AndWhatIsNotInTheManual()
    {
        var frame = Parse(ManualSnapshot());
        var entries = GsxProbeShapes.StateEntries(frame).Select(m => m.Name).ToList();
        var settings = GsxProbeShapes.Settings(frame.GetProperty("settings"));

        var summary = GsxProbeShapes.Summary(entries, GsxProbeShapes.SidJsonType(frame.GetProperty("startup")), settings);

        Assert.Equal("""["commandIconsSvg","receipt","prompt","gateProperties"]""", summary["documentedButMissing"]!.ToJsonString());
        Assert.Equal("""["weatherRadar"]""", summary["notInTheManual"]!.ToJsonString());
        Assert.Equal("number", summary["sidJsonType"]!.GetValue<string>());
        Assert.Equal(8, summary["settingsFields"]!.GetValue<int>());
        Assert.Equal("""{"action":1,"choice":1,"info":1,"range":1,"separator":1,"text":1,"toggle":2}""", summary["settingsFieldsByType"]!.ToJsonString());
    }

    [Fact]
    public void Snapshot_KeepsTheCaseSensitivePairApart_AndNumbersOnlyWhereNamed()
    {
        var snapshot = GsxProbeShapes.Snapshot(Parse(ManualSnapshot()));

        Assert.Equal("""{"status":"string","error":"string","gen":3}""", snapshot["simbrief"]!["shape"]!.ToJsonString());      // the reload status: numbers kept
        Assert.Equal("""{"origin":"string","destination":"string"}""", snapshot["simBrief"]!["shape"]!.ToJsonString());        // the plan summary: shapes only
        Assert.Equal("""{"active":false,"bars":"array[0]","sid":1718700000123}""", snapshot["startup"]!["shape"]!.ToJsonString());
        Assert.Equal("""{"total":214.5,"running":true}""", snapshot["billing"]!["shape"]!.ToJsonString());
        Assert.Equal("""{"handling":"string"}""", snapshot["operators"]!["shape"]!.ToJsonString());
        Assert.Equal("string", snapshot["airline"]!["type"]!.GetValue<string>());
        Assert.Null(snapshot["airline"]!["shape"]);
        Assert.Equal("see settings", snapshot["settings"]!["shape"]!.GetValue<string>());
        Assert.Equal("see handlerData", snapshot["handlerData"]!["shape"]!.GetValue<string>());
        Assert.Equal("""{"$array":1,"$of":{"id":"string","displayName":"string","state":"string","stateRaw":"number","canTrigger":"boolean","progressText":"string"}}""", snapshot["services"]!["shape"]!.ToJsonString());
        Assert.Null(snapshot["v"]);
        Assert.Null(snapshot["type"]);

        var json = snapshot.ToJsonString();
        Assert.DoesNotContain(SecretUser, json, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", json, StringComparison.Ordinal);
        Assert.DoesNotContain("American Airlines", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDocumentedList_IsTheGuardsAndTheReducers()
        => Assert.Equal(
            GsxWireReducer.DocumentedStateEntries.Order(StringComparer.Ordinal),
            GsxProbeShapes.DocumentedStateEntries.Order(StringComparer.Ordinal));

    // ---- issue #44: does GSX recognise the stand? (commit Q) ----

    [Fact]
    public void Snapshot_KeepsTheParkingAndMenuEntriesInFull_AndStillRedactsSettingsAndHandlerData()
    {
        var snapshot = GsxProbeShapes.Snapshot(Parse(
            $$"""
            { "v": 1, "type": "snapshot", "ts": 1,
              "parking": "Terminal 5B (531-548)|Stand 546R",
              "airport": { "icao": "EGLL", "name": "Heathrow" },
              "gateProperties": { "hasJetway": true, "notes": "any text" },
              "menuShown": true,
              "menu": { "title": "Select Position at EGLL/Heathrow", "entries": ["Terminal 5B (531-548) ▶", "Search parking..."], "icons": ["data:image/png;base64,QUJD", ""] },
              "message": { "text": "Please select your parking position", "visible": true },
              "state": 3, "stateText": "Our airplane is taxing on ground",
              "airline": "British Airways",
              "settings": {{SettingsJson}},
              "handlerData": {{HandlerDataJson}} }
            """));

        Assert.Equal(["parking", "airport", "gateProperties", "menu", "menuShown", "message", "state", "stateText"], GsxProbeShapes.SnapshotValuesKept);
        Assert.Equal("Terminal 5B (531-548)|Stand 546R", snapshot["parking"]!["value"]!.GetValue<string>());
        Assert.Equal("""{"icao":"EGLL","name":"Heathrow"}""", snapshot["airport"]!["value"]!.ToJsonString());
        Assert.Equal("""{"hasJetway":true,"notes":"any text"}""", snapshot["gateProperties"]!["value"]!.ToJsonString());
        Assert.True(snapshot["menuShown"]!["value"]!.GetValue<bool>());
        Assert.Equal("Select Position at EGLL/Heathrow", snapshot["menu"]!["value"]!["title"]!.GetValue<string>());
        Assert.Equal("""["data:image/png(3 bytes)",""]""", snapshot["menu"]!["value"]!["icons"]!.ToJsonString()); // data URIs shortened
        Assert.Equal("Please select your parking position", snapshot["message"]!["value"]!["text"]!.GetValue<string>());
        Assert.Equal(3, snapshot["state"]!["value"]!.GetValue<int>());
        Assert.Equal("Our airplane is taxing on ground", snapshot["stateText"]!["value"]!.GetValue<string>());
        Assert.Null(snapshot["parking"]!["shape"]);

        // Everything else is as before: no value for an entry that is not on the list …
        Assert.Null(snapshot["airline"]!["value"]);
        Assert.DoesNotContain("British Airways", snapshot.ToJsonString(), StringComparison.Ordinal);
        // … and settings / handlerData are never kept in full, whatever the list says.
        Assert.Null(snapshot["settings"]!["value"]);
        Assert.Null(snapshot["handlerData"]!["value"]);
        Assert.DoesNotContain("settings", GsxProbeShapes.SnapshotValuesKept);
        Assert.DoesNotContain("handlerData", GsxProbeShapes.SnapshotValuesKept);
        Assert.DoesNotContain(SecretUser, snapshot.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", snapshot.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>A Terminal 5 stand as the handler proxy describes a gate (GSX manual 4.1.2
    /// p.207-208): identity, position, heading, MARS sub-position — and other fields.</summary>
    private const string Egll546R =
        """
        { "uiName": "Terminal 5B (531-548) | Stand 546R", "uiGateName": "Stand 546R", "bglName": "Parking 546", "number": 546,
          "activeMarsId": "R", "lat": 51.4721, "lon": -0.4861, "heading": 270.0, "index": 212, "type": "GATE_HEAVY",
          "parkingSystem": "VDGS", "radiusLeft": 32.5, "radiusRight": 32.5,
          "rectLength": 80.0, "hasJetway": true, "operator": "SECRET OPERATOR", "allParkingSystems": ["Marshaller", "VDGS"] }
        """;

    [Fact]
    public void HandlerData_KeepsTheGatesPositionHeadingAndMarsId_AndNothingElseOfTheGate()
    {
        var gate = GsxProbeShapes.HandlerData(Parse($$"""{ "gate": {{Egll546R}} }"""))["gate"]!;

        Assert.Equal(
            """{"uiName":"Terminal 5B (531-548) | Stand 546R","uiGateName":"Stand 546R","bglName":"Parking 546","number":546,"activeMarsId":"R","lat":51.4721,"lon":-0.4861,"heading":270.0,"index":212,"type":"GATE_HEAVY","parkingSystem":"VDGS","radiusLeft":32.5,"radiusRight":32.5}""",
            gate["values"]!.ToJsonString());
        // The other gate fields: name and type only.
        Assert.Equal("number", gate["fields"]!["rectLength"]!.GetValue<string>());
        Assert.Equal("boolean", gate["fields"]!["hasJetway"]!.GetValue<string>());
        Assert.Equal("string", gate["fields"]!["operator"]!.GetValue<string>());
        Assert.Equal("array[2]", gate["fields"]!["allParkingSystems"]!.GetValue<string>());
        Assert.DoesNotContain("SECRET", gate.ToJsonString(), StringComparison.Ordinal);

        // A centre stand: activeMarsId is null ("None") and is kept as that; fields GSX does not send are simply absent.
        var centre = GsxProbeShapes.HandlerData(Parse("""{ "gate": { "uiName": "Stand 546", "activeMarsId": null, "lat": 51.4721 } }"""))["gate"]!;
        Assert.Equal("""{"uiName":"Stand 546","activeMarsId":null,"lat":51.4721}""", centre["values"]!.ToJsonString());
    }

    [Theory]
    [InlineData(51.4721, -0.4861, 51.4721, -0.4861, 0.0, 0.01)]            // the same point
    [InlineData(51.0, 0.0, 52.0, 0.0, 111_195.1, 1.0)]                      // one degree of latitude
    [InlineData(0.0, 0.0, 0.0, 1.0, 111_195.1, 1.0)]                        // one degree of longitude on the equator
    [InlineData(51.5074, -0.1278, 48.8566, 2.3522, 343_556.0, 500.0)]       // London – Paris
    [InlineData(51.4721, -0.4861, 51.4721, -0.48574, 24.9, 0.2)]            // about 25 m east at Heathrow: GSX's default threshold (p.50)
    public void DistanceMeters_IsTheGreatCircleDistance(double lat1, double lon1, double lat2, double lon2, double expected, double tolerance)
    {
        Assert.InRange(GsxProbeGeo.DistanceMeters(lat1, lon1, lat2, lon2), expected - tolerance, expected + tolerance);
        Assert.InRange(GsxProbeGeo.DistanceMeters(lat2, lon2, lat1, lon1), expected - tolerance, expected + tolerance);
    }

    [Theory]
    [InlineData(270, 270, 0)]
    [InlineData(350, 10, 20)]
    [InlineData(10, 350, 20)]
    [InlineData(90, 270, 180)]
    [InlineData(0, 359.5, 0.5)]
    public void HeadingDifference_IsTheSmallerAngle(double a, double b, double expected)
        => Assert.Equal(expected, GsxProbeGeo.HeadingDifference(a, b), 3);

    [Fact]
    public void AddPosition_PutsAircraftGateAndDistanceIntoTheSummary_AndGivesTheLogLine()
    {
        var handlerData = GsxProbeShapes.HandlerData(Parse($$"""{ "gate": {{Egll546R}} }"""));
        var summary = new JsonObject();

        // The aircraft about 30 m east of GSX's gate position, 4° off its heading.
        var line = GsxProbeGeo.AddPosition(summary, handlerData, 51.4721, -0.48567, 274.0);

        Assert.Equal("distance to GSX gate: 29.8 m, heading diff 4°", line);
        Assert.Equal("""{"lat":51.4721,"lon":-0.48567,"hdg":274}""", summary["aircraft"]!.ToJsonString());
        Assert.Equal("""{"lat":51.4721,"lon":-0.4861,"hdg":270,"activeMarsId":"R","uiName":"Terminal 5B (531-548) | Stand 546R"}""", summary["gate"]!.ToJsonString());
        Assert.Equal(29.8, summary["distanceM"]!.GetValue<double>());
        Assert.Equal(4, summary["headingDiffDeg"]!.GetValue<double>());
    }

    [Fact]
    public void AddPosition_WithoutAGate_OrWithoutThePosition_GivesNoDistance()
    {
        var noGate = new JsonObject();
        Assert.Null(GsxProbeGeo.AddPosition(noGate, GsxProbeShapes.HandlerData(Parse("""{ "gate": null }""")), 51.4721, -0.4861, 270));
        Assert.NotNull(noGate["aircraft"]);
        Assert.Null(noGate["gate"]);
        Assert.Null(noGate["distanceM"]);

        var noAircraft = new JsonObject();
        Assert.Null(GsxProbeGeo.AddPosition(noAircraft, GsxProbeShapes.HandlerData(Parse($$"""{ "gate": {{Egll546R}} }""")), null, null, null));
        Assert.Null(noAircraft["aircraft"]);
        Assert.Equal("R", noAircraft["gate"]!["activeMarsId"]!.GetValue<string>());
        Assert.Null(noAircraft["distanceM"]);

        // A gate GSX sent without coordinates: identity only, no distance.
        var noCoordinates = new JsonObject();
        Assert.Null(GsxProbeGeo.AddPosition(noCoordinates, GsxProbeShapes.HandlerData(Parse("""{ "gate": { "uiName": "Stand 546" } }""")), 51.4721, -0.4861, 270));
        Assert.Equal("""{"lat":null,"lon":null,"hdg":null,"activeMarsId":null,"uiName":"Stand 546"}""", noCoordinates["gate"]!.ToJsonString());
    }

    [Theory]
    // Not recognised: GSX names no parking, has no gate, and shows its position menu (the wording
    // of ParkingConflictGate's remarks: "Select Position at EGLL/Heathrow").
    [InlineData("\"\"", """{ "airport": { "icao": "EGLL" }, "gate": null }""", "true", """{ "title": "Select Position at EGLL/Heathrow", "entries": [] }""", false, true)]
    [InlineData("null", """{ "airport": { "icao": "EGLL" } }""", "true", """{ "title": "select position at EGLL/Heathrow" }""", false, true)]
    // Recognised: a parking name and a gate; the gate menu is not the position menu.
    [InlineData("\"Terminal 5B (531-548)|Stand 546R\"", """{ "gate": { "uiName": "Stand 546R" } }""", "true", """{ "title": "Activate Services at EGLL/Heathrow" }""", true, false)]
    [InlineData("\"Terminal 5B (531-548)|Stand 546R\"", """{ "gate": { "uiName": "Stand 546R" } }""", "false", """{ "title": "Select Position at EGLL/Heathrow" }""", true, false)] // a stale title, menu closed
    // Half of it is not enough.
    [InlineData("\"Stand 546R\"", """{ "gate": null }""", "false", "null", false, false)]
    [InlineData("\"\"", """{ "gate": { "uiName": "Stand 546R" } }""", "false", "null", false, false)]
    [InlineData("\"Stand 546R\"", "null", "false", "null", false, false)]
    public void ParkingFlags_SayWhetherGsxKnowsTheStand(string parking, string handlerData, string menuShown, string menu, bool recognised, bool positionMenu)
    {
        var flags = GsxProbeShapes.ParkingFlags(JsonNode.Parse(parking), JsonNode.Parse(handlerData), JsonNode.Parse(menuShown), JsonNode.Parse(menu));

        Assert.Equal(recognised, flags.ParkingRecognised);
        Assert.Equal(positionMenu, flags.PositionMenuShown);
    }

    [Fact]
    public async Task Session_AtAStandGsxDoesNotRecognise_CapturesTheEvidence_WithoutAnyPatch()
    {
        // A parked aircraft may cause no patch at all: everything must come from the snapshot.
        await using var server = new FakeCouatlServer();
        lock (server.State)
        {
            server.State["parking"] = "";
            server.State["airport"] = JsonNode.Parse("""{ "icao": "EGLL", "name": "Heathrow" }""");
            server.State["menuShown"] = true;
            server.State["menu"] = JsonNode.Parse("""{ "title": "Select Position at EGLL/Heathrow", "entries": ["Terminal 5B (531-548) ▶", "Search parking..."] }""");
            server.State["handlerData"] = JsonNode.Parse("""{ "airport": { "icao": "EGLL" }, "gate": null }""");
        }

        server.Start();
        var log = new List<string>();
        var capture = await new GsxProbeSession(line =>
        {
            lock (log)
            {
                log.Add(line);
            }
        }).RunAsync(new Uri($"ws://127.0.0.1:{server.Port}"), TimeSpan.FromMilliseconds(500), stateGet: false, CancellationToken.None);

        Assert.Equal("{}", capture["patchCounts"]!.ToJsonString());
        Assert.Equal("", capture["snapshot"]!["parking"]!["value"]!.GetValue<string>());
        Assert.Equal("Select Position at EGLL/Heathrow", capture["snapshot"]!["menu"]!["value"]!["title"]!.GetValue<string>());
        Assert.False(capture["summary"]!["parkingRecognised"]!.GetValue<bool>());
        Assert.True(capture["summary"]!["positionMenuShown"]!.GetValue<bool>());
        Assert.Equal("null", capture["handlerData"]!["gate"]!.GetValue<string>());
        lock (log)
        {
            Assert.Contains("parking recognised: False (parking = \"\", handlerData.gate absent)", log);
            Assert.Contains("position menu shown: True (menuShown = true, menu title = \"Select Position at EGLL/Heathrow\")", log);
        }

        Assert.Single(server.Sessions[0].Received); // the subscribe, and nothing else
    }

    [Fact]
    public async Task Session_AtARecognisedMarsStand_KeepsTheGatePosition_AndTheFlagsSaySo()
    {
        await using var server = new FakeCouatlServer();
        lock (server.State)
        {
            server.State["parking"] = "Terminal 5B (531-548)|Stand 546R";
            server.State["menuShown"] = false;
            server.State["handlerData"] = JsonNode.Parse($$"""{ "airport": { "icao": "EGLL" }, "gate": {{Egll546R}} }""");
        }

        server.Start();
        var log = new List<string>();
        var capture = await new GsxProbeSession(line =>
        {
            lock (log)
            {
                log.Add(line);
            }
        }).RunAsync(new Uri($"ws://127.0.0.1:{server.Port}"), TimeSpan.FromMilliseconds(500), stateGet: false, CancellationToken.None);

        var summary = capture["summary"]!.AsObject();
        Assert.True(summary["parkingRecognised"]!.GetValue<bool>());
        Assert.False(summary["positionMenuShown"]!.GetValue<bool>());
        Assert.Equal("R", capture["handlerData"]!["gate"]!["values"]!["activeMarsId"]!.GetValue<string>());

        // What Program.cs does next with the aircraft's own position from SimConnect:
        Assert.Equal("distance to GSX gate: 1.4 m, heading diff 1°", GsxProbeGeo.AddPosition(summary, capture["handlerData"], 51.4721, -0.48608, 271.2));
        Assert.Equal(1.4, summary["distanceM"]!.GetValue<double>());
        lock (log)
        {
            Assert.Contains("parking recognised: True (parking = \"Terminal 5B (531-548)|Stand 546R\", handlerData.gate present)", log);
            Assert.Contains("position menu shown: False (menuShown = false, menu title = \"\")", log);
        }
    }

    [Fact]
    public void TheAircraftVariables_AreThePositionOnes_WithNwsProbesUnits()
        => Assert.Equal(
            [("PLANE LATITUDE", "Degrees"), ("PLANE LONGITUDE", "Degrees"), ("PLANE HEADING DEGREES TRUE", "Degrees"), ("SIM ON GROUND", "Bool"), ("GROUND VELOCITY", "Knots")],
            GsxProbeLvars.Aircraft);

    // ---- the LVAR list ----

    [Fact]
    public void TheLvarList_HoldsEveryLvarOfTheApp_TheSettingsGroup_AndNoSetInput()
    {
        var probe = GsxProbeLvars.All.Select(l => l.Name).ToList();
        Assert.Equal(probe.Count, probe.Distinct(StringComparer.Ordinal).Count());

        // Every LVAR the app declares in GsxLvarNames — typed descriptors and plain constants.
        var declared = typeof(GsxLvarNames).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .Select(value => value as string ?? (string?)value?.GetType().GetProperty("Name")?.GetValue(value))
            .Where(name => name is not null)
            .ToList();
        Assert.True(declared.Count >= 30);
        Assert.DoesNotContain(declared, name => !probe.Contains(name!));

        foreach (var setting in new[] { "AUTOMODE", "PROGRESS_REFUEL", "DETECT_CUST_REFUEL", "GOOD_ENGINE_START", "PUSHBACK_FULLFREEZE" })
        {
            Assert.Contains($"L:FSDT_GSX_SETTINGS_{setting}", probe);
        }

        Assert.Contains("L:FSDT_GSX_DEICE_STATE", probe);
        Assert.Contains("L:FSDT_GSX_DEICING_STATE", probe);

        // SET_* are inputs an add-on writes, not state (manual p.108) — never read as state here.
        Assert.DoesNotContain(probe, name => name.Contains("_SET_", StringComparison.Ordinal));
        Assert.All(probe, name => Assert.StartsWith("L:FSDT_", name, StringComparison.Ordinal));
    }

    // ---- end to end, against the fake Couatl server ----

    [Fact]
    public async Task Session_AgainstTheFakeServer_SendsOnlySubscribeAndStateGet_AndKeepsNoText()
    {
        await using var server = new FakeCouatlServer();
        lock (server.State)
        {
            server.State["settings"] = JsonNode.Parse(SettingsJson);
            server.State["handlerData"] = JsonNode.Parse(HandlerDataJson);
            server.State["startup"] = JsonNode.Parse("""{ "active": false, "bars": [], "sid": 1718700000123 }""");
            server.State["simBrief"] = JsonNode.Parse("""{ "origin": "KJFK", "destination": "KBOS" }""");
        }

        server.AutoAnswerCommands = false; // state.get is answered by hand: ok, then a full snapshot (p.280)
        server.Start();

        var log = new List<string>();
        var probe = new GsxProbeSession(line =>
        {
            lock (log)
            {
                log.Add(line);
            }
        });
        var run = probe.RunAsync(new Uri($"ws://127.0.0.1:{server.Port}"), TimeSpan.FromMilliseconds(900), stateGet: true, CancellationToken.None);

        var session = await server.NextSessionAsync(TimeSpan.FromSeconds(5));
        var subscribe = await session.NextFrameAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        await session.SendPatchAsync("message", """{ "text": "Refuelling", "visible": true }""");
        await session.SendPatchAsync("message", """{ "text": "Refuelling complete", "visible": true }""");
        await session.SendPatchAsync("menu", """{ "title": "Activate Services", "entries": ["Request Refueling"], "icons": ["data:image/png;base64,QUJD"] }""");
        await session.SendPatchAsync("settings", SettingsJson);
        await session.SendEngineEventAsync(gsxRunning: true);
        lock (server.State)
        {
            server.State["message"] = JsonNode.Parse("""{ "text": "Refuelling complete", "visible": true }""");
            server.State["menu"] = JsonNode.Parse("""{ "title": "Activate Services", "entries": ["Request Refueling"], "icons": ["data:image/png;base64,QUJD"] }""");
        }

        var command = await session.NextCommandAsync(TimeSpan.FromSeconds(5));
        await session.SendResultAsync(command["id"]!.GetValue<string>());
        await session.SendAsync(server.SnapshotFrame());

        var capture = await run.WaitAsync(TimeSpan.FromSeconds(10));

        // What went on the wire: the subscribe, then state.get — nothing else, ever.
        Assert.Equal("""{"type":"subscribe","channels":["state","prompts","toasts"]}""", subscribe.ToJsonString());
        Assert.Equal("state.get", command["verb"]!.GetValue<string>());
        Assert.False(command.ContainsKey("args"));
        Assert.Equal(2, session.Received.Count);

        Assert.True(capture["connected"]!.GetValue<bool>());
        Assert.Equal(1, capture["hello"]!["protocol"]!.GetValue<int>());
        Assert.Equal("""{"message":2,"menu":1,"settings":1}""", JsonSerializer.Serialize(new { message = capture["patchCounts"]!["message"]!.GetValue<int>(), menu = capture["patchCounts"]!["menu"]!.GetValue<int>(), settings = capture["patchCounts"]!["settings"]!.GetValue<int>() }));
        Assert.Equal("""{"text":"Refuelling","visible":true}""", capture["firstPatches"]!["message"]!.ToJsonString()); // the FIRST patch
        Assert.Contains("data:image/png(3 bytes)", capture["firstPatches"]!["menu"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(8, capture["settings"]!.AsArray().Count);
        Assert.Equal("number", capture["summary"]!["sidJsonType"]!.GetValue<string>());
        Assert.Equal("number", capture["startupSids"]![0]!["jsonType"]!.GetValue<string>());
        Assert.Single(capture["engineEvents"]!.AsArray());
        Assert.True(capture["stateGet"]!["answered"]!.GetValue<bool>());
        Assert.True(capture["stateGet"]!["equalsSnapshotPlusPatches"]!.GetValue<bool>(), capture["stateGet"]!.ToJsonString());
        Assert.Contains("simbrief", capture["snapshot"]!.AsObject().Select(kv => kv.Key));
        Assert.Contains("simBrief", capture["snapshot"]!.AsObject().Select(kv => kv.Key));

        // Nothing that could be private is in the capture or in the log.
        string everything;
        lock (log)
        {
            everything = capture.ToJsonString() + string.Join("\n", log);
        }

        foreach (var secret in new[] { SecretUser, "secret", "SECRET", "your SimBrief alias", "John F Kennedy" })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Session_StateGetThatDiffers_NamesTheEntries_NotTheirValues()
    {
        await using var server = new FakeCouatlServer { AutoAnswerCommands = false };
        server.Start();
        var probe = new GsxProbeSession(_ => { });
        var run = probe.RunAsync(new Uri($"ws://127.0.0.1:{server.Port}"), TimeSpan.FromMilliseconds(500), stateGet: true, CancellationToken.None);

        var session = await server.NextSessionAsync(TimeSpan.FromSeconds(5));
        await session.NextFrameAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200); // let the first snapshot go out before the state changes behind it
        lock (server.State)
        {
            server.State["menuShown"] = true;                                  // changed without a patch
            server.State["message"] = JsonNode.Parse("""{ "text": "SECRET TEXT", "visible": true }""");
        }

        var command = await session.NextCommandAsync(TimeSpan.FromSeconds(5));
        await session.SendResultAsync(command["id"]!.GetValue<string>());
        await session.SendAsync(server.SnapshotFrame());
        var capture = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(capture["stateGet"]!["equalsSnapshotPlusPatches"]!.GetValue<bool>());
        Assert.Equal("""["menuShown","message"]""", capture["stateGet"]!["differingEntries"]!.ToJsonString());
        Assert.DoesNotContain("SECRET TEXT", capture.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_NoGsx_SaysSo_AndSendsNothing()
    {
        // A port nobody listens on (the fake is started and disposed to get a free one).
        int port;
        await using (var server = new FakeCouatlServer())
        {
            server.Start();
            port = server.Port;
        }

        var log = new List<string>();
        var capture = await new GsxProbeSession(log.Add).RunAsync(new Uri($"ws://127.0.0.1:{port}"), TimeSpan.FromMilliseconds(200), stateGet: true, CancellationToken.None);

        Assert.False(capture["connected"]!.GetValue<bool>());
        Assert.Contains(log, line => line.Contains("not reachable", StringComparison.Ordinal));
    }

    private static int Occurrences(string text, string token)
    {
        var count = 0;
        for (var at = text.IndexOf(token, StringComparison.Ordinal); at >= 0; at = text.IndexOf(token, at + token.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repo root (ProsimCompanion.slnx) not found above the test assembly.");
    }
}
