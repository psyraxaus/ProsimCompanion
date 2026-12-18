using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Airports;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Taxi;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The departure runway change offer and the arrival runway notice (2026-12-13,
/// speech.runwayChangeOffer). The runways are EXAMPLES: on the flight of 2026-12-12 the OFP,
/// the FMS and ATC all had runway 34 at LGTS (the "nothing" cell), and the log has no planned
/// landing runway and no ATIS landing runway for EFHK.
/// </summary>
public sealed class RunwayChangeOfferTests : IDisposable
{
    private readonly SpeechOptions _options = new() { RunwayChangeOffer = true };
    private readonly OfpStore _ofp = new();
    private readonly WeatherStore _weather = new();
    private readonly TaxiRouteStore _routes = new();
    private readonly Fms _fms = new() { DepartureRunway = "28", ArrivalRunway = "15" };
    private readonly GroundOpsSignals _signals = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly RunwayChangeOfferStore _store;
    private readonly FoLineGate _gate;
    private RunwayChangeOfferService? _service;

    public RunwayChangeOfferTests()
    {
        _store = new RunwayChangeOfferStore(_signals);
        _ofp.Set(new OfpData { OriginIcao = "LGTS", DestinationIcao = "EFHK", PlannedRunwayOut = "28", PlannedRunwayIn = "15" });
        _phase.SetPhase(FlightPhase.Departure);
        _gate = new FoLineGate(NullLogger<FoLineGate>.Instance, phase: _phase) { Delay = (_, _) => Task.CompletedTask };
    }

    public void Dispose()
    {
        _service?.Dispose();
        _gate.Dispose();
        _store.Dispose();
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private RunwayChangeOfferService Service(IDepartureRunwayChanger? changer = null, IDepartureAirportSource? departureAirport = null)
    {
        var spoken = new Mock<ISpokenText>();
        spoken.Setup(s => s.Airport("EFHK")).Returns("Helsinki");
        _service = new RunwayChangeOfferService(
            SpeechTestSupport.SpeechMonitor(_options), _ofp, _weather, _routes, _fms, _store, _arbiter, _gate, _phase, _signals,
            spoken.Object, _eventLog, NullLogger<RunwayChangeOfferService>.Instance, monitor: null, changer, departureAirport);
        _service.Start();
        return _service;
    }

    private void Atis(string icao, string activeRunway, bool arrival = false)
    {
        var weather = new AirportWeather(icao, "", "", "", activeRunway, null, null);
        _weather.Update(s => arrival ? s with { Arrival = weather } : s with { Departure = weather });
    }

    private static string InUse(RunwayChangeOfferService service)
        => $"{string.Join(',', service.DepartureInUse().Runways)} {service.DepartureInUse().Source}";

    private string[] Spoken => [.. _arbiter.Requests.Where(r => r.Tag == RunwayChangeOfferService.Tag).Select(r => r.Text)];

    private List<JsonElement> Events(string type)
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload"))];
    }

    // ---- the rule (owner: offer only when the FMS has not already been changed) ----

    [Theory]
    // in use, FMS, planned -> what
    [InlineData("34", "28", "28", RunwayChangeAction.Offer, "fms-is-planned")] // nobody changed the FMS
    [InlineData("34", "34", "28", RunwayChangeAction.Nothing, "fms-has-runway-in-use")] // the captain changed it already
    [InlineData("34", "34", "34", RunwayChangeAction.Nothing, "fms-has-runway-in-use")] // 2026-12-12: all three 34
    [InlineData("34", "16", "28", RunwayChangeAction.Statement, "fms-already-changed")] // changed, to a third runway
    [InlineData("34", "28", "34", RunwayChangeAction.Statement, "fms-already-changed")] // changed away from the plan
    [InlineData("34", "28", "", RunwayChangeAction.Statement, "planned-unknown")]
    [InlineData("34", "28", null, RunwayChangeAction.Statement, "planned-unknown")]
    [InlineData("34", null, "28", RunwayChangeAction.Nothing, "unknown")]
    [InlineData("34", "", "28", RunwayChangeAction.Nothing, "unknown")]
    [InlineData("", "28", "28", RunwayChangeAction.Nothing, "unknown")]
    [InlineData("RW34", "34", "28", RunwayChangeAction.Nothing, "fms-has-runway-in-use")]
    [InlineData("4L", "RW04L", "15", RunwayChangeAction.Nothing, "fms-has-runway-in-use")]
    [InlineData("04L", "4R", "04R", RunwayChangeAction.Offer, "fms-is-planned")]
    [InlineData("16", "34", "34", RunwayChangeAction.Offer, "fms-is-planned")] // the other end is another runway
    public void TheDecisionTable(string inUse, string? fms, string? planned, RunwayChangeAction action, string reason)
        => Assert.Equal(new RunwayChangeDecision(action, reason), RunwayChangeRule.Decide(inUse.Length == 0 ? [] : [inUse], fms, planned));

    [Fact]
    public void AnAtisWithTwoRunways_TheFmsHasOneOfThem_Nothing()
    {
        Assert.Equal(RunwayChangeAction.Nothing, RunwayChangeRule.Decide(["04L", "04R"], "04R", "15").Action);
        Assert.Equal(RunwayChangeAction.Offer, RunwayChangeRule.Decide(["04L", "04R"], "15", "15").Action);
    }

    [Theory]
    [InlineData("34", "34")]
    [InlineData("04L, 04R", "04L,04R")]
    [InlineData("RWY 22R", "22R")]
    [InlineData("4l / 4r", "04L,04R")]
    [InlineData("34 34", "34")]
    [InlineData("runway 37", "")]
    [InlineData("A4", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void TheRunwaysOfAnAtisText(string? text, string expected)
        => Assert.Equal(expected, string.Join(',', RunwayChangeRule.RunwaysIn(text)));

    [Theory]
    [InlineData(TaxiFlight20261212.LgtsTaxiClearance, "34")] // not the 28 of the hold-short
    [InlineData("Taxi to holding point runway zero-four-right via Zulu", "04R")]
    [InlineData("Taxi to holding-point Alpha 6, runway 16, via Charlie", "16")]
    [InlineData(TaxiFlight20261212.EfhkTaxiClearance, null)] // to a gate
    [InlineData(TaxiFlight20261212.LgtsCrossClearance, null)]
    [InlineData("hold-short-of runway 28", null)]
    [InlineData("", null)]
    public void TheDepartureRunwayOfATaxiClearance(string atc, string? expected)
        => Assert.Equal(expected, RunwayChangeRule.HoldingPointRunway(atc));

    [Theory]
    [InlineData("yes", true)]
    [InlineData("Yes please.", true)]
    [InlineData("affirm", true)]
    [InlineData("go ahead", true)]
    [InlineData("set it", true)]
    [InlineData("no", false)]
    [InlineData("negative", false)]
    [InlineData("No thanks, I'll do it.", false)]
    [InlineData("I'll do it", false)]
    [InlineData("leave it", false)]
    [InlineData("flaps one", null)]
    public void YesAndNo(string heard, bool? expected) => Assert.Equal(expected, RunwayChangeLines.Interpret(heard));

    [Fact]
    public void TheSentences()
    {
        var atis = new RunwayChangeOffer("34", "28", "28", "atis");

        Assert.Equal("ATIS has runway three four in use, we planned two eight. Shall I set three four in the MCDU?", RunwayChangeLines.Question(atis));
        Assert.Equal("ATIS has runway three four in use, we planned two eight, you'll want to change it in the MCDU.", RunwayChangeLines.Advice(atis));
        Assert.Equal("Ground gave us runway three four, we planned two eight, you'll want to change it in the MCDU.", RunwayChangeLines.Advice(atis with { Source = "atc" }));
        Assert.Equal("SayIntentions has runway three four for departure, we planned two eight, you'll want to change it in the MCDU.", RunwayChangeLines.Advice(atis with { Source = "sayintentions" }));
        Assert.Equal("Runway in use is three four, the FMS has two eight.", RunwayChangeLines.Statement(atis));
        Assert.Equal("Runway three four set. Please select the SID and recheck the takeoff data.", RunwayChangeLines.Changed("34"));
        Assert.Equal(
            "Helsinki ATIS has runway zero four left for landing, the FMS has one five.",
            RunwayChangeLines.ArrivalNotice(new RunwayChangeOffer("04L", "15", "15", "atis"), "Helsinki"));
        Assert.Equal(atis, RunwayChangeOffer.Parse(atis.Subject));
    }

    // ---- departure, advice only (no MCDU changer: the state of this build) ----

    [Fact]
    public async Task AfterTheBriefing_TheAtisRunwayIsNotThePlannedOneInTheFms_AdviceOnce()
    {
        var service = Service();
        Atis("LGTS", "34");
        await service.LastWork;
        Assert.Empty(Spoken); // before the departure briefing: nothing

        service.OnDepartureBriefed();
        await service.LastWork;
        Assert.Equal(["ATIS has runway three four in use, we planned two eight, you'll want to change it in the MCDU."], Spoken);
        Assert.False(_store.Asking.QuestionStands); // advice is not a question

        // The same runway again (a new ATIS letter, a phase change): not said again.
        Atis("LGTS", "34");
        _phase.SetPhase(FlightPhase.PushbackAndStart);
        await service.LastWork;
        Assert.Single(Spoken);

        var offered = Assert.Single(Events(RunwayChangeOfferService.OfferedEvent));
        Assert.Equal(("advice", "fms-is-planned", "34", "28", "28", "atis"), (
            offered.GetProperty("form").GetString(), offered.GetProperty("rule").GetString(), offered.GetProperty("inUse").GetString(),
            offered.GetProperty("fms").GetString(), offered.GetProperty("planned").GetString(), offered.GetProperty("source").GetString()));
    }

    [Fact]
    public async Task AnotherRunwayLater_IsSaidOnceToo_AndANewLegStartsOver()
    {
        var service = Service();
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        await service.LastWork;
        Atis("LGTS", "16");
        await service.LastWork;
        Assert.Equal(2, Spoken.Length);
        Assert.StartsWith("ATIS has runway one six in use", Spoken[1], StringComparison.Ordinal);

        _signals.RaiseFlightCycleReset();
        Atis("LGTS", "34");
        await service.LastWork;
        Assert.Equal(2, Spoken.Length); // a new leg: not before its briefing
        service.OnDepartureBriefed();
        await service.LastWork;
        Assert.Equal(3, Spoken.Length);
    }

    [Fact]
    public void TheAtisRunway_IsFromTheAirportTheAircraftStandsAt_AfterAnArrival()
    {
        // Commit BI: the plan LGTS-EFHK is flown and the aircraft stands at EFHK. The plan's
        // origin is the airport it left; the departure side is EFHK until the next plan.
        var here = new Mock<IDepartureAirportSource>();
        here.SetupGet(d => d.CurrentIcao).Returns("EFHK");
        var service = Service(departureAirport: here.Object);
        Atis("LGTS", "34");
        Atis("EFHK", "22L", arrival: true);

        Assert.Equal("22L atis", InUse(service));

        here.SetupGet(d => d.CurrentIcao).Returns("LGTS");                // at the plan's origin: as before
        Assert.Equal("34 atis", InUse(service));
    }

    [Fact]
    public async Task TheRunwayInUse_GroundsClearanceFirst_ThenSayIntentions_ThenTheAtis()
    {
        var service = Service();
        Atis("LGTS", "34");
        Assert.Equal("34 atis", InUse(service));

        _routes.Set(TaxiFlight20261212.LgtsAtTheGate with { Route = TaxiRouteParser.Parse("D, A4, RWY16") });
        Assert.Equal("16 sayintentions", InUse(service));

        // A route to the gate is not a departure runway.
        _routes.Set(TaxiFlight20261212.EfhkTaxiIn);
        Assert.Equal("atis", service.DepartureInUse().Source);

        service.OnDepartureBriefed();
        await service.LastWork;
        service.OnAtcLine("Taxi to holding point runway 10 via Charlie, hold-short-of runway 34.");
        await service.LastWork;
        Assert.Equal("10 atc", InUse(service));
        Assert.Equal("Ground gave us runway one zero, we planned two eight, you'll want to change it in the MCDU.", Spoken[^1]);
    }

    [Fact]
    public async Task TheFmsHasTheRunwayInUse_TheCaptainChangedItAlready_Nothing()
    {
        var service = Service();
        _fms.DepartureRunway = "34";
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        await service.LastWork;

        Assert.Empty(Spoken);
        Assert.Empty(Events(RunwayChangeOfferService.OfferedEvent));
    }

    [Fact]
    public async Task TheFmsHasAThirdRunway_OneStatement_NoOffer()
    {
        var service = Service(new Changer());
        _fms.DepartureRunway = "16";
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        await service.LastWork;

        Assert.Equal(["Runway in use is three four, the FMS has one six."], Spoken);
        Assert.False(_store.Asking.QuestionStands);
        Assert.Equal("statement", Assert.Single(Events(RunwayChangeOfferService.OfferedEvent)).GetProperty("form").GetString());
    }

    [Fact]
    public async Task TheFmsCannotBeRead_Nothing()
    {
        var service = Service();
        _fms.DepartureRunway = null;
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        await service.LastWork;

        Assert.Empty(Spoken);
    }

    [Theory]
    [InlineData(FlightPhase.TakeoffRoll)]
    [InlineData(FlightPhase.Climb)]
    [InlineData(FlightPhase.TaxiIn)]
    [InlineData(FlightPhase.ColdAndDark)]
    public async Task NotOnTheDepartureGround_Nothing(FlightPhase phase)
    {
        var service = Service();
        _phase.SetPhase(phase);
        service.OnDepartureBriefed();
        Atis("LGTS", "34");
        await service.LastWork;

        Assert.Empty(Spoken);
    }

    [Theory]
    [InlineData("Finnair 1898, line up and wait runway 34.")]
    [InlineData("Runway 34, cleared for takeoff.")]
    public async Task AfterTheLineUpClearance_NoOffer(string atc)
    {
        var service = Service();
        service.OnDepartureBriefed();
        service.OnAtcLine(atc);
        Atis("LGTS", "34");
        await service.LastWork;

        Assert.Empty(Spoken);
    }

    // ---- departure, with an MCDU changer (the seam of item 4; none is registered yet) ----

    [Fact]
    public async Task WithAnArmedChanger_TheOfferIsAQuestion_Yes_ChangesTheRunway()
    {
        var changer = new Changer { Result = new RunwayChangeAttempt(true, "34", null) };
        var service = Service(changer);
        Atis("LGTS", "34");
        service.OnDepartureBriefed();

        Assert.True(_store.Asking.QuestionStands);
        Assert.Equal(
            "ATIS has runway three four in use, we planned two eight. Shall I set three four in the MCDU?",
            RunwayChangeLines.Table.SpokenPrompt(_store.Asking.Question!));
        Assert.Empty(Spoken); // the dialogue says the question

        Assert.True(_store.Accept("voice"));
        await service.LastWork;

        Assert.Equal(["34"], changer.Asked);
        Assert.Equal(["Runway three four set. Please select the SID and recheck the takeoff data."], Spoken);
        Assert.Equal("question", Assert.Single(Events(RunwayChangeOfferService.OfferedEvent)).GetProperty("form").GetString());
        var result = Assert.Single(Events(RunwayChangeOfferService.ResultEvent));
        Assert.Equal(("changed", "28", "34", "34", "28", "atis"), (
            result.GetProperty("outcome").GetString(), result.GetProperty("fmsBefore").GetString(), result.GetProperty("fmsAfter").GetString(),
            result.GetProperty("inUse").GetString(), result.GetProperty("planned").GetString(), result.GetProperty("source").GetString()));
    }

    [Fact]
    public async Task Yes_ButTheChangeFails_HeSaysSo_AndTheReasonIsRecorded()
    {
        var changer = new Changer { Result = new RunwayChangeAttempt(false, "28", "TMPY page shows 28, expected 34 - erased") };
        var service = Service(changer);
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        _store.Accept("voice");
        await service.LastWork;

        Assert.Equal(["I couldn't change the runway, please do it."], Spoken);
        var result = Assert.Single(Events(RunwayChangeOfferService.ResultEvent));
        Assert.Equal(("failed", "28", "TMPY page shows 28, expected 34 - erased"), (
            result.GetProperty("outcome").GetString(), result.GetProperty("fmsAfter").GetString(), result.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task No_YourRunway_AndNoRepeatForThatRunway()
    {
        var changer = new Changer();
        var service = Service(changer);
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        Assert.True(_store.Decline("voice", "no thanks, I'll do it"));
        await service.LastWork;

        Assert.Equal(["Your runway."], Spoken);
        Assert.Empty(changer.Asked);

        Atis("LGTS", "34");
        _phase.SetPhase(FlightPhase.TaxiOut);
        Assert.False(_store.Asking.QuestionStands);
        Assert.Single(Spoken);
        Assert.Equal("declined", Assert.Single(Events(RunwayChangeOfferService.ResultEvent)).GetProperty("outcome").GetString());
    }

    [Fact]
    public void NoAnswer_NothingMore_AndNoRepeat()
    {
        var changer = new Changer();
        Service(changer).OnDepartureBriefed();
        Atis("LGTS", "34");
        Assert.True(_store.Asking.QuestionStands);

        _store.ExpireOverdue(DateTimeOffset.UtcNow.AddSeconds(61));
        Atis("LGTS", "34");

        Assert.False(_store.Asking.QuestionStands);
        Assert.Empty(Spoken);
        Assert.Empty(changer.Asked);
        Assert.Equal("unanswered", Assert.Single(Events(RunwayChangeOfferService.ResultEvent)).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AChangerThatIsNotArmed_AdviceOnly_NoQuestion()
    {
        var changer = new Changer { IsArmed = false };
        var service = Service(changer);
        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        await service.LastWork;

        Assert.False(_store.Asking.QuestionStands);
        Assert.Equal(["ATIS has runway three four in use, we planned two eight, you'll want to change it in the MCDU."], Spoken);
        Assert.Empty(changer.Asked);
    }

    // ---- arrival: a notice, never an MCDU write ----

    [Fact]
    public async Task InTheDescent_TheAtisLandingRunwayIsNotThePlannedOneInTheFms_OneNotice()
    {
        var changer = new Changer();
        var service = Service(changer);
        _phase.SetPhase(FlightPhase.Cruise);
        Atis("EFHK", "04L", arrival: true);
        await service.LastWork;
        Assert.Empty(Spoken); // not in the cruise

        _phase.SetPhase(FlightPhase.Descent);
        await service.LastWork;
        Assert.Equal(["Helsinki ATIS has runway zero four left for landing, the FMS has one five."], Spoken);

        Atis("EFHK", "04L", arrival: true);
        _phase.SetPhase(FlightPhase.Approach);
        await service.LastWork;
        Assert.Single(Spoken);
        Assert.False(_store.Asking.QuestionStands);
        Assert.Empty(changer.Asked);
        Assert.Equal("arrival-notice", Assert.Single(Events(RunwayChangeOfferService.OfferedEvent)).GetProperty("form").GetString());
    }

    [Theory]
    [InlineData("04L", "15")] // the FMS has the ATIS runway
    [InlineData("22L", "15")] // the FMS was changed already (not the planned 15)
    [InlineData(null, "15")] // the FMS cannot be read
    [InlineData("15", "")] // no planned runway: nobody can tell
    public async Task InTheDescent_NoNotice(string? fms, string planned)
    {
        var service = Service();
        _ofp.Set(new OfpData { OriginIcao = "LGTS", DestinationIcao = "EFHK", PlannedRunwayOut = "28", PlannedRunwayIn = planned });
        _fms.ArrivalRunway = fms;
        _phase.SetPhase(FlightPhase.Descent);
        Atis("EFHK", "04L", arrival: true);
        await service.LastWork;

        Assert.Empty(Spoken);
    }

    // ---- the option off: rc.17 ----

    [Fact]
    public async Task WithTheOptionOff_NothingIsSaid_NothingIsAsked_NothingIsRecorded()
    {
        Assert.False(new SpeechOptions().RunwayChangeOffer);
        _options.RunwayChangeOffer = false;
        var changer = new Changer();
        var service = Service(changer);

        Atis("LGTS", "34");
        service.OnDepartureBriefed();
        service.OnAtcLine(TaxiFlight20261212.LgtsTaxiClearance);
        _routes.Set(TaxiFlight20261212.LgtsAfterPush);
        _phase.SetPhase(FlightPhase.TaxiOut);
        _phase.SetPhase(FlightPhase.Descent);
        Atis("EFHK", "04L", arrival: true);
        await service.LastWork;

        Assert.Empty(_arbiter.Requests);
        Assert.False(_store.Asking.QuestionStands);
        Assert.Empty(changer.Asked);
        Assert.Equal(0, _fms.Reads); // the FMS is not even looked at
        Assert.Empty(Events(RunwayChangeOfferService.OfferedEvent));
    }

    private sealed class Fms : IFmsRunways
    {
        public string? DepartureRunway { get; set; }

        public string? ArrivalRunway { get; set; }

        public int Reads { get; private set; }

        public string? Departure()
        {
            Reads++;
            return DepartureRunway;
        }

        public string? Arrival()
        {
            Reads++;
            return ArrivalRunway;
        }
    }

    private sealed class Changer : IDepartureRunwayChanger
    {
        public bool IsArmed { get; set; } = true;

        public RunwayChangeAttempt Result { get; set; } = new(true, null, null);

        public List<string> Asked { get; } = [];

        public Task<RunwayChangeAttempt> ChangeAsync(string runway, CancellationToken cancellationToken = default)
        {
            Asked.Add(runway);
            return Task.FromResult(Result);
        }
    }
}
