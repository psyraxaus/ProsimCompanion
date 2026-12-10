using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Speech.Monitoring;
using Xunit;

namespace ProsimCompanion.Core.Tests.Flight;

/// <summary>The cruise burn against the plan (2026-12-09, ProSim 1.76b7 beta: about 400 kg/h
/// against about 2,200 planned for 92 minutes, the fuel checks said "4.1 tonnes above plan"
/// and the debrief "as expected"; 2026-12-10 on 1.75.2: about 1,810 against 2,260).</summary>
public sealed class FuelBurnCheckTests : IDisposable
{
    private static readonly DateTimeOffset Takeoff = new(2026, 12, 10, 0, 54, 31, TimeSpan.Zero);
    private static readonly DateTimeOffset CruiseStart = Takeoff.AddMinutes(22);

    private readonly SopOptions _sop = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly FuelLogStore _log = new();
    private readonly FakeDataRefs _refs = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly FuelBurnCheckMonitor _monitor;

    public FuelBurnCheckTests()
    {
        _refs.Values[ProsimDataRefNames.Engine1FuelFlowKgh.Name] = 205.0;
        _refs.Values[ProsimDataRefNames.Engine2FuelFlowKgh.Name] = 198.0;
        _monitor = new FuelBurnCheckMonitor(
            SpeechTestSupport.SopMonitor(_sop), _phase, _log, _refs, _arbiter, _eventLog,
            NullLogger<FuelBurnCheckMonitor>.Instance);
    }

    public void Dispose() => _monitor.Dispose();

    /// <summary>A log with a fix every twelve planned minutes from the cruise start on:
    /// <paramref name="plannedKgh"/> in the plan, <paramref name="measuredKgh"/> flown, the
    /// first <paramref name="stamped"/> cruise fixes passed on time. Row 0 is the origin.</summary>
    private static FuelLogSnapshot Log(double plannedKgh, double measuredKgh, int stamped, int fixes = 8)
    {
        var rows = new List<FuelLogRow> { new(0, "ORIG", TimeSpan.Zero, 9477, Takeoff, 9477) };
        for (var i = 0; i < fixes; i++)
        {
            var minutes = 24 + (12 * i);
            var passed = i < stamped;
            rows.Add(new FuelLogRow(
                i + 1,
                $"FIX{i + 1}",
                TimeSpan.FromMinutes(minutes),
                8000 - (plannedKgh * 12 / 60 * i),
                passed ? Takeoff.AddMinutes(minutes) : null,
                passed ? 8300 - (measuredKgh * 12 / 60 * i) : null));
        }

        return new FuelLogSnapshot("EGLL-EFHK-9-r1", "EGLL", "EFHK", rows, 3317, Takeoff);
    }

    private IReadOnlyList<FuelBurnWindow> Fly(double plannedKgh, double measuredKgh, int stamped)
    {
        _log.Update(_ => Log(plannedKgh, measuredKgh, stamped));
        return _monitor.ProcessTick(Takeoff.AddMinutes(24 + (12 * Math.Max(0, stamped - 1))).AddSeconds(5));
    }

    private void EnterCruise()
    {
        _log.Update(_ => Log(2200, 2200, stamped: 0));
        _phase.SetPhase(FlightPhase.Cruise);
        Assert.Empty(_monitor.ProcessTick(CruiseStart));
    }

