using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Company;
using ProsimCompanion.Speech.Playback;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

public sealed class CabinCrewCoreTests
{
    private static CabinTickSample Sample(
        FlightPhase phase,
        bool doorsClosed = true,
        bool beaconOn = true,
        int signs = 1,
        double altFt = 5000,
        double vsFpm = 0,
        bool airborne = true)
        => new(phase, doorsClosed, beaconOn, signs, altFt, vsFpm, airborne);

    private static readonly Func<double> NeverRoll = () => 1.0;

    private static readonly DateTimeOffset T0 = new(2026, 9, 27, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The pre-#134 behaviour: no securing wait at all.</summary>
    private static CabinOptions Instant() => new() { CabinSecureMinDelaySeconds = 0, CabinSecureSecondsPerPax = 0 };

    [Fact]
    public void SecureReport_FiresOnceWithDoorsAndBeacon()
    {
        var core = new CabinCrewCore();
        var options = Instant();

        Assert.Equal(CabinAction.SecureReport,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart), options, NeverRoll));
        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.TaxiOut), options, NeverRoll));
    }

    [Fact]
    public void SecureReport_WaitsForTheDrawnDelay()
    {
        // Issue #134 (Nico): doors closed + beacon on arms min + roll × pax × perPax; the
        // report fires only when that expires. 30 s + 0.5 × 100 pax × 1 s/pax = 80 s.
        var core = new CabinCrewCore();
        var options = new CabinOptions { CabinSecureMinDelaySeconds = 30, CabinSecureSecondsPerPax = 1.0 };
        CabinTickSample At(int seconds) => Sample(FlightPhase.PushbackAndStart) with
        {
            PaxOnBoard = 100,
            NowUtc = T0.AddSeconds(seconds),
        };

        Assert.Equal(CabinAction.SecureArmed, core.Evaluate(At(0), options, () => 0.5));
        Assert.Equal(80, core.SecureDelaySeconds);
        Assert.Equal(T0.AddSeconds(80), core.SecureDueAtUtc);

        Assert.Equal(CabinAction.None, core.Evaluate(At(1), options, NeverRoll));
        Assert.Equal(CabinAction.None, core.Evaluate(At(79), options, NeverRoll));
        Assert.Equal(CabinAction.SecureReport, core.Evaluate(At(80) with { Phase = FlightPhase.TaxiOut }, options, NeverRoll));
        Assert.Null(core.SecureDueAtUtc);
        Assert.Equal(CabinAction.None, core.Evaluate(At(81), options, NeverRoll));
    }

    [Fact]
    public void SecureTimer_HoldsTheReportWhileADoorIsOpen_NeverCancels()
    {
        // A re-opened door (or beacon off during a paused push) after arming holds the
        // report until the conditions are back; the drawn wait is not re-rolled.
        var core = new CabinCrewCore();
        var options = new CabinOptions { CabinSecureMinDelaySeconds = 10, CabinSecureSecondsPerPax = 0 };

        Assert.Equal(CabinAction.SecureArmed,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart) with { NowUtc = T0 }, options, NeverRoll));
        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart, doorsClosed: false) with { NowUtc = T0.AddSeconds(20) }, options, NeverRoll));
        Assert.Equal(10, core.SecureDelaySeconds);
        Assert.Equal(CabinAction.SecureReport,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart) with { NowUtc = T0.AddSeconds(21) }, options, NeverRoll));
    }

    [Theory]
    [InlineData(45, 1.0, 180, 0.0, 45)]     // losing roll: minimum only
    [InlineData(45, 1.0, 180, 1.0, 225)]    // full spread
    [InlineData(45, 1.0, 0, 1.0, 45)]       // no pax known: minimum only
    [InlineData(0, 0.0, 180, 1.0, 0)]       // instant (pre-#134 behaviour)
    [InlineData(-5, -1.0, 180, 1.0, 0)]     // misconfigured negatives degrade to instant
    [InlineData(60, 0.5, 150, 0.4, 90)]     // 60 + 0.4 × 150 × 0.5 = 90
    public void SecureDelay_IsMinimumPlusRandomShareOfPaxFactor(int min, double perPax, int pax, double roll, int expected)
    {
        var options = new CabinOptions { CabinSecureMinDelaySeconds = min, CabinSecureSecondsPerPax = perPax };

        Assert.Equal(expected, CabinCrewCore.SecureDelay(options, pax, roll));
    }

    /// <summary>Issue #167: the once-per-flight latches survive a restart — the cabin that
    /// already reported secure does not ring again, the armed purser call keeps its due time.</summary>
    [Fact]
    public void Latches_RoundTripThroughCaptureAndRestore()
    {
        var core = new CabinCrewCore();
        var options = new CabinOptions { CabinSecureMinDelaySeconds = 0, CabinSecureSecondsPerPax = 0, CruiseQuery = true, CruiseQueryDelayMinutes = 10 };
        Assert.Equal(CabinAction.SecureReport, core.Evaluate(Sample(FlightPhase.TaxiOut) with { NowUtc = T0 }, options, NeverRoll));
        Assert.Equal(CabinAction.None, core.Evaluate(Sample(FlightPhase.Cruise) with { NowUtc = T0.AddMinutes(30) }, options, NeverRoll));
        var state = core.Capture();
        Assert.True(state.SecureDone);
        Assert.True(state.CruiseQueryArmed);
        Assert.Equal(T0.AddMinutes(30).AddSeconds(core.CruiseQueryDelaySeconds), state.CruiseQueryDueAtUtc);

        var restored = new CabinCrewCore();
        restored.Restore(state);

        Assert.Equal(state, restored.Capture());
        Assert.Equal(CabinAction.None, restored.Evaluate(Sample(FlightPhase.TaxiOut) with { NowUtc = T0.AddMinutes(31) }, options, NeverRoll));
        Assert.Equal(CabinAction.CruiseQuery, restored.Evaluate(Sample(FlightPhase.Cruise) with { NowUtc = T0.AddMinutes(60) }, options, NeverRoll));
        Assert.Equal(CabinCrewCore.LatchState.Empty, new CabinCrewCore().Capture());
    }

    [Fact]
    public void Rearm_ClearsTheSecureTimer()
    {
        var core = new CabinCrewCore();
        var options = new CabinOptions { CabinSecureMinDelaySeconds = 10, CabinSecureSecondsPerPax = 0 };

        Assert.Equal(CabinAction.SecureArmed,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart) with { NowUtc = T0 }, options, NeverRoll));
        core.OnPhaseChanged(FlightPhase.Shutdown, FlightPhase.ColdAndDark);
        Assert.Null(core.SecureDueAtUtc);
        Assert.Equal(0, core.SecureDelaySeconds);

        // The next leg draws afresh — it does not inherit the expired timer.
        Assert.Equal(CabinAction.SecureArmed,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart) with { NowUtc = T0.AddMinutes(30) }, options, NeverRoll));
    }

    [Theory]
    [InlineData(false, true)]   // a door open
    [InlineData(true, false)]   // beacon off
    public void SecureReport_RequiresDoorsAndBeacon(bool doorsClosed, bool beaconOn)
    {
        var core = new CabinCrewCore();

        Assert.Equal(CabinAction.None, core.Evaluate(
            Sample(FlightPhase.PushbackAndStart, doorsClosed, beaconOn),
            new CabinOptions(), NeverRoll));
    }

    [Fact]
    public void ReadyReport_FiresBelowAltitudeWithSignsOn()
    {
        var core = new CabinCrewCore();
        var options = new CabinOptions();

        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.Descent, altFt: 12000), options, NeverRoll));
        Assert.Equal(CabinAction.ReadyReport,
            core.Evaluate(Sample(FlightPhase.Descent, altFt: 9000), options, NeverRoll));
        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.Approach, altFt: 3000), options, NeverRoll));
    }

    [Fact]
    public void ReadyReport_NeverFiresWhileClimbing()
    {
        // Issue #48: a spurious Approach phase during climb-out (stuck gear lever) made the
        // cabin announce "secure for landing" on takeoff — the VS guard blocks it.
        var core = new CabinCrewCore();
        var options = new CabinOptions();

        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.Approach, altFt: 3000, vsFpm: 2000), options, NeverRoll));

        // Once genuinely descending, the report still fires (once).
        Assert.Equal(CabinAction.ReadyReport,
            core.Evaluate(Sample(FlightPhase.Approach, altFt: 3000, vsFpm: -800), options, NeverRoll));
    }

    [Fact]
    public void ReadyReport_RequiresHavingBeenAirborneThisSession()
    {
        // Issue #59 (flight test 2026-08-16): a bogus startup Approach classification fired
        // "secure for landing" on a cold aircraft at the gate. Without an actual flight this
        // session, the landing report must never fire.
        var core = new CabinCrewCore();
        var options = new CabinOptions();

        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.Approach, altFt: 3000, airborne: false), options, NeverRoll));

        // Once the session has genuinely been airborne, the same conditions fire the report.
        Assert.Equal(CabinAction.ReadyReport,
            core.Evaluate(Sample(FlightPhase.Approach, altFt: 3000), options, NeverRoll));
    }

    [Fact]
    public void ReadyReport_SignsAutoDoesNotTrigger()
    {
        // S_OH_SIGNS is 3-state: 0=Auto 1=On 2=Off. Only ON counts (predecessor parity).
        var core = new CabinCrewCore();

        Assert.Equal(CabinAction.None, core.Evaluate(
            Sample(FlightPhase.Descent, signs: 0, altFt: 9000), new CabinOptions(), NeverRoll));
    }

    [Fact]
    public void ReadyReport_ZeroAltitudeMeansNoData()
    {
        var core = new CabinCrewCore();

        Assert.Equal(CabinAction.None, core.Evaluate(
            Sample(FlightPhase.Descent, altFt: 0), new CabinOptions(), NeverRoll));
    }

    [Fact]
    public void Rearm_OnColdAndDark_AndOnTurnaroundPreflight()
    {
        var core = new CabinCrewCore();
        var options = Instant();
        Assert.Equal(CabinAction.SecureReport,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart), options, NeverRoll));

        // The predecessor only re-armed at ColdAndDark; a turnaround Preflight re-arms too.
        core.OnPhaseChanged(FlightPhase.Shutdown, FlightPhase.Preflight);
        Assert.Equal(CabinAction.SecureReport,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart), options, NeverRoll));

        core.OnPhaseChanged(FlightPhase.Shutdown, FlightPhase.ColdAndDark);
        Assert.Equal(CabinAction.SecureReport,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart), options, NeverRoll));

        // A mid-flight phase change must NOT re-arm.
        core.OnPhaseChanged(FlightPhase.Climb, FlightPhase.Cruise);
        Assert.Equal(CabinAction.None,
            core.Evaluate(Sample(FlightPhase.PushbackAndStart), options, NeverRoll));
    }

    /// <summary>A sample at the gate while GSX boards: <paramref name="boarded"/> of 112.</summary>
    private static CabinTickSample Boarding(int boarded, bool active = true, bool ofp = true, bool afterDuty = false, FlightPhase phase = FlightPhase.Departure)
        => Sample(phase, doorsClosed: false, beaconOn: false, airborne: false) with
        {
            BoardingActive = active,
            PaxBoarded = boarded,
            PaxTarget = 112,
            OfpLoaded = ofp,
            AfterDuty = afterDuty,
        };

    [Fact]
    public void BoardingDelay_OneRollPerFlight_LosingRollConsumesIt()
    {
        var core = new CabinCrewCore();
        var options = new CabinOptions { AmbientEvents = true, BoardingDelayProbability = 0.5 };

        // Losing roll (1.0 ≥ 0.5) consumes the flight's one chance.
        Assert.Equal(CabinAction.None, core.Evaluate(Boarding(60), options, NeverRoll));
        Assert.Equal(CabinAction.None, core.Evaluate(Boarding(70), options, () => 0.0));

        core.OnPhaseChanged(FlightPhase.Shutdown, FlightPhase.ColdAndDark);
        Assert.Equal(CabinAction.BoardingDelay, core.Evaluate(Boarding(60), options, () => 0.0));
    }

    [Fact]
    public void BoardingDelay_0To112Passengers_TheRollIsOnlyInsideTheWindow()
    {
        // 2026-12-11: the call came at 02:04:40Z, 22 minutes before boarding started.
        var core = new CabinCrewCore();
        var options = new CabinOptions { AmbientEvents = true, BoardingDelayProbability = 1.0 };
        var rolls = 0;
        double Roll()
        {
            rolls++;
            return 0.0;
        }

        Assert.Equal(CabinAction.None, core.Evaluate(Boarding(0, active: false, phase: FlightPhase.Preflight), options, Roll)); // at the gate, no boarding
        foreach (var boarded in new[] { 0, 10, 30, 55 })
        {
            Assert.Equal(CabinAction.None, core.Evaluate(Boarding(boarded), options, Roll)); // under 50 % (56 of 112)
        }

        Assert.Equal(0, rolls);
        Assert.Equal(CabinAction.BoardingDelay, core.Evaluate(Boarding(56), options, Roll));
        Assert.Equal(1, rolls);
        foreach (var boarded in new[] { 80, 106, 107, 112 })
        {
            Assert.Equal(CabinAction.None, core.Evaluate(Boarding(boarded), options, Roll)); // one call per flight
        }

        Assert.Equal(1, rolls);
    }

    [Theory]
    [InlineData(55, false)]
    [InlineData(56, true)]   // 50 %
    [InlineData(106, true)]  // 94.6 %
    [InlineData(107, false)] // 95.5 %: as good as boarded
    [InlineData(112, false)]
    public void BoardingDelayWindow_Is50To95PercentOfTheTarget(int boarded, bool inside)
        => Assert.Equal(inside, CabinCrewCore.InBoardingDelayWindow(Boarding(boarded)));

    [Fact]
    public void BoardingDelayWindow_NeedsBoardingAPlanAndAnOpenDay()
    {
        Assert.True(CabinCrewCore.InBoardingDelayWindow(Boarding(60)));
        Assert.False(CabinCrewCore.InBoardingDelayWindow(Boarding(60, active: false)));       // deboarding, or nothing
        Assert.False(CabinCrewCore.InBoardingDelayWindow(Boarding(60, ofp: false)));          // 02:04:40Z: no OFP yet
        Assert.False(CabinCrewCore.InBoardingDelayWindow(Boarding(60, afterDuty: true)));     // 06:25:39Z: after day.ended
        Assert.False(CabinCrewCore.InBoardingDelayWindow(Boarding(60, phase: FlightPhase.Shutdown)));
        Assert.False(CabinCrewCore.InBoardingDelayWindow(Boarding(60) with { PaxTarget = 0 })); // no figure to compare with
    }

    [Fact]
    public void BoardingDelay_OffByDefault()
    {
        var core = new CabinCrewCore();

        Assert.Equal(CabinAction.None, core.Evaluate(Boarding(60), new CabinOptions(), () => 0.0));
    }

    // ---- Purser cruise query (2026-10-09) ----

    private static CabinTickSample Cruise(int seconds, bool paused = false)
        => Sample(FlightPhase.Cruise, altFt: 37000) with { NowUtc = T0.AddSeconds(seconds), VoicePaused = paused };

    [Fact]
    public void CruiseQuery_OffByDefault()
    {
        var core = new CabinCrewCore();

        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(0), new CabinOptions(), () => 0.5));
        Assert.Null(core.CruiseQueryDueAtUtc);
    }

    [Fact]
    public void CruiseQuery_ArmsOnTheFirstCruiseTick_FiresOnceWhenDue()
    {
        // 10 min × (0.7 + 0.6 × 0.5) = 10 min exactly with a mid roll.
        var core = new CabinCrewCore();
        var options = new CabinOptions { CruiseQuery = true, CruiseQueryDelayMinutes = 10 };

        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(0), options, () => 0.5));
        Assert.Equal(600, core.CruiseQueryDelaySeconds);
        Assert.Equal(T0.AddSeconds(600), core.CruiseQueryDueAtUtc);

        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(599), options, NeverRoll));
        Assert.Equal(CabinAction.CruiseQuery, core.Evaluate(Cruise(600), options, NeverRoll));
        Assert.Null(core.CruiseQueryDueAtUtc);

        // Once per flight.
        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(1200), options, NeverRoll));
    }

    [Theory]
    [InlineData(10, 0.0, 420)]   // -30 %
    [InlineData(10, 1.0, 780)]   // +30 %
    [InlineData(0, 1.0, 0)]      // call at once
    [InlineData(-5, 0.5, 0)]     // misconfigured negative reads as 0
    public void CruiseQueryDelay_IsTheMinutesPlusMinusThirtyPercent(int minutes, double roll, int expected)
        => Assert.Equal(expected, CabinCrewCore.CruiseQueryDelay(new CabinOptions { CruiseQueryDelayMinutes = minutes }, roll));

    [Fact]
    public void CruiseQuery_IsNotHeldByTheVoicePauseLatch()
    {
        // Owner report 2026-10-25: the purser never called while the mic pill read PAUSED.
        var core = new CabinCrewCore();
        var options = new CabinOptions { CruiseQuery = true, CruiseQueryDelayMinutes = 10 };
        core.Evaluate(Cruise(0), options, () => 0.5);

        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(599, paused: true), options, NeverRoll));
        Assert.Equal(CabinAction.CruiseQuery, core.Evaluate(Cruise(600, paused: true), options, NeverRoll));
        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(901), options, NeverRoll));
    }

    [Fact]
    public void CruiseQuery_OnlyInTheCruise_AStepClimbHoldsIt_ADescentSkipsIt()
    {
        var core = new CabinCrewCore();
        var options = new CabinOptions { CruiseQuery = true, CruiseQueryDelayMinutes = 10 };
        core.Evaluate(Cruise(0), options, () => 0.5);

        // Step climb across the due moment: the timer keeps running, the call waits for cruise.
        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(600) with { Phase = FlightPhase.Climb }, options, NeverRoll));
        Assert.Equal(CabinAction.CruiseQuery, core.Evaluate(Cruise(700), options, NeverRoll));

        // A new flight: descent before the due moment means no call at all.
        core.OnPhaseChanged(FlightPhase.Shutdown, FlightPhase.ColdAndDark);
        core.Evaluate(Cruise(0), options, () => 0.5);
        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(900) with { Phase = FlightPhase.Descent, AltitudeFt = 20000 }, options, NeverRoll));
    }

    [Fact]
    public void CruiseQuery_ReopenRetriesAMinuteLater_RearmClearsIt()
    {
        var core = new CabinCrewCore();
        var options = new CabinOptions { CruiseQuery = true, CruiseQueryDelayMinutes = 0 };

        Assert.Equal(CabinAction.CruiseQuery, core.Evaluate(Cruise(0), options, NeverRoll));

        // The shell found the mic busy: the latch comes back, due in 60 s.
        core.ReopenCruiseQuery(T0.AddSeconds(5));
        Assert.Equal(T0.AddSeconds(65), core.CruiseQueryDueAtUtc);
        Assert.Equal(CabinAction.None, core.Evaluate(Cruise(30), options, NeverRoll));
        Assert.Equal(CabinAction.CruiseQuery, core.Evaluate(Cruise(65), options, NeverRoll));

        // Turnaround Preflight re-arms for the next leg, like the other reports.
        core.OnPhaseChanged(FlightPhase.TaxiIn, FlightPhase.Preflight);
        Assert.Equal(0, core.CruiseQueryDelaySeconds);
        Assert.Equal(CabinAction.CruiseQuery, core.Evaluate(Cruise(3600), options, NeverRoll));
    }
}

