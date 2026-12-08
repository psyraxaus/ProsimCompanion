using System.Text.Json.Nodes;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

public sealed class GsxStateMirrorTests
{
    private readonly GsxStateMirror _mirror = new();

    [Fact]
    public void ApplyServices_MapsSemanticStates_KeyedCaseInsensitively()
    {
        _mirror.ApplyState("services", JsonNode.Parse(
            """
            [ { "id": "Refueling", "displayName": "Refuel", "state": "performing", "canTrigger": false },
              { "id": "Water", "state": "available", "canTrigger": true } ]
            """));

        Assert.Equal(GsxServiceState.Active, _mirror.Services["refueling"].State);
        Assert.Equal(GsxServiceState.Callable, _mirror.Services["WATER"].State);
        Assert.True(_mirror.Services["Water"].CanTrigger);
    }

    [Fact]
    public void ApplyServices_Null_ClearsAll()
    {
        _mirror.ApplyState("services", JsonNode.Parse("""[ { "id": "GPU", "state": "available" } ]"""));
        _mirror.ApplyState("services", null);

        Assert.Empty(_mirror.Services);
    }

    [Fact]
    public void ApplyMenu_ParsesEntriesAndDisabled_NullRemoves()
    {
        _mirror.ApplyState("menu", JsonNode.Parse(
            """{ "title": "Select handling operator", "entries": ["GSX choice", "Operator A"], "disabled": [false, true] }"""));

        Assert.Equal("Select handling operator", _mirror.Menu?.Title);
        Assert.Equal(2, _mirror.Menu?.Entries.Count);
        Assert.True(_mirror.Menu?.Disabled[1]);

        _mirror.ApplyState("menu", null);
        Assert.Null(_mirror.Menu);
    }

    [Fact]
    public void ApplyMenuShown_NullMeansFalse()
    {
        _mirror.ApplyState("menuShown", JsonNode.Parse("true"));
        Assert.True(_mirror.MenuShown);

        _mirror.ApplyState("menuShown", null);
        Assert.False(_mirror.MenuShown);
    }

    [Fact]
    public void ApplyHandlerData_ReadsAirportParkingsAndGateKey()
    {
        _mirror.ApplyState("handlerData", JsonNode.Parse(
            """
            { "airport": { "icao": "EHAM",
                "parkings": [ { "uiGateName": "D57", "bglName": "GATE_D_57", "number": 57, "lat": 52.3, "lon": 4.7 } ] },
              "gate": { "bglName": "GATE_D_57", "number": 57 } }
            """));

        Assert.Equal("EHAM", _mirror.AirportIcao);
        var parking = Assert.Single(_mirror.Parkings);
        Assert.Equal("D57", parking.UiGateName);
        Assert.Equal(52.3, parking.Latitude!.Value, precision: 5);
        Assert.Equal("GATE_D_57", _mirror.GateContextKey);
    }

    [Fact]
    public void ApplyHandlerData_AlternateCoordinateNames_AreRead()
    {
        _mirror.ApplyState("handlerData", JsonNode.Parse(
            """{ "airport": { "parkings": [ { "uiName": "B2", "latitude": 1.5, "longitude": 2.5 } ] } }"""));

        var parking = Assert.Single(_mirror.Parkings);
        Assert.Equal(1.5, parking.Latitude!.Value, precision: 5);
        Assert.Equal(2.5, parking.Longitude!.Value, precision: 5);
    }

