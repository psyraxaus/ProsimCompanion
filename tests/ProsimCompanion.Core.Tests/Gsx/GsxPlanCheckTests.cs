using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// The GSX plan check (2026-12-08, GSX feature F02): the pure rule
/// (<see cref="GsxPlanCheck.Compare"/>) and the monitor that publishes it. GSX's plan fields
/// are the handler proxy's (GSX manual 4.1.2 p.210, p.275 §8.13).
/// </summary>
public sealed class GsxPlanCheckTests
{
    // SimBrief gives the bare flight number; our OFP's FlightNumber carries the airline prefix.
    private static readonly GsxPlanSummary Gsx = new("DLH4AB", "DLH", "400", "EDDF", "EGLL", 168);
    private static readonly OfpData Ofp = new()
    {
        RequestId = "REQ1",
        Callsign = "DLH4AB",
        AirlineIcao = "DLH",
        FlightNumber = "DLH400",
        OriginIcao = "EDDF",
        DestinationIcao = "EGLL",
        PaxCount = 168,
    };

    [Fact]
    public void AllFieldsEqual_IsMatch()
    {
        var outcome = GsxPlanCheck.Compare(Gsx, Ofp);

        Assert.Equal(GsxPlanCheckResult.Match, outcome.Result);
        Assert.Empty(outcome.Fields);
    }

    [Fact]
    public void DestinationDiffers_IsMismatchOnDestination()
    {
        var outcome = GsxPlanCheck.Compare(Gsx with { DestinationIcao = "EHAM" }, Ofp);

        Assert.Equal(GsxPlanCheckResult.Mismatch, outcome.Result);
        Assert.Equal([GsxPlanCheck.FieldDestination], outcome.Fields);
    }

    [Fact]
    public void ThePreviousLeg_DiffersOnOriginDestinationAndFlight_InThatOrder()
    {
        var previousLeg = new GsxPlanSummary("DLH9ZZ", "DLH", "901", "EGLL", "EDDF", 168);

        var outcome = GsxPlanCheck.Compare(previousLeg, Ofp);

        Assert.Equal(GsxPlanCheckResult.Mismatch, outcome.Result);
        Assert.Equal([GsxPlanCheck.FieldOrigin, GsxPlanCheck.FieldDestination, GsxPlanCheck.FieldFlight], outcome.Fields);
    }

    [Fact]
    public void CallsignAbsent_ButAirlineAndFlightNumberAgree_IsMatch()
    {
        Assert.Equal(GsxPlanCheckResult.Match, GsxPlanCheck.Compare(Gsx with { Callsign = null }, Ofp).Result);
        Assert.Equal(GsxPlanCheckResult.Match, GsxPlanCheck.Compare(Gsx, Ofp with { Callsign = "" }).Result);
    }

    [Fact]
    public void CallsignsDiffer_ButAirlineAndFlightNumberAgree_IsMatch()
    {
        // The ATC callsign may be alphanumeric on one side and the plain number on the other.
        Assert.Equal(GsxPlanCheckResult.Match, GsxPlanCheck.Compare(Gsx with { Callsign = "DLH400" }, Ofp).Result);
    }

    [Fact]
    public void NeitherCallsignNorNumberAgree_IsMismatchOnFlight()
    {
        var outcome = GsxPlanCheck.Compare(Gsx with { Callsign = "DLH9ZZ", FlightNumber = "901" }, Ofp);

        Assert.Equal([GsxPlanCheck.FieldFlight], outcome.Fields);
    }

    [Fact]
    public void PassengersDiffer_IsMismatchOnPassengers()
    {
        var outcome = GsxPlanCheck.Compare(Gsx with { Passengers = 150 }, Ofp);

        Assert.Equal(GsxPlanCheckResult.Mismatch, outcome.Result);
        Assert.Equal([GsxPlanCheck.FieldPassengers], outcome.Fields);
    }

