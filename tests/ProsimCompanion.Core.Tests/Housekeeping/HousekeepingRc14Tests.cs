using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.App.Hosting;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Boarding;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Day;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Persona;
using ProsimCompanion.Speech.Questions;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Housekeeping;

/// <summary>The six small fixes of rc.14 (EGLL→EFHK on rc.13, 2026-12-10), one or two tests each.</summary>
public sealed class HousekeepingRc14Tests
{
    // ---- 1. the telemetry summary names a session log ---------------------------------------

    [Fact]
    public void TelemetrySummary_CurrentSession_IsTheNewestSessionLog_NotTheDebriefText()
    {
        var dir = Directory.CreateTempSubdirectory("pc-housekeeping-").FullName;
        try
        {
            var now = DateTime.UtcNow;
            Write(dir, "session-20261209-090000.jsonl", now.AddHours(-9));
            Write(dir, "session-20261209-234414.jsonl", now.AddMinutes(-10));
            Write(dir, "session-20261209-234414.debrief.txt", now); // written after the log: the newest file

            var files = TelemetryApiEndpoints.ListFiles(dir);
            Assert.Equal("session-20261209-234414.debrief.txt", files[0].Name);

            var summary = TelemetryApiEndpoints.BuildSummary(
                ProsimCompanion.Core.Diagnostics.AppBuildInfo.Create("1.0.0-rc.14+abc", ".NET", "Windows", "X64"), files, []);

            Assert.Equal("session-20261209-234414.jsonl", summary.CurrentSession?.Name);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TelemetrySummary_WithNoSessionLog_NamesNone()
    {
        var summary = TelemetryApiEndpoints.BuildSummary(
            ProsimCompanion.Core.Diagnostics.AppBuildInfo.Create("1.0.0-rc.14+abc", ".NET", "Windows", "X64"),
            [new TelemetryFileView("session-a.debrief.txt", 10, DateTimeOffset.UtcNow)], []);

        Assert.Null(summary.CurrentSession);
    }

    private static void Write(string dir, string name, DateTime writtenUtc)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, writtenUtc);
    }

    // ---- 2. the weather tile after a turnaround ---------------------------------------------

    private static readonly OfpData Ofp = new()
    {
        OriginIcao = "EGLL",
        OriginName = "LONDON HEATHROW",
        DestinationIcao = "EFHK",
        DestinationName = "HELSINKI VANTAA",
    };

    [Fact]
    public void WeatherCards_WithTheLegFlown_StayAtTheDestination_InPreflight()
    {
        // 03:47:38Z Shutdown → Preflight at EFHK: the local card went back to EGLL.
        Assert.Equal("EGLL", WeatherCardPlanner.Plan(Ofp, FlightPhase.Preflight).LocalIcao);

        var plan = WeatherCardPlanner.Plan(Ofp, FlightPhase.Preflight, legComplete: true);

        Assert.Equal("EFHK", plan.LocalIcao);
        Assert.Equal(WeatherCardPlanner.Plan(Ofp, FlightPhase.Shutdown), plan);
    }

    [Fact]
    public void WeatherLegState_LegIsFlown_UntilAnotherPlanArrives()
    {
        var turnaround = LegBoundarySnapshot.Empty with { State = LegBoundaryState.Turnaround, PlanId = "plan-1" };

        Assert.True(WeatherLegState.LegComplete(null, arrivedPlanId: "plan-1", planId: "plan-1"));       // arrival seen
        Assert.True(WeatherLegState.LegComplete(turnaround, arrivedPlanId: null, planId: "plan-1"));     // after a restart
        Assert.False(WeatherLegState.LegComplete(turnaround, arrivedPlanId: "plan-1", planId: "plan-2")); // the new OFP
        Assert.False(WeatherLegState.LegComplete(LegBoundarySnapshot.Empty with { PlanId = "plan-1" }, null, "plan-1"));
        Assert.False(WeatherLegState.LegComplete(turnaround, "plan-1", planId: null));
        Assert.True(WeatherLegState.IsArrival(FlightPhase.TaxiIn));
        Assert.False(WeatherLegState.IsArrival(FlightPhase.Preflight));
    }

    // ---- 3. MEL days count from the duty day's start ----------------------------------------