    private async Task<List<JsonElement>> Events()
    {
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == FuelBurnCheckMonitor.EventType)
            .Select(e => e.GetProperty("payload"))];
    }

    // ---- the pure window ---------------------------------------------------------------------

    [Fact]
    public void Window_NeedsTwentyMinutesBetweenTheTwoFixes()
    {
        Assert.Null(FuelBurnCheckCore.NextWindow(Log(2200, 2200, stamped: 2), 0, CruiseStart, 25)); // 12 minutes

        var window = FuelBurnCheckCore.NextWindow(Log(2200, 2200, stamped: 3), 0, CruiseStart, 25);
        Assert.NotNull(window);
        Assert.Equal(("FIX1", "FIX3"), (window.FromFix, window.ToFix));
        Assert.Equal(24, window.Minutes);
        Assert.Equal(2200, window.MeasuredKgh);
        Assert.Equal(2200, window.PlannedKgh);
        Assert.False(window.Outside);
    }

    [Fact]
    public void Window_EighteenHundredAgainstTwentyTwoSixty_IsWithinTwentyFivePercent()
    {
        // 2026-12-10: 1,812 kg/h measured at FL370, 2,260 planned LARGA → MAKUR.
        var window = FuelBurnCheckCore.NextWindow(Log(2260, 1800, stamped: 3), 0, CruiseStart, 25)!;

        Assert.Equal(1800, window.MeasuredKgh);
        Assert.Equal(2260, window.PlannedKgh);
        Assert.Equal(-20.4, window.DeviationPercent);
        Assert.False(window.Outside);
        Assert.True(FuelBurnCheckCore.NextWindow(Log(2260, 1800, stamped: 3), 0, CruiseStart, 15)!.Outside);
    }

    [Fact]
    public void Window_FourHundredAgainstTwentyTwoHundred_IsOutside()
    {
        var window = FuelBurnCheckCore.NextWindow(Log(2200, 400, stamped: 3), 0, CruiseStart, 25)!;

        Assert.Equal(400, window.MeasuredKgh);
        Assert.Equal(-81.8, window.DeviationPercent);
        Assert.True(window.Outside);
        Assert.Equal(
            "Fuel flow looks low: we are burning about 400 kilos an hour against 2,200 planned. Worth a look at the fuel page.",
            FuelBurnCheckCore.AdvisoryText(window));
    }

    [Fact]
    public void Window_NeverStartsBeforeTheCruise_AndABurnAboveThePlanIsHigh()
    {
        // The origin row (takeoff) and the climb are not cruise: the window starts at FIX1.
        var window = FuelBurnCheckCore.NextWindow(Log(2200, 3000, stamped: 3), 0, CruiseStart, 25)!;

        Assert.Equal(1, window.FromIndex);
        Assert.True(window.Outside);
        Assert.StartsWith("Fuel flow looks high: we are burning about 3,000 kilos an hour against 2,200 planned.", FuelBurnCheckCore.AdvisoryText(window), StringComparison.Ordinal);
    }

    // ---- the monitor -------------------------------------------------------------------------

    [Fact]
    public async Task OutsideOnTwoWindowsInARow_OneAdvisory_AndTheEventCarriesTheFigures()
    {
        _sop.Monitoring.FuelBurnCheckEnabled = true;
        EnterCruise();

        Assert.Single(Fly(2200, 400, stamped: 3));
        Assert.Empty(_arbiter.Requests); // one window outside is not yet a pattern

        Assert.Single(Fly(2200, 400, stamped: 5));
        var advisory = Assert.Single(_arbiter.Requests);
        Assert.Equal("Fuel flow looks low: we are burning about 400 kilos an hour against 2,200 planned. Worth a look at the fuel page.", advisory.Text);
        Assert.Equal(FuelBurnCheckMonitor.AdvisoryTag, advisory.Tag);

        Assert.Single(Fly(2200, 400, stamped: 7));
        Assert.Single(_arbiter.Requests); // once per flight

        var events = await Events();
        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.Equal("outside", e.GetProperty("outcome").GetString()));
        Assert.Equal(400, events[1].GetProperty("measuredKgh").GetDouble());
        Assert.Equal(2200, events[1].GetProperty("plannedKgh").GetDouble());
        Assert.Equal(-81.8, events[1].GetProperty("deviationPercent").GetDouble());
        Assert.Equal(205, events[1].GetProperty("ff1").GetDouble());
        Assert.Equal(198, events[1].GetProperty("ff2").GetDouble());
        Assert.Equal("FIX3-FIX5", events[1].GetProperty("fixes").GetString());
        Assert.Equal([false, true, false], events.Select(e => e.GetProperty("spoken").GetBoolean()));
    }

    [Fact]
    public async Task OptionOff_TheEventIsRecorded_AndNothingIsSpoken()
    {
        EnterCruise();

        Fly(2200, 400, stamped: 3);
        Fly(2200, 400, stamped: 5);

        Assert.Empty(_arbiter.Requests);
        var events = await Events();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("outside", e.GetProperty("outcome").GetString()));
        Assert.All(events, e => Assert.False(e.GetProperty("spoken").GetBoolean()));
    }

    [Fact]
    public async Task WithinTheTolerance_IsRecordedAsWithin_AndNotSpoken()
    {
        _sop.Monitoring.FuelBurnCheckEnabled = true;
        EnterCruise();

        Fly(2260, 1800, stamped: 3);
        Fly(2260, 1800, stamped: 5);

        Assert.Empty(_arbiter.Requests);
        var events = await Events();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("within", e.GetProperty("outcome").GetString()));
    }

    [Fact]
    public void AWindowWithinThePlan_BetweenTwoOutside_BreaksTheRun()
    {
        _sop.Monitoring.FuelBurnCheckEnabled = true;
        EnterCruise();

        Fly(2200, 400, stamped: 3);     // outside
        // The next stretch on plan: FIX3 → FIX5 at 2,200 from where the first one ended.
        var log = Log(2200, 400, stamped: 5);
        var rows = log.Rows.ToList();
        rows[5] = rows[5] with { ActualFobKg = rows[3].ActualFobKg - 880 };
        _log.Update(_ => log with { Rows = rows });
        var second = Assert.Single(_monitor.ProcessTick(Takeoff.AddMinutes(73)));
        Assert.False(second.Outside);

        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void OutsideTheCruisePhase_NothingIsJudged()
    {
        _sop.Monitoring.FuelBurnCheckEnabled = true;
        _phase.SetPhase(FlightPhase.Climb);

        Assert.Empty(Fly(2200, 400, stamped: 5));
        _phase.SetPhase(FlightPhase.Descent);
        Assert.Empty(Fly(2200, 400, stamped: 7));
        Assert.Empty(_arbiter.Requests);
    }
}