/// <summary>The reply classifier behind the purser's cruise query: keyword-based, whole
/// words, nothing parsed into the aircraft.</summary>
public sealed class CabinCruiseQueryCoreTests
{
    [Theory]
    [InlineData(null, CruiseReplyKind.Silence)]
    [InlineData("   ", CruiseReplyKind.Silence)]
    [InlineData("about forty minutes", CruiseReplyKind.Eta)]
    [InlineData("we're on time", CruiseReplyKind.Eta)]
    [InlineData("running about ten minutes late", CruiseReplyKind.Eta)]
    [InlineData("landing at fourteen twenty zulu", CruiseReplyKind.Eta)]
    [InlineData("should be smooth all the way", CruiseReplyKind.Ride)]
    [InlineData("expect some light chop over the alps", CruiseReplyKind.Ride)]
    [InlineData("it'll be bumpy for a while", CruiseReplyKind.Ride)]
    [InlineData("on time and smooth", CruiseReplyKind.Both)]
    [InlineData("nothing to report", CruiseReplyKind.Generic)]
    [InlineData("we're through the worst of it", CruiseReplyKind.Generic)]   // "through" holds "rough"
    [InlineData("take pride in the service", CruiseReplyKind.Generic)]      // "pride" holds "ride"
    public void Classify_ReadsTimeAndRideWords(string? heard, CruiseReplyKind expected)
        => Assert.Equal(expected, CabinCruiseQueryCore.Classify(heard));