    [Fact]
    public void CaseAndSpaces_DoNotMatter()
    {
        var gsx = new GsxPlanSummary(" dlh4ab ", "dlh", "400", "eddf", " egll", 168);

        Assert.Equal(GsxPlanCheckResult.Match, GsxPlanCheck.Compare(gsx, Ofp).Result);
    }

    [Fact]
    public void AFieldOneSideDoesNotState_IsSkipped_NeverAMismatch()
    {
        Assert.Equal(GsxPlanCheckResult.Match, GsxPlanCheck.Compare(Gsx with { Passengers = null, OriginIcao = null }, Ofp).Result);
        Assert.Equal(GsxPlanCheckResult.Match, GsxPlanCheck.Compare(Gsx, Ofp with { PaxCount = 0 }).Result); // our 0 = not known
    }

    [Fact]
    public void EitherSideMissing_OrNothingToCompare_IsUnknown()
    {
        Assert.Equal(GsxPlanCheckResult.Unknown, GsxPlanCheck.Compare(null, Ofp).Result);
        Assert.Equal(GsxPlanCheckResult.Unknown, GsxPlanCheck.Compare(Gsx, null).Result);
        Assert.Equal(GsxPlanCheckResult.Unknown, GsxPlanCheck.Compare(null, null).Result);
        Assert.Equal(GsxPlanCheckResult.Unknown, GsxPlanCheck.Compare(new GsxPlanSummary(null, null, null, null, null, null), Ofp).Result);
        Assert.Equal(GsxPlanCheckResult.Unknown, GsxPlanCheck.Compare(Gsx, new OfpData()).Result);
    }

    [Fact]
    public void Passengers_AreComparedWithTheFigureSimBriefPlanned_NotTheRandomizedOne()
    {
        // LPPT 2026-12-09 (rc.12): the OFP said 124, the no-show randomization boarded 121,
        // GSX read 124 from the same SimBrief plan — reported as a mismatch.
        var randomized = Ofp with { PaxCount = 121, OfpPaxCount = 124 };

        Assert.Equal(GsxPlanCheckOutcome.Match, GsxPlanCheck.Compare(Gsx with { Passengers = 124 }, randomized));

        var other = GsxPlanCheck.Compare(Gsx with { Passengers = 121 }, randomized);
        Assert.Equal(GsxPlanCheckResult.Mismatch, other.Result);
        Assert.Equal([GsxPlanCheck.FieldPassengers], other.Fields);

        // An OFP that does not carry the planned figure: the boarding figure is all there is.
        Assert.Equal(GsxPlanCheckOutcome.Match, GsxPlanCheck.Compare(Gsx with { Passengers = 121 }, Ofp with { PaxCount = 121 }));
    }

    [Fact]
    public void FlightIdent_IsTheCallsign_ElseAirlinePlusNumber()
    {
        Assert.Equal("DLH4AB", Gsx.FlightIdent);
        Assert.Equal("DLH400", (Gsx with { Callsign = null }).FlightIdent);
        Assert.Null((Gsx with { Callsign = null, AirlineIcao = null }).FlightIdent);
        Assert.True(new GsxPlanSummary(null, " ", null, null, null, null).IsEmpty);
        Assert.False(Gsx.IsEmpty);
    }

    // ---- The monitor: what reaches the status card and the session log ----

    private sealed class Rig : IAsyncDisposable
    {
        public FakeGsxRemoteApi Api { get; } = new();

        public OfpStore OfpStore { get; } = new();

        public GsxOptions Options { get; } = new();

        public GsxDiagnosticsStore Diagnostics { get; } = new();

        public JsonlEventLog EventLog { get; } = SpeechTestSupport.TempEventLog();

        public GsxPlanCheckMonitor Monitor { get; }

