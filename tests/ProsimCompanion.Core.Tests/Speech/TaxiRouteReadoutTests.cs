using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Airports;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Taxi;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The First Officer reads out SayIntentions' taxi route (2026-12-13, speech.taxiRouteReadout)
/// - with the routes, the ATC lines and the times of TST1298 LGTS-EFHK, 2026-12-12.
/// </summary>
public sealed class TaxiRouteReadoutTests : IDisposable
{
    private readonly SpeechOptions _options = new() { TaxiRouteReadout = true };
    private readonly TaxiRouteStore _routes = new();
    private readonly OfpStore _ofp = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly FakeFlightSource _flight = new();
    private readonly ChecklistActivity _checklist = new();
    private readonly FoAvailabilityStore _fo = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly TaxiNetworkCatalog _catalog;
    private readonly TaxiRouteChecker _checker;
    private readonly FoLineGate _gate;
    private readonly TaxiRouteReadoutService _service;
    private DateTimeOffset _now = TaxiFlight20261212.At(1, 0, 0);
    private bool _checklistBusy;
    private int _waits;

    public TaxiRouteReadoutTests()
    {
        _ofp.Set(new OfpData { OriginIcao = "LGTS", DestinationIcao = "EFHK" });
        _catalog = new TaxiNetworkCatalog([new Source()], _eventLog, NullLogger<TaxiNetworkCatalog>.Instance);
        _checker = new TaxiRouteChecker(_routes, _catalog, _ofp, _eventLog, NullLogger<TaxiRouteChecker>.Instance);
        _checklist.Attach(() => _checklistBusy);
        _phase.SetPhase(FlightPhase.PushbackAndStart);
        _gate = new FoLineGate(NullLogger<FoLineGate>.Instance, checklist: _checklist, foAvailability: _fo, phase: _phase, flightData: _flight)
        {
            Delay = (_, _) =>
            {
                // The checklist ends after three slices of waiting.
                if (++_waits >= 3)
                {
                    _checklistBusy = false;
                }

                return Task.CompletedTask;
            },
        };
        _service = new TaxiRouteReadoutService(
            SpeechTestSupport.SpeechMonitor(_options), _routes, _checker, _arbiter, _gate, _eventLog, NullLogger<TaxiRouteReadoutService>.Instance)
        {
            Now = () => _now,
            Delay = (_, _) => Task.CompletedTask,
        };
        _service.Start();
    }