    [Fact]
    public void Acknowledgement_ComesFromTheWordingOptions()
    {
        var options = new CabinOptions
        {
            CruiseQueryEtaAckText = "ETA",
            CruiseQueryRideAckText = "RIDE",
            CruiseQueryGenericAckText = "GENERIC",
            CruiseQueryNoReplyText = "SILENCE",
        };

        Assert.Equal("ETA", CabinCruiseQueryCore.Acknowledgement(CruiseReplyKind.Eta, options));
        Assert.Equal("ETA", CabinCruiseQueryCore.Acknowledgement(CruiseReplyKind.Both, options));
        Assert.Equal("RIDE", CabinCruiseQueryCore.Acknowledgement(CruiseReplyKind.Ride, options));
        Assert.Equal("GENERIC", CabinCruiseQueryCore.Acknowledgement(CruiseReplyKind.Generic, options));
        Assert.Equal("SILENCE", CabinCruiseQueryCore.Acknowledgement(CruiseReplyKind.Silence, options));
    }

    [Fact]
    public void OfflineGrammar_EveryPhraseClassifiesAsItReads()
    {
        // The closed grammar must never hand the classifier a phrase it reads as silence.
        foreach (var phrase in CabinCruiseQueryCore.OfflineGrammar)
        {
            Assert.NotEqual(CruiseReplyKind.Silence, CabinCruiseQueryCore.Classify(phrase));
        }

        Assert.Equal(CruiseReplyKind.Eta, CabinCruiseQueryCore.Classify("on time"));
        Assert.Equal(CruiseReplyKind.Ride, CabinCruiseQueryCore.Classify("light chop"));
    }
}