        public Rig(bool warn = false, TimeSpan? settle = null)
        {
            Options.WarnOnPlanMismatch = warn;
            Monitor = new GsxPlanCheckMonitor(
                Api, OfpStore, new FixedOptionsMonitor<GsxOptions>(Options), Diagnostics, EventLog, NullLogger<GsxPlanCheckMonitor>.Instance,
                settle ?? TimeSpan.FromMinutes(5));
            Monitor.Start();
        }

        /// <summary>GSX patches handlerData with this plan (null = no simbrief object).</summary>
        public void GsxPlan(string? simbriefJson)
            => Api.Patch("handlerData", simbriefJson is null
                ? """{ "airport": { "icao": "EDDF" } }"""
                : $$"""{ "airport": { "icao": "EDDF" }, "simbrief": {{simbriefJson}} }""");

        public async Task<List<JsonElement>> EventsAsync()
        {
            await EventLog.DisposeAsync();
            return File.ReadAllLines(EventLog.Path)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .Where(e => e.GetProperty("type").GetString() == "gsx-plan-check")
                .Select(e => e.GetProperty("payload"))
                .ToList();
        }

        public async ValueTask DisposeAsync()
        {
            Monitor.Dispose();
            await EventLog.DisposeAsync();
        }
    }

    private const string OurPlan = """{ "callsign": "DLH4AB", "icao_airline": "DLH", "flight_number": "400", "originICAO": "EDDF", "destinationICAO": "EGLL", "passengers": 168 }""";
    private const string OtherPlan = """{ "callsign": "DLH9ZZ", "icao_airline": "DLH", "flight_number": "901", "originICAO": "EGLL", "destinationICAO": "EDDF", "passengers": 150 }""";