    [Fact]
    public void MelDays_AreTheSame_BeforeAndAfterMidnight_OfOneDuty()
    {
        var dir = Directory.CreateTempSubdirectory("pc-housekeeping-techlog-").FullName;
        try
        {
            var clock = new TestTimeProvider { Now = new DateTimeOffset(2026, 12, 9, 23, 44, 0, TimeSpan.Zero) };
            var day = new DayStatusStore();
            day.Update(DaySnapshot.Empty with { OpenDutyStartUtc = clock.Now });
            using var techLog = new TechLogService(
                OptionsSupport.Monitor(new TechLogOptions { Path = Path.Combine(dir, "techlog.json") }),
                SpeechTestSupport.TempEventLog(), new FakePhaseSource(), NullLogger<TechLogService>.Instance, clock, day);
            var defect = techLog.NewDraft("manual", "APU inoperative", MelCategory.C);
            var atReport = techLog.DaysRemaining(defect);

            clock.Now = new DateTimeOffset(2026, 12, 10, 3, 50, 0, TimeSpan.Zero); // the same duty, the next UTC date

            Assert.Equal(atReport, techLog.DaysRemaining(defect));

            day.Update(DaySnapshot.Empty); // the duty ended: today again
            Assert.Equal(atReport - 1, techLog.DaysRemaining(defect));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- 4. the cabin reports ready again after a hold --------------------------------------

    private static CabinTickSample Descending(double altFt) => new(
        FlightPhase.Descent, DoorsClosed: true, BeaconOn: true, SeatbeltSignsMode: 1, AltitudeFt: altFt, HasBeenAirborne: true);

    [Fact]
    public void CabinReady_GivenInTheHold_ComesAgainAfterTheHold()
    {
        // Hold read back 03:06:26Z, cabin.ready 03:08:37Z, left the hold 03:14:32Z.
        var core = new CabinCrewCore();
        var options = new CabinOptions();
        core.OnHoldEntered();
        Assert.Equal(CabinAction.ReadyReport, core.Evaluate(Descending(10000), options, () => 0));
        Assert.Equal(CabinAction.None, core.Evaluate(Descending(10000), options, () => 0));

        Assert.True(core.OnHoldLeft());

        Assert.Equal(CabinAction.ReadyReport, core.Evaluate(Descending(9000), options, () => 0));
        Assert.Equal(CabinAction.None, core.Evaluate(Descending(8000), options, () => 0));
    }

    [Fact]
    public void CabinReady_GivenBeforeTheHold_ComesAgainAfterIt_AndNoHoldChangesNothing()
    {
        var options = new CabinOptions();
        var held = new CabinCrewCore();
        Assert.Equal(CabinAction.ReadyReport, held.Evaluate(Descending(9500), options, () => 0));
        held.OnHoldEntered();
        Assert.Equal(CabinAction.None, held.Evaluate(Descending(9500), options, () => 0)); // not again in the hold
        Assert.True(held.OnHoldLeft());
        Assert.Equal(CabinAction.ReadyReport, held.Evaluate(Descending(9000), options, () => 0));

        var direct = new CabinCrewCore();
        Assert.Equal(CabinAction.ReadyReport, direct.Evaluate(Descending(9500), options, () => 0));
        Assert.False(direct.OnHoldLeft()); // "leave the hold" with no hold heard
        Assert.Equal(CabinAction.None, direct.Evaluate(Descending(9000), options, () => 0));
    }

    [Theory]
    [InlineData("Finnair 1332, hold at LAKUT as published, flight level 100, expect further clearance at 0320.", HoldClearanceKind.Enter)]
    [InlineData("Enter the holding at LAKUT, maintain flight level one hundred.", HoldClearanceKind.Enter)]
    [InlineData("You're cleared to leave the hold at LAKUT. Resume your arrival.", HoldClearanceKind.Leave)]
    [InlineData("Holding is cancelled, proceed direct LAKUT.", HoldClearanceKind.Leave)]
    [InlineData("Hold short of runway 22 left.", HoldClearanceKind.None)]
    [InlineData("Taxi to holding point runway 27 right via Alpha.", HoldClearanceKind.None)]
    [InlineData("Hold position.", HoldClearanceKind.None)]
    [InlineData("Descend flight level 100.", HoldClearanceKind.None)]
    public void HoldClearance_Classify(string atc, HoldClearanceKind expected)
        => Assert.Equal(expected, HoldClearance.Classify(atc));

    // ---- 5. the passenger count at doors closed ---------------------------------------------

    [Fact]
    public void GateClose_WaitsForTheBoardedCounter_AndKeepsBothCounts()
    {
        // 00:08:09Z ClosedAfterBoarding with 124 of 127; the cabin reported 127.
        var closed = new DateTimeOffset(2026, 12, 10, 0, 8, 9, TimeSpan.Zero);
        Assert.True(GateClosePaxSettle.Needed(124, 127));
        Assert.False(GateClosePaxSettle.Needed(127, 127));
        Assert.False(GateClosePaxSettle.Needed(null, 127));
        var settle = new GateClosePaxSettle(124, closed);

        Assert.False(settle.Poll(125, 127, closed.AddSeconds(2)));
        Assert.False(settle.Poll(126, 127, closed.AddSeconds(8)));
        Assert.True(settle.Poll(127, 127, closed.AddSeconds(12))); // everybody counted

        Assert.Equal(127, settle.PaxNow);
        Assert.Equal(124, settle.PaxAtClose);
    }

    [Fact]
    public void GateClose_CounterThatStops_IsFinalAfterTheQuietTime_AndNeverGoesDown()
    {
        var closed = new DateTimeOffset(2026, 12, 10, 0, 8, 9, TimeSpan.Zero);
        var settle = new GateClosePaxSettle(124, closed);

        Assert.False(settle.Poll(125, 127, closed.AddSeconds(3)));
        Assert.False(settle.Poll(0, 127, closed.AddSeconds(9)));    // GSX cleared its counter
        Assert.True(settle.Poll(null, 127, closed.AddSeconds(13))); // 10 s with no move

        Assert.Equal(125, settle.PaxNow);
        Assert.True(new GateClosePaxSettle(124, closed).Poll(124, 127, closed + GateClosePaxSettle.Longest));
    }

    // ---- 6. the "here" fence in the other prompts -------------------------------------------

    [Fact]
    public void HereFence_IsInThePlaceChatAndSmallTalkPrompts()
    {
        const string Fence = "Do not say that a landmark, town or feature is 'here', 'below', 'beneath us' or 'near' us";

        Assert.Contains(Fence, FoQuestionCore.PlaceSystemPrompt("", hasSource: false), StringComparison.Ordinal);
        Assert.DoesNotContain(Fence, FoQuestionCore.PlaceSystemPrompt("", hasSource: true), StringComparison.Ordinal);
        Assert.Contains(Fence, FoQuestionCore.ChatSystemPrompt(""), StringComparison.Ordinal);
        Assert.Contains(Fence, SmallTalkBank.SystemPrompt(SmallTalkKind.View, ""), StringComparison.Ordinal);
    }
}