    public void Dispose()
    {
        _service.Dispose();
        _checker.Dispose();
        _gate.Dispose();
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private List<JsonElement> Events()
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == TaxiRouteReadoutService.Event)
            .Select(e => e.GetProperty("payload"))];
    }

    private string[] Spoken => [.. _arbiter.Requests.Where(r => r.Tag == TaxiRouteReadoutService.Tag).Select(r => r.Text)];

    private async Task LoadNetworksAsync()
    {
        await _catalog.GetAsync("LGTS");
        await _catalog.GetAsync("EFHK");
    }

    private void RouteAt(TaxiRouteSnapshot snapshot)
    {
        _now = snapshot.AtUtc;
        _phase.SetPhase(snapshot.Phase);
        _routes.Set(snapshot);
    }

    private void AtcAt(DateTimeOffset at, string text)
    {
        _now = at;
        _service.OnAtcLine(text);
    }

    private static BriefingFacts Briefing(bool departure)
        => new(departure, departure ? "LGTS" : "EFHK", departure ? "34" : "04L", null, null, null, NavDataFacts.None, null, null, null, null, null, null, null);

    // ---- the sentences ----

    [Fact]
    public void TheBriefingSentence_IsTheOwnersExample()
    {
        var trace = TaxiRouteChecker.Trace(TaxiFlight20261212.LgtsAfterPush, TaxiFixtures.Network("LGTS"));

        Assert.Equal(
            "SayIntentions expects taxi via Charlie, Alpha four, Alpha, cross runway two eight, Alpha six to holding point three four - Ground will confirm.",
            TaxiRouteLine.Briefing(trace));
        Assert.Equal(
            "Taxi via Charlie, Alpha four, Alpha, cross runway two eight, Alpha six to holding point three four.",
            TaxiRouteLine.OnRequest(trace));
    }

    [Fact]
    public void AfterTheLgtsClearance_WhatComesAfterTheHoldShort_AndTheLength()
    {
        var trace = TaxiRouteChecker.Trace(TaxiFlight20261212.LgtsAfterPush, TaxiFixtures.Network("LGTS"), TaxiFlight20261212.LgtsTaxiClearance);

        Assert.Equal(
            "After the crossing it's Alpha six to the holding point, about two kilometres in all.",
            TaxiRouteLine.AfterClearance(trace, TaxiFlight20261212.LgtsTaxiClearance, 2227));
    }

    [Fact]
    public void AfterTheEfhkClearance_TheRunwayIsTheOneAtcNamed_AndAMissingNameIsStillSaid()
    {
        var trace = TaxiRouteChecker.Trace(TaxiFlight20261212.EfhkTaxiIn, TaxiFixtures.Network("EFHK"), TaxiFlight20261212.EfhkTaxiClearance);

        // SayIntentions' RWY22L is ATC's 04R: the hold-short of 04R is found in the route.
        Assert.Equal(
            "After the crossing it's Zulu Golf, Victor Golf, Alpha Charlie to the gate, about three kilometres in all.",
            TaxiRouteLine.AfterClearance(trace, TaxiFlight20261212.EfhkTaxiClearance, 3048));
        // PG is not in the scenery; it is said like the others, with no warning.
        Assert.Equal(
            "Taxi via Whiskey Mike, Whiskey Lima, Whiskey, Golf, Papa Golf, cross runway zero four right, Zulu Golf, Victor Golf, Alpha Charlie to Terminal 2 Gate 26.",
            TaxiRouteLine.OnRequest(trace));
    }

    [Fact]
    public void WhenTheClearanceSaidEverything_OnlyTheLength()
    {
        var route = TaxiFlight20261212.LgtsAfterPush;
        var lgts = TaxiFixtures.Network("LGTS");
        const string All = "Taxi to holding point runway 34 via Charlie, Alpha-4, Alpha, cross runway 28, Alpha-6.";
        const string NoRunway = "Taxi to holding point runway 34 via Charlie, Alpha-4, Alpha, Alpha-6.";

        Assert.Equal("About two kilometres to the holding point.", TaxiRouteLine.AfterClearance(TaxiRouteChecker.Trace(route, lgts, All), All, 2227));
        // A crossing the clearance did not name is said.
        Assert.Equal(
            "That route crosses runway two eight. About two kilometres to the holding point.",
            TaxiRouteLine.AfterClearance(TaxiRouteChecker.Trace(route, lgts, NoRunway), NoRunway, 2227));
        // No length, nothing to add: nothing.
        Assert.Null(TaxiRouteLine.AfterClearance(TaxiRouteChecker.Trace(route, lgts, All), All, 0));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(149, null)]
    [InlineData(150, "about two hundred metres")]
    [InlineData(640, "about six hundred metres")]
    [InlineData(949, "about nine hundred metres")]
    [InlineData(950, "about one kilometre")]
    [InlineData(1362, "about one and a half kilometres")]
    [InlineData(2227, "about two kilometres")]
    [InlineData(3048, "about three kilometres")]
    [InlineData(4453, "about four and a half kilometres")]
    public void TheLength_Rounded(int metres, string? expected) => Assert.Equal(expected, TaxiRouteLine.About(metres));

    [Theory]
    [InlineData("A4", "Alpha four")]
    [InlineData("WM", "Whiskey Mike")]
    [InlineData("Y12", "Yankee one two")]
    [InlineData("LINK 42", "LINK 42")]
    public void ATaxiwayName(string name, string expected) => Assert.Equal(expected, TaxiRouteLine.Taxiway(name));

    [Theory]
    [InlineData(TaxiFlight20261212.LgtsTaxiClearance, true)]
    [InlineData(TaxiFlight20261212.EfhkTaxiClearance, true)]
    [InlineData(TaxiFlight20261212.LgtsCrossClearance, true)]
    [InlineData("Testair 1298, contact Tower on 118.1", false)]
    [InlineData("hold position", false)]
    [InlineData("", false)]
    public void WhichAtcLineIsATaxiClearance(string atc, bool expected) => Assert.Equal(expected, TaxiRouteReadoutService.IsTaxiClearance(atc));

    // ---- the departure briefing ----

    [Fact]
    public async Task TheDepartureBriefing_GetsOneSentence_WhenSayIntentionsHasARoute()
    {
        await LoadNetworksAsync();
        Assert.Empty(await _service.LinesAsync(Briefing(departure: true)));

        RouteAt(TaxiFlight20261212.LgtsAtTheGate); // 00:33:42Z, at the gate

        var line = Assert.Single(await _service.LinesAsync(Briefing(departure: true)));
        Assert.Equal("SayIntentions expects taxi via Delta, Alpha four, Alpha, cross runway two eight, Alpha six to holding point three four - Ground will confirm.", line);
        Assert.Empty(await _service.LinesAsync(Briefing(departure: false)));
        var logged = Assert.Single(Events());
        Assert.Equal(("briefing", "spoken", line), (logged.GetProperty("trigger").GetString(), logged.GetProperty("outcome").GetString(), logged.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task TheDepartureBriefing_DoesNotSayARouteToTheGate()
    {
        await LoadNetworksAsync();
        RouteAt(TaxiFlight20261212.EfhkTaxiIn);

        Assert.Empty(await _service.LinesAsync(Briefing(departure: true)));
    }

    // ---- after the taxi clearance ----

    [Fact]
    public async Task Lgts_TheRouteAt011655_TheClearanceAt011704_OneLineAfterTheReadBack()
    {
        await LoadNetworksAsync();
        RouteAt(TaxiFlight20261212.LgtsAtTheGate);
        Assert.Empty(Spoken);

        RouteAt(TaxiFlight20261212.LgtsAfterPush); // 01:16:55Z
        Assert.Empty(Spoken); // a route change alone says nothing
        AtcAt(TaxiFlight20261212.At(1, 17, 4), TaxiFlight20261212.LgtsTaxiClearance);
        _service.OnReadbackTransmitted(TaxiFlight20261212.LgtsTaxiClearance);
        await _service.LastReadout;

        Assert.Equal(["After the crossing it's Alpha six to the holding point, about two kilometres in all."], Spoken);

        // 01:20:56Z "cross-runway two-eight, then continue taxi via A6": no route change, no line.
        AtcAt(TaxiFlight20261212.At(1, 20, 56), TaxiFlight20261212.LgtsCrossClearance);
        // 01:26:38Z the route is cleared at the holding point.
        RouteAt(TaxiFlight20261212.LgtsCleared);
        await _service.LastReadout;

        Assert.Single(Spoken);
        var logged = Assert.Single(Events());
        Assert.Equal("clearance", logged.GetProperty("trigger").GetString());
        Assert.Equal("spoken", logged.GetProperty("outcome").GetString());
        Assert.Equal(TaxiFlight20261212.LgtsTaxiClearance, logged.GetProperty("atc").GetString());
        Assert.True(logged.GetProperty("onNetwork").GetBoolean());
    }

    [Fact]
    public async Task Efhk_NothingInTheRollout_ThenOneLineAfterGroundsClearance()
    {
        await LoadNetworksAsync();
        RouteAt(TaxiFlight20261212.EfhkInTheRollout); // 04:40:53Z, on the runway
        await _service.LastReadout;
        Assert.Empty(Spoken);

        RouteAt(TaxiFlight20261212.EfhkTaxiIn); // 04:42:10Z, vacated
        AtcAt(TaxiFlight20261212.At(4, 42, 11), TaxiFlight20261212.EfhkTaxiClearance);
        _service.OnReadbackTransmitted(TaxiFlight20261212.EfhkTaxiClearance);
        await _service.LastReadout;

        Assert.Equal(["After the crossing it's Zulu Golf, Victor Golf, Alpha Charlie to the gate, about three kilometres in all."], Spoken);

        // 04:46:01Z the crossing clearance: the route did not change, nothing more.
        AtcAt(TaxiFlight20261212.At(4, 46, 1), TaxiFlight20261212.EfhkCrossClearance);
        Assert.Single(Spoken);
    }

    [Fact]
    public async Task TheClearanceFirst_ThenTheRoute_WithinFifteenSeconds_IsTheSamePair_AndIsSaidOnce()
    {
        await LoadNetworksAsync();
        AtcAt(TaxiFlight20261212.At(1, 17, 4), TaxiFlight20261212.LgtsTaxiClearance);
        _service.OnReadbackTransmitted(TaxiFlight20261212.LgtsTaxiClearance); // the read-back is out before the route
        RouteAt(TaxiFlight20261212.LgtsAfterPush with { AtUtc = TaxiFlight20261212.At(1, 17, 15) });
        await _service.LastReadout;
        Assert.Single(Spoken);

        // The same route written again within the window: not a second line.
        RouteAt(TaxiFlight20261212.LgtsAfterPush with { AtUtc = TaxiFlight20261212.At(1, 17, 18) });
        await _service.LastReadout;
        Assert.Single(Spoken);
    }

    [Fact]
    public async Task ARouteChangeSixteenSecondsFromTheClearance_IsNotThatClearance()
    {
        await LoadNetworksAsync();
        RouteAt(TaxiFlight20261212.LgtsAfterPush with { AtUtc = TaxiFlight20261212.At(1, 16, 48) });
        AtcAt(TaxiFlight20261212.At(1, 17, 4), TaxiFlight20261212.LgtsTaxiClearance);
        await _service.LastReadout;

        Assert.Empty(Spoken);
        Assert.Empty(Events());
    }

    [Fact]
    public async Task ARunningChecklist_HoldsTheLine_UntilItEnds()
    {
        await LoadNetworksAsync();
        _checklistBusy = true;
        RouteAt(TaxiFlight20261212.LgtsAfterPush);
        AtcAt(TaxiFlight20261212.At(1, 17, 4), TaxiFlight20261212.LgtsTaxiClearance);
        await _service.LastReadout;

        Assert.Single(Spoken);
        Assert.Equal(3, _waits);
        var logged = Assert.Single(Events());
        Assert.Equal("checklist", logged.GetProperty("waitReason").GetString());
        Assert.Equal(3000, logged.GetProperty("waitedMs").GetInt32());
    }

    [Fact]
    public async Task AChecklistThatNeverEnds_TheLineIsNotSaid()
    {
        await LoadNetworksAsync();
        _checklistBusy = true;
        _waits = int.MinValue; // the checklist stays busy
        RouteAt(TaxiFlight20261212.LgtsAfterPush);
        AtcAt(TaxiFlight20261212.At(1, 17, 4), TaxiFlight20261212.LgtsTaxiClearance);
        await _service.LastReadout;

        Assert.Empty(Spoken);
        Assert.Equal("not-said", Assert.Single(Events()).GetProperty("outcome").GetString());
    }

    // ---- on request ----

    [Theory]
    [InlineData("What's our taxi route?")]
    [InlineData("what is our taxi route")]
    [InlineData("Say the taxi route.")]
    [InlineData("Taxi route?")]
    public async Task OnRequest_TheWholeRoute(string utterance)
    {
        await LoadNetworksAsync();
        RouteAt(TaxiFlight20261212.LgtsAfterPush);

        Assert.True(_service.TryHandle(utterance));
        await Task.Yield();

        Assert.Equal(["Taxi via Charlie, Alpha four, Alpha, cross runway two eight, Alpha six to holding point three four."], Spoken);
    }

    [Fact]
    public void OnRequest_WithNoRoute_SaysSo_AlsoAfterSayIntentionsClearedIt()
    {
        Assert.True(_service.TryHandle("what's our taxi route"));
        RouteAt(TaxiFlight20261212.LgtsAfterPush);
        RouteAt(TaxiFlight20261212.LgtsCleared);
        Assert.True(_service.TryHandle("taxi route"));

        Assert.Equal([TaxiRouteLine.NoRoute, TaxiRouteLine.NoRoute], Spoken);
    }

    [Theory]
    [InlineData("taxi route, flaps one")]
    [InlineData("the taxi route is long")]
    [InlineData("taxi")]
    [InlineData("flaps one")]
    public void OnlyTheWholeUtterance_IsTheQuestion(string utterance)
    {
        RouteAt(TaxiFlight20261212.LgtsAfterPush);

        Assert.False(_service.TryHandle(utterance)); // left to command routing
        Assert.Empty(Spoken);
    }

    [Theory]
    [InlineData(FlightPhase.TakeoffRoll, true, 0, "takeoff-roll")]
    [InlineData(FlightPhase.LandingRollout, true, 0, "landing-rollout")]
    [InlineData(FlightPhase.InitialClimb, false, 600, "below-1000ft")]
    [InlineData(FlightPhase.Approach, false, 999, "below-1000ft")]
    public void OnRequest_NeverInTheRoll_NorBelowAThousandFeet(FlightPhase phase, bool onGround, double radioAltitudeFt, string reason)
    {
        RouteAt(TaxiFlight20261212.LgtsAfterPush);
        _phase.SetPhase(phase);
        _flight.Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = onGround, RadioAltitudeFt = radioAltitudeFt };

        Assert.True(_service.TryHandle("taxi route")); // heard, and answered with silence

        Assert.Empty(Spoken);
        var logged = Assert.Single(Events());
        Assert.Equal(("request", "not-said", reason), (logged.GetProperty("trigger").GetString(), logged.GetProperty("outcome").GetString(), logged.GetProperty("waitReason").GetString()));
    }

    [Fact]
    public void AboveAThousandFeet_AndOnTheGround_TheGateIsOpen()
    {
        _phase.SetPhase(FlightPhase.Climb);
        _flight.Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = false, RadioAltitudeFt = 1000 };
        Assert.Null(_gate.Hold());

        _phase.SetPhase(FlightPhase.TaxiOut);
        _flight.Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = true, RadioAltitudeFt = 0 };
        Assert.Null(_gate.Hold());

        _fo.Update(_ => new FoAvailability(true, FoAvailabilityStore.WalkaroundReason, DateTimeOffset.UtcNow));
        Assert.Equal(new FoLineHold("fo-away", false), _gate.Hold());
    }

    // ---- the option off: rc.17 ----

    [Fact]
    public async Task WithTheOptionOff_NothingIsSaid_NothingIsHeard_NothingIsRecorded_NothingIsAsked()
    {
        Assert.False(new SpeechOptions().TaxiRouteReadout);
        _options.TaxiRouteReadout = false;
        var source = new Source();
        var need = new TaxiRouteReadoutNeed(SpeechTestSupport.SpeechMonitor(_options));
        var loader = new TaxiNetworkLoader(
            _ofp, _phase, new GroundOpsSignals(), new TaxiNetworkCatalog([source], _eventLog, NullLogger<TaxiNetworkCatalog>.Instance), [need], NullLogger<TaxiNetworkLoader>.Instance);

        Assert.False(_service.Enabled);
        Assert.False(need.IsNeeded);
        await loader.EvaluateAsync(topOfDescent: false);
        Assert.Equal(0, source.Asked); // no facility request

        RouteAt(TaxiFlight20261212.LgtsAtTheGate);
        Assert.Empty(await _service.LinesAsync(Briefing(departure: true)));
        RouteAt(TaxiFlight20261212.LgtsAfterPush);
        AtcAt(TaxiFlight20261212.At(1, 17, 4), TaxiFlight20261212.LgtsTaxiClearance);
        _service.OnReadbackTransmitted(TaxiFlight20261212.LgtsTaxiClearance);
        await _service.LastReadout;
        Assert.False(_service.TryHandle("what's our taxi route"));

        Assert.Empty(_arbiter.Requests);
        Assert.Empty(Events());

        // On: the loader asks for the origin's network.
        _options.TaxiRouteReadout = true;
        await loader.EvaluateAsync(topOfDescent: false);
        Assert.Equal(1, source.Asked);
    }

    private sealed class Source : ITaxiNetworkSource
    {
        public int Asked { get; private set; }

        public Task<TaxiNetworkLoad?> LoadAsync(string icao, CancellationToken cancellationToken = default)
        {
            Asked++;
            return Task.FromResult<TaxiNetworkLoad?>(new TaxiNetworkLoad(TaxiFixtures.Network(icao), []));
        }
    }
}