    [Fact]
    public async Task Monitor_PublishesThePlanAndTheResult_AndWritesTheEventOnlyWhenTheResultChanges()
    {
        await using var rig = new Rig();
        Assert.Equal(GsxPlanCheckResult.Unknown, rig.Diagnostics.Snapshot().PlanCheck!.Result); // evaluated at Start

        rig.OfpStore.Set(Ofp);                 // our plan, GSX has none yet: still Unknown
        rig.GsxPlan(OtherPlan);                // GSX holds the previous leg: Mismatch
        rig.GsxPlan(OtherPlan);                // the same patch again: nothing
        rig.GsxPlan(OtherPlan.Replace("150", "151", StringComparison.Ordinal)); // another pax figure, same verdict: row only
        Assert.Equal(151, rig.Diagnostics.Snapshot().PlanCheck!.Gsx!.Passengers);
        rig.GsxPlan(OurPlan);                  // GSX reloaded: Match
        rig.Api.Patch("simBrief", """{ "origin": "XXXX" }"""); // the top-level summary: not this
        rig.Api.Patch("services", "[]");       // another state entry: not this

        var view = rig.Diagnostics.Snapshot().PlanCheck!;
        Assert.Equal(GsxPlanCheckResult.Match, view.Result);
        Assert.Equal("DLH4AB", view.Gsx!.Callsign);
        Assert.False(view.WarnOnMismatch);

        var events = await rig.EventsAsync();
        Assert.Equal(["Unknown", "Mismatch", "Match"], events.Select(e => e.GetProperty("result").GetString()));
        var mismatch = events[1];
        Assert.Equal(["origin", "destination", "flight", "passengers"], mismatch.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal("EGLL", mismatch.GetProperty("gsx").GetProperty("origin").GetString());
        Assert.Equal(150, mismatch.GetProperty("gsx").GetProperty("passengers").GetInt32());
        Assert.Equal("EDDF", mismatch.GetProperty("ofp").GetProperty("origin").GetString());
        Assert.Equal("REQ1", mismatch.GetProperty("ofp").GetProperty("requestId").GetString());
        Assert.False(events[0].TryGetProperty("gsx", out _)); // no GSX plan yet: left out
    }

    [Fact]
    public async Task Monitor_APlanGsxTakesAwayForAMoment_KeepsTheLastResult_AndWritesNoEvent()
    {
        // 2026-12-09 01:34:51-55Z: Mismatch → Unknown → Mismatch while GSX reloaded SimBrief.
        await using var rig = new Rig();
        rig.OfpStore.Set(Ofp);
        rig.GsxPlan(OtherPlan);                // Mismatch
        rig.GsxPlan(null);                     // GSX is reloading: handlerData has no simbrief
        Assert.Equal(GsxPlanCheckResult.Mismatch, rig.Diagnostics.Snapshot().PlanCheck!.Result);
        Assert.NotNull(rig.Diagnostics.Snapshot().PlanCheck!.Gsx);
        rig.OfpStore.Set(Ofp with { RequestId = "REQ2" }); // our side moves meanwhile: still held
        rig.GsxPlan(OtherPlan);                // the plan is back

        var events = await rig.EventsAsync();
        Assert.Equal(["Unknown", "Mismatch"], events.Select(e => e.GetProperty("result").GetString()));
    }

    [Fact]
    public async Task Monitor_APlanThatStaysAway_IsUnknownAfterTheSettleWindow()
    {
        await using var rig = new Rig(settle: TimeSpan.FromMilliseconds(50));
        rig.OfpStore.Set(Ofp);
        rig.GsxPlan(OurPlan);                  // Match
        rig.GsxPlan(null);
        Assert.Equal(GsxPlanCheckResult.Match, rig.Diagnostics.Snapshot().PlanCheck!.Result);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (rig.Diagnostics.Snapshot().PlanCheck!.Result != GsxPlanCheckResult.Unknown && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(GsxPlanCheckResult.Unknown, rig.Diagnostics.Snapshot().PlanCheck!.Result);
        Assert.Null(rig.Diagnostics.Snapshot().PlanCheck!.Gsx);
        var events = await rig.EventsAsync();
        Assert.Equal(["Unknown", "Match", "Unknown"], events.Select(e => e.GetProperty("result").GetString()));
    }

    [Fact]
    public async Task Monitor_TheEventCarriesBothOfOurPassengerFigures()
    {
        await using var rig = new Rig();
        rig.OfpStore.Set(Ofp with { PaxCount = 165, OfpPaxCount = 168 });
        rig.GsxPlan(OurPlan);

        var match = (await rig.EventsAsync())[^1];
        Assert.Equal("Match", match.GetProperty("result").GetString());
        Assert.Equal(168, match.GetProperty("ofp").GetProperty("passengers").GetInt32());
        Assert.Equal(165, match.GetProperty("ofp").GetProperty("boardingPassengers").GetInt32());
    }

    [Fact]
    public async Task Monitor_ANewOfp_TurnsAMatchIntoAMismatch_AndTheFieldListChangingIsAChange()
    {
        // No settle window here: a dropped plan reads Unknown at once (the window has its own tests).
        await using var rig = new Rig(warn: true, settle: TimeSpan.Zero);
        rig.OfpStore.Set(Ofp);
        rig.GsxPlan(OurPlan);

        rig.OfpStore.Set(Ofp with { RequestId = "REQ2", DestinationIcao = "EHAM" });                 // the next leg's plan
        rig.OfpStore.Set(Ofp with { RequestId = "REQ2", DestinationIcao = "EHAM", PaxCount = 120 }); // one more field differs
        rig.GsxPlan(null);                                                                           // GSX dropped its plan

        var view = rig.Diagnostics.Snapshot().PlanCheck!;
        Assert.Equal(GsxPlanCheckResult.Unknown, view.Result);
        Assert.Null(view.Gsx);
        Assert.True(view.WarnOnMismatch);

        var events = await rig.EventsAsync();
        Assert.Equal(["Unknown", "Match", "Mismatch", "Mismatch", "Unknown"], events.Select(e => e.GetProperty("result").GetString()));
        Assert.Equal(["destination"], events[2].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(["destination", "passengers"], events[3].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Empty(rig.Api.Commands); // display only: nothing is ever sent to GSX
    }
}