    [Fact]
    public void ApplyStartup_SidChangeBetweenNonEmptyValues_RaisesSidChanged()
    {
        var changes = new List<(string? Old, string? New)>();
        _mirror.SidChanged += (oldSid, newSid) => changes.Add((oldSid, newSid));

        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": "A" }"""));
        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": "A" }"""));
        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": "B" }"""));

        Assert.Equal([("A", "B")], changes);
    }

    [Fact]
    public void ApplyStartup_NumericSid_IsReadAsText_AndAChangeRaisesSidChanged()
    {
        // GSX manual 4.1.2 p.271 / p.275: the sid is a JSON number.
        var changes = new List<(string? Old, string? New)>();
        _mirror.SidChanged += (oldSid, newSid) => changes.Add((oldSid, newSid));

        _mirror.ApplyState("startup", JsonNode.Parse("""{ "active": false, "bars": [], "sid": 123456 }"""));
        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": 123456 }"""));
        Assert.Empty(changes);

        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": 654321 }"""));
        Assert.Equal([("123456", "654321")], changes);
        Assert.Equal("654321", _mirror.StartupSid);

        // Mixed types are compared as text.
        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": "B" }"""));
        Assert.Equal([("123456", "654321"), ("654321", "B")], changes);
    }

    [Fact]
    public void HasHandlerGate_FollowsTheGateObjectOfTheLastHandlerData()
    {
        Assert.False(_mirror.HasHandlerGate);

        // /parking alone names the gate context but is not GSX's handler gate.
        _mirror.ApplyState("parking", JsonNode.Parse("\"Gate C 29\""));
        Assert.Equal("Gate C 29", _mirror.GateContextKey);
        Assert.False(_mirror.HasHandlerGate);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "airport": { "icao": "LKPR" }, "gate": { "uiName": "Gate C 29" } }"""));
        Assert.True(_mirror.HasHandlerGate);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "airport": { "icao": "LKPR" }, "gate": null }"""));
        Assert.False(_mirror.HasHandlerGate);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "gate": { "uiName": "Gate C 29" } }"""));
        Assert.True(_mirror.HasHandlerGate);

        _mirror.ApplyState("handlerData", null); // the key removed (null patch)
        Assert.False(_mirror.HasHandlerGate);
    }

    [Fact]
    public void ApplySimbrief_SetsStatusErrorAndGen_AndANullPatchClearsThem()
    {
        // GSX manual 4.1.2 p.273 §8.4: { status, error, gen }.
        var updates = new List<string>();
        _mirror.Updated += updates.Add;
        Assert.Null(_mirror.SimbriefGen);

        _mirror.ApplyState("simbrief", JsonNode.Parse("""{ "status": "loaded", "error": "", "gen": 3 }"""));
        Assert.Equal("loaded", _mirror.SimbriefStatus);
        Assert.Equal("", _mirror.SimbriefError);
        Assert.Equal(3, _mirror.SimbriefGen);

        _mirror.ApplyState("simbrief", JsonNode.Parse("""{ "status": "error", "error": "no username", "gen": 4 }"""));
        Assert.Equal("error", _mirror.SimbriefStatus);
        Assert.Equal("no username", _mirror.SimbriefError);
        Assert.Equal(4, _mirror.SimbriefGen);

        _mirror.ApplyState("simbrief", null);
        Assert.Null(_mirror.SimbriefStatus);
        Assert.Null(_mirror.SimbriefError);
        Assert.Null(_mirror.SimbriefGen);
        Assert.Equal(["simbrief", "simbrief", "simbrief"], updates);
    }

    [Fact]
    public void ApplySimbrief_IsExactCase_TheCamelCaseSummaryKeyIsAnotherObject()
    {
        // p.273 §8.7: "simBrief" (camelCase) is the inherited flight-plan summary.
        var unknown = new List<string>();
        _mirror.UnknownKeySeen += unknown.Add;
        _mirror.ApplyState("simbrief", JsonNode.Parse("""{ "status": "loaded", "error": "", "gen": 3 }"""));

        _mirror.ApplyState("simBrief", JsonNode.Parse("""{ "origin": "EGLL", "destination": "EHAM" }"""));

        Assert.Equal(3, _mirror.SimbriefGen);
        Assert.Equal("loaded", _mirror.SimbriefStatus);
        Assert.Equal(["simBrief"], unknown);
    }

    [Fact]
    public void HandlerDataSimbrief_SetsThePlan_WithoutOneClearsIt_AndTheTopLevelSummaryDoesNotTouchIt()
    {
        // GSX manual 4.1.2 p.275 §8.13: handlerData.simbrief is the handler proxy's plan; its
        // field names are getSimbrief()'s (p.210).
        Assert.Null(_mirror.Plan);

        _mirror.ApplyState("handlerData", JsonNode.Parse(
            """
            { "airport": { "icao": "EDDF" },
              "simbrief": { "callsign": "DLH4AB", "flight_number": "400", "icao_airline": "DLH", "icao_airline_name": "Lufthansa",
                            "originICAO": "EDDF", "destinationICAO": "EGLL", "passengers": 168, "plan_ramp": 18230.0, "route": "ANEKI Y163 ..." } }
            """));
        Assert.Equal(new ProsimCompanion.Core.State.GsxPlanSummary("DLH4AB", "DLH", "400", "EDDF", "EGLL", 168), _mirror.Plan);

        // The top-level summary (camelCase) and the reload status (lowercase) are other objects.
        _mirror.ApplyState("simBrief", JsonNode.Parse("""{ "origin": "XXXX", "destination": "YYYY", "passengers": 1 }"""));
        _mirror.ApplyState("simbrief", JsonNode.Parse("""{ "status": "loaded", "error": "", "gen": 4 }"""));
        Assert.Equal("EGLL", _mirror.Plan!.DestinationIcao);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "airport": { "icao": "EDDF" }, "simbrief": null }"""));
        Assert.Null(_mirror.Plan);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "simbrief": { "callsign": "DLH4AB" } }"""));
        Assert.NotNull(_mirror.Plan);
        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "airport": { "icao": "EDDF" } }""")); // no simbrief member
        Assert.Null(_mirror.Plan);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "simbrief": { "callsign": "DLH4AB" } }"""));
        _mirror.ApplyState("handlerData", null); // the whole entry removed
        Assert.Null(_mirror.Plan);
    }

    [Fact]
    public void HandlerDataSimbrief_IsReadLeniently()
    {
        // Every field optional; a number where text is expected (and the reverse) is taken.
        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "simbrief": { "flight_number": 400, "passengers": "168", "originICAO": 5 } }"""));

        Assert.Equal(new ProsimCompanion.Core.State.GsxPlanSummary(null, null, "400", null, null, 168), _mirror.Plan);

        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "simbrief": {} }"""));
        Assert.True(_mirror.Plan!.IsEmpty);
    }

    [Fact]
    public void ApplyAirport_TopLevelKey_SetsIcaoAndName()
    {
        // Live GSX 4 pushes /airport top-level (smoke-test verified), not under handlerData.
        _mirror.ApplyState("airport", JsonNode.Parse(
            """{ "icao": "EGLL", "name": "Heathrow", "country": "United Kingdom" }"""));

        Assert.Equal("EGLL", _mirror.AirportIcao);
        Assert.Equal("Heathrow", _mirror.AirportName);
    }

    [Fact]
    public void ApplyParking_TopLevelString_IsTheGateContextKey()
    {
        _mirror.ApplyState("parking", JsonNode.Parse("\"Terminal 5B (531-548)|Stand 546R\""));

        Assert.Equal("Terminal 5B (531-548)|Stand 546R", _mirror.GateContextKey);

        _mirror.ApplyState("parking", null);
        Assert.Null(_mirror.GateContextKey);
    }

    [Fact]
    public void Parking_TakesPrecedenceOverHandlerDataGate()
    {
        _mirror.ApplyState("handlerData", JsonNode.Parse("""{ "gate": { "uiName": "OldKey" } }"""));
        _mirror.ApplyState("parking", JsonNode.Parse("\"Stand 12\""));

        Assert.Equal("Stand 12", _mirror.GateContextKey);
    }

    [Fact]
    public void ApplyState_UnknownKey_IsIgnoredWithoutEvent()
    {
        var updates = 0;
        _mirror.Updated += _ => updates++;

        _mirror.ApplyState("message", JsonNode.Parse("""{ "text": "hi", "visible": true }"""));
        _mirror.ApplyState("futureKey", JsonNode.Parse("42"));

        Assert.Equal(0, updates);
    }
}