public sealed class CompanyChannelTests
{
    // ---- the cruise message names the gate that is known (2026-12-19) ----

    [Theory]
    [InlineData("24")]
    [InlineData("TERMINAL 1 GATE 24")]
    [InlineData("gate 24")]
    public void BuildCruiseMessage_WithAConfirmedGate_NamesIt_20261215(string gate)
    {
        // 2026-12-15 01:41:03Z arrival-gate-confirmed gate "24"; 01:41:10Z the message said
        // "Gate will be advised on arrival."
        Assert.Equal(
            "Company. No significant updates for the arrival into Arlanda. Your arrival gate is 24.",
            CompanyChannelService.BuildCruiseMessage("Arlanda", gate));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void BuildCruiseMessage_WithNoGate_SaysItWillBeAdvised(string? gate)
        => Assert.Equal(
            "Company. No significant updates for the arrival into Arlanda. Gate will be advised on arrival.",
            CompanyChannelService.BuildCruiseMessage("Arlanda", gate));

    [Fact]
    public void BuildCruiseMessage_KeepsTheGateLetter_AndWorksWithNoDestination()
        => Assert.Equal(
            "Company. No significant updates for the arrival. Your arrival gate is F38.",
            CompanyChannelService.BuildCruiseMessage(null, "TERMINAL 5 GATE F38"));

    [Fact]
    public void BuildLoadsheet_FormatsTonnesAndCg()
    {
        var text = CompanyChannelService.BuildLoadsheet(
            zfwKg: 62_340, towKg: 71_260, fobKg: 8_920, cgPercent: 28.34, pax: 174);

        Assert.Equal(
            "Loadsheet. Zero fuel weight 62.3 tonnes. Take-off weight 71.3 tonnes. " +
            "Fuel on board 8.9 tonnes. Passengers, 174. Center of gravity 28.3 percent.",
            text);
    }

    [Fact]
    public void BuildLoadsheet_InvariantUnderEuropeanCulture()
    {
        var original = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var text = CompanyChannelService.BuildLoadsheet(62_340, 0, 0, 0, 0);
            Assert.Contains("62.3", text, StringComparison.Ordinal);
            Assert.DoesNotContain("62,3", text, StringComparison.Ordinal);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public void BuildLoadsheet_OmitsUnpopulatedFigures()
        => Assert.Equal("Loadsheet.", CompanyChannelService.BuildLoadsheet(0, 0, 0, 0, 0));
}

public sealed class ChimeSynthTests
{
    [Theory]
    [InlineData("cabin")]
    [InlineData("company")]
    [InlineData("acars")]
    [InlineData("  Cabin ")]   // trimmed + case-insensitive
    public void KnownIds_ProduceValidWav(string id)
    {
        var wav = ChimeSynth.Build(id);

        Assert.NotNull(wav);
        Assert.True(wav!.Length > 44);
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal("WAVE"u8.ToArray(), wav[8..12]);
        // RIFF size field must match the actual payload.
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gong")]
    public void UnknownIds_AreNull(string? id)
        => Assert.Null(ChimeSynth.Build(id));

    [Fact]
    public void CabinAndCompany_AreDistinctChimes()
    {
        var cabin = ChimeSynth.Build("cabin")!;
        var company = ChimeSynth.Build("company")!;

        Assert.NotEqual(cabin.Length, company.Length); // 475 ms ding-dong vs 240 ms double-beep
    }
}
