using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Monitoring;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

public sealed class FlowMonitorTests : IDisposable
{
    private readonly SopOptions _sop = new();
    private readonly SpeechOptions _speech = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly FakeFlightSource _source = new();
    private readonly FlowMonitor _monitor;
    private long _now = 1_000_000;

    public FlowMonitorTests()
    {
        // These tests are about the other rules of the advisory: no raise or resolve time
        // (rc.19 added both; FlowIcingRulesTests covers them with the defaults).
        _sop.Weather.IcingRaiseSeconds = 0;
        _sop.Weather.IcingResolveSeconds = 0;
        _monitor = new FlowMonitor(
            SpeechTestSupport.SopMonitor(_sop),
            SpeechTestSupport.SpeechMonitor(_speech),
            _arbiter,
            _source,
            _phase,
            SpeechTestSupport.TempEventLog(),
            NullLogger<FlowMonitor>.Instance);
    }

    public void Dispose() => _monitor.Dispose();

    private void Tick(FlightDataSnapshot s, long advanceMs = 1000)
    {
        _now += advanceMs;
        _source.Snapshot = s; // validity predicates re-sample from here
        _monitor.ProcessSample(s, _now);
    }

    private static FlightDataSnapshot ClimbOut(double aglFt, bool gearDown = false, int flapHandle = 0)
        => new()
        {
            IsValid = true,
            OnGround = false,
            AltitudeAglFt = aglFt,
            AltitudeFt = aglFt + 500,
            GearDown = gearDown,
            FlapHandle = flapHandle,
        };

    [Fact]
    public void GearStillDown_EdgeTriggered_ResolvesAndRespectsRateLimit()
    {
        _phase.SetPhase(FlightPhase.Climb);

        Tick(ClimbOut(1500, gearDown: true));
        var request = Assert.Single(_arbiter.Requests);
        Assert.Equal("gear still down", request.Text);
        Assert.Equal(SpeechPriority.High, request.Priority);

        // true→true is silent.
        Tick(ClimbOut(1600, gearDown: true));
        Assert.Single(_arbiter.Requests);

        // Resolve, then re-trigger inside the 60 s rate limit: active again but not spoken.
        Tick(ClimbOut(1700, gearDown: false));
        Tick(ClimbOut(1800, gearDown: true));
        Assert.Single(_arbiter.Requests);

        // Resolve and re-trigger after the window: speaks again.
        Tick(ClimbOut(1900, gearDown: false));
        Tick(ClimbOut(2000, gearDown: true), advanceMs: 61_000);
        Assert.Equal(2, _arbiter.Requests.Count(r => r.Tag == "gearStillDown"));
    }

    [Fact]
    public void FlapsNotRetracted_FiresAboveCleanAltitude()
    {
        _phase.SetPhase(FlightPhase.Climb);
        Tick(ClimbOut(2500, flapHandle: 1)); // below 3000 — quiet
        Tick(ClimbOut(3200, flapHandle: 1));

        Assert.Single(_arbiter.Requests, r => r.Tag == "flapsNotRetracted");
    }

    [Fact]
    public void LandingLights_OnAboveCeiling_Fires_OffBelowCeilingDisabledByDefault()
    {
        _phase.SetPhase(FlightPhase.Climb);
        Tick(ClimbOut(9000) with { AltitudeFt = 11_000, AnyLandingLightOn = true });
        var request = Assert.Single(_arbiter.Requests);
        Assert.Equal("landingLightsOn", request.Tag);
        Assert.Equal(SpeechPriority.Low, request.Priority);

        _arbiter.Requests.Clear();
        _phase.SetPhase(FlightPhase.Descent);
        Tick(ClimbOut(5000) with { AltitudeFt = 8000, AnyLandingLightOn = false });
        Assert.Empty(_arbiter.Requests); // landingLightsBelowCeiling ships disabled
    }

    [Fact]
    public void ParkingBrakeWithThrust_NoPhaseGate()
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        Tick(new FlightDataSnapshot
        {
            IsValid = true, OnGround = true, ParkBrakeSet = true, AverageN1Percent = 60,
        });

        Assert.Single(_arbiter.Requests, r => r.Tag == "parkingBrakeWithThrust");
    }

    [Fact]
    public void Beacon_DisabledByDefault_FiresWhenOptedIn()
    {
        var snapshot = new FlightDataSnapshot
        {
            IsValid = true, OnGround = true, BeaconOn = false, AnyEngineRunningRaw = true,
        };
        _phase.SetPhase(FlightPhase.TaxiOut);

        Tick(snapshot);
        Assert.Empty(_arbiter.Requests);

        _sop.FlowMonitor.BeaconOffEngineRunning.Enabled = true;
        Tick(snapshot);
        Assert.Single(_arbiter.Requests, r => r.Tag == "beaconOffEngineRunning");
    }

    [Fact]
    public void Icing_RequiresMoistureAndColdTat_AntiIceOnSilences()
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        var icing = new FlightDataSnapshot
        {
            IsValid = true, OnGround = true, TatC = 5, InCloud = true,
        };

        Tick(icing);
        Assert.Single(_arbiter.Requests, r => r.Tag == "icingConditions");

        // Anti-ice on resolves it; turning it off again within the rate limit stays quiet.
        Tick(icing with { EngineAntiIce1On = true });
        Tick(icing);
        Assert.Single(_arbiter.Requests, r => r.Tag == "icingConditions");
    }

    // ---- EFHK 2026-12-11 (rc.15): the icing advisory once more before takeoff ----

    private static readonly FlightDataSnapshot Snow = new()
    {
        IsValid = true, OnGround = true, TatC = -1, VisibilityM = 1200,
    };

    private SpeechRequest? Reminder => _arbiter.Requests.SingleOrDefault(r => r.Tag == "icingBeforeTakeoff");

    [Theory]
    [InlineData("atc")]
    [InlineData("lineup-checklist")]
    public void IcingStillOpen_AtTheLineUp_IsRaisedOnceMore_AndOnlyOnce(string trigger)
    {
        // 02:58:32Z the advisory at the taxi start; 03:04:49Z the takeoff clearance, anti-ice off.
        _sop.Weather.IcingBeforeTakeoff = true;
        _phase.SetPhase(FlightPhase.TaxiOut);
        Tick(Snow);
        Assert.Single(_arbiter.Requests, r => r.Tag == "icingConditions");

        Assert.True(_monitor.RaiseIcingBeforeTakeoff(trigger));

        Assert.Equal("Icing conditions, engine anti-ice is off.", Reminder?.Text);
        Assert.Equal(SpeechPriority.High, Reminder?.Priority);
        Assert.True(Reminder!.IsStillValid!());

        // "Line up and wait", then "cleared for takeoff", then the line-up checklist: one reminder.
        Assert.False(_monitor.RaiseIcingBeforeTakeoff("atc"));
        _monitor.ChecklistStarted("Lineup");
        Assert.Single(_arbiter.Requests, r => r.Tag == "icingBeforeTakeoff");
    }

    [Fact]
    public void IcingReminder_IsOffByDefault()
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        Tick(Snow);

        Assert.False(_monitor.RaiseIcingBeforeTakeoff("atc"));
        _monitor.ChecklistStarted("Lineup");

        Assert.Null(Reminder);
        Assert.Null(_monitor.CautionFor("anti-ice"));
    }

    [Fact]
    public void IcingReminder_NotWithAntiIceOn_NotAfterTheCaptainDeclined_NotOutsideTheTaxiOut()
    {
        _sop.Weather.IcingBeforeTakeoff = true;
        _phase.SetPhase(FlightPhase.TaxiOut);

        // Never raised: no advisory is open.
        Assert.False(_monitor.RaiseIcingBeforeTakeoff("atc"));

        // Open, then anti-ice on: resolved.
        Tick(Snow);
        Tick(Snow with { EngineAntiIce1On = true, EngineAntiIce2On = true });
        Assert.False(_monitor.RaiseIcingBeforeTakeoff("atc"));

        // Open again (past the rate limit), and the captain declines it.
        Tick(Snow, advanceMs: 120_000);
        Assert.True(_monitor.TryAcknowledge("no anti-ice"));
        Assert.False(_monitor.RaiseIcingBeforeTakeoff("atc"));
        Assert.Null(Reminder);
    }

    [Fact]
    public void IcingReminder_IsArmedAgain_ForTheNextDeparture()
    {
        _sop.Weather.IcingBeforeTakeoff = true;
        _phase.SetPhase(FlightPhase.TaxiOut);
        Tick(Snow);
        Assert.True(_monitor.RaiseIcingBeforeTakeoff("atc"));

        // Anti-ice on for the flight; the next taxi out is in icing again.
        Tick(Snow with { EngineAntiIce1On = true });
        Tick(Snow, advanceMs: 120_000);

        Assert.True(_monitor.RaiseIcingBeforeTakeoff("atc"));
        Assert.Equal(2, _arbiter.Requests.Count(r => r.Tag == "icingBeforeTakeoff"));
    }

    [Fact]
    public void ADeclineAfterTheReminder_AnswersTheIcingAdvisory()
    {
        _sop.Weather.IcingBeforeTakeoff = true;
        _phase.SetPhase(FlightPhase.TaxiOut);
        Tick(Snow);
        _monitor.RaiseIcingBeforeTakeoff("atc");

        Assert.Equal("icingConditions", _monitor.PendingAdvisory);
        Assert.True(_monitor.TryAcknowledge("negative"));
    }

    [Theory]
    [InlineData("anti-ice", true, false, "Engine anti-ice is off.")]  // After Start, before the taxi: the advisory has not begun
    [InlineData("anti-ice", true, true, null)]                        // an engine switch is on
    [InlineData("anti-ice", false, false, null)]                      // the option is off
    [InlineData("flaps", true, false, null)]
    [InlineData(null, true, false, null)]
    public void TheAntiIceChecklistLine_InIcingWithBothSwitchesOff_GetsTheNote(string? system, bool option, bool antiIceOn, string? expected)
    {
        _sop.Weather.IcingBeforeTakeoff = option;
        _phase.SetPhase(FlightPhase.PushbackAndStart);
        _source.Snapshot = Snow with { EngineAntiIce2On = antiIceOn };

        Assert.Equal(expected, _monitor.CautionFor(system));
    }

    [Fact]
    public void TheAntiIceChecklistLine_OutOfIcing_GetsNoNote()
    {
        _sop.Weather.IcingBeforeTakeoff = true;
        _source.Snapshot = Snow with { TatC = 14, VisibilityM = 9999 };

        Assert.Null(_monitor.CautionFor("anti-ice"));
    }

    [Theory]
    [InlineData("Finnair-one-eight-niner-seven, Runway 22R, Winds 240 at 8, cleared for takeoff.", true)]
    [InlineData("Finnair-one-eight-niner-seven, line up and wait runway 22R.", true)]
    [InlineData("Finnair-one-eight-niner-seven, behind the landing Airbus, line-up runway 04R behind.", true)]
    [InlineData("Finnair-one-eight-niner-seven, cleared takeoff runway 22R.", true)]
    [InlineData("Finnair-one-eight-niner-seven, hold short of runway 22R, expect line up after the landing traffic.", false)]
    [InlineData("Finnair-one-eight-niner-seven, cancel takeoff clearance, hold position.", false)]
    [InlineData("Finnair-one-eight-niner-seven, taxi to holding point runway 22R via Zulu.", false)]
    [InlineData("Finnair-one-eight-niner-seven, cleared to Thessaloniki via the VALOX 2M departure.", false)]
    [InlineData("", false)]
    public void LineUpAndTakeoffClearance_AreReadFromTheAtcLine(string atc, bool expected)
        => Assert.Equal(expected, ProsimCompanion.Speech.SayIntentions.TakeoffClearanceLine.IsLineUpOrTakeoff(atc));

    [Fact]
    public void Icing_NoVisibleMoisture_Silent()
    {
        _phase.SetPhase(FlightPhase.TaxiOut);
        Tick(new FlightDataSnapshot
        {
            IsValid = true, OnGround = true, TatC = 5, InCloud = false, VisibilityM = 9999,
        });

        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void AntiIceLeftOn_RequiresDwell_InterruptionRestartsClock()
    {
        _phase.SetPhase(FlightPhase.Cruise);
        var warm = new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, WingAntiIceOn = true, TatC = 20, AltitudeFt = 10_000,
        };

        Tick(warm);                    // starts the dwell clock — never fires first observation
        Tick(warm, advanceMs: 60_000); // 60 s — still short of 120 s
        Assert.DoesNotContain("antiIceLeftOn", _arbiter.Tags);

        Tick(warm, advanceMs: 61_000); // 121 s sustained
        Assert.Single(_arbiter.Requests, r => r.Tag == "antiIceLeftOn");

        // A cold interruption resets the clock entirely.
        _arbiter.Requests.Clear();
        Tick(warm with { TatC = 10 });   // raw condition false → dwell removed, advisory resolves
        Tick(warm);                      // dwell restarts (first observation, records only)
        Tick(warm, advanceMs: 61_000);   // 61 s sustained — still short of 120 s
        Assert.Empty(_arbiter.Requests);

        Tick(warm, advanceMs: 61_000);   // 122 s sustained, rate-limit window long elapsed
        Assert.Single(_arbiter.Requests, r => r.Tag == "antiIceLeftOn");
    }

    [Fact]
    public void IsaDeviation_OncePerFlight_StepClimbAndDescentStayQuiet_GroundRearms()
    {
        _phase.SetPhase(FlightPhase.Cruise);
        // ISA at 35,000 ft = 15 − 1.98×35 = −54.3 °C; OAT −40 → deviation +14.3 → "plus 14".
        var cruise = new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 35_000, OatC = -40,
        };

        Tick(cruise);
        var isa = Assert.Single(_arbiter.Requests);
        Assert.Equal(
            "ISA plus 14 today — expect reduced step-climb performance and a lower optimum level.",
            isa.Text);
        Assert.Equal(SpeechPriority.Low, isa.Priority);

        Tick(cruise); // latched
        Assert.Single(_arbiter.Requests);

        // A step climb stays inside the flight (issue #73) — no repeat, unlike the
        // predecessor's once-per-cruise reset.
        _phase.SetPhase(FlightPhase.Climb);
        Tick(cruise with { AltitudeFt = 36_000 });
        _phase.SetPhase(FlightPhase.Cruise);
        Tick(cruise with { AltitudeFt = 37_000, OatC = -45 });
        Assert.Single(_arbiter.Requests);

        // A descent does not re-arm the note (2026-12-10: it did, and a level-off in the
        // descent announced again).
        _phase.SetPhase(FlightPhase.Descent);
        Tick(cruise with { AltitudeFt = 20_000 });
        _phase.SetPhase(FlightPhase.Cruise);
        Tick(cruise);
        Assert.Single(_arbiter.Requests);

        // The ground does: the next flight's cruise announces again.
        _phase.SetPhase(FlightPhase.TaxiIn);
        Tick(cruise with { OnGround = true, AltitudeFt = 100, OatC = 10 });
        _phase.SetPhase(FlightPhase.Cruise);
        Tick(cruise);
        Assert.Equal(2, _arbiter.Requests.Count);
    }

    // EGLL→EFHK on rc.13, 2026-12-10: the note came three times in one flight (top of climb,
    // after a false Descent in turbulence, after a level-off at FL280 in the descent).
    [Fact]
    public void IsaDeviation_OneFlightWithTwoDescents_AnnouncesOnce_TheNextFlightAgain()
    {
        // ISA at 37,000 ft = −56.5 °C; OAT −66.5 → deviation −10.
        var level = new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 37_000, OatC = -66.5,
        };

        foreach (var phase in new[]
        {
            FlightPhase.Climb, FlightPhase.Cruise, FlightPhase.Descent,
            FlightPhase.Cruise, FlightPhase.Descent, FlightPhase.Approach,
        })
        {
            _phase.SetPhase(phase);
            Tick(level);
            Tick(level with { OatC = -69.5 }); // minus 13 now: still the same flight
        }

        var only = Assert.Single(_arbiter.Requests);
        Assert.Equal("ISA minus 10 today — colder than standard.", only.Text);

        foreach (var phase in new[] { FlightPhase.LandingRollout, FlightPhase.TaxiIn, FlightPhase.Shutdown, FlightPhase.Preflight })
        {
            _phase.SetPhase(phase);
            Tick(level with { OnGround = true, AltitudeFt = 180, OatC = 2 });
        }

        Assert.Single(_arbiter.Requests);

        _phase.SetPhase(FlightPhase.Cruise);
        Tick(level with { OatC = -69.5 });
        Assert.Equal(2, _arbiter.Requests.Count);
        Assert.Equal("ISA minus 13 today — colder than standard.", _arbiter.Requests[1].Text);
    }

    [Fact]
    public void IsaDeviation_UnknownPhase_DoesNotRearm()
    {
        var level = new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 37_000, OatC = -66.5,
        };

        _phase.SetPhase(FlightPhase.Cruise);
        Tick(level);
        _phase.SetPhase(FlightPhase.Unknown);
        Tick(level);
        _phase.SetPhase(FlightPhase.Cruise);
        Tick(level);

        Assert.Single(_arbiter.Requests);
    }

    [Fact]
    public void IsaDeviation_HighClimb_AnnouncesClimbWording_AndLatchesForCruise()
    {
        _phase.SetPhase(FlightPhase.Climb);
        // ISA at 20,000 ft = 15 − 39.6 = −24.6; OAT −10 → deviation +14.6 → "plus 15".
        var climb = new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 20_000, OatC = -10,
        };

        Tick(climb);
        var isa = Assert.Single(_arbiter.Requests);
        Assert.Equal("ISA plus 15 — expect reduced climb performance.", isa.Text);

        // Reaching cruise later must NOT repeat the note — one per episode.
        _phase.SetPhase(FlightPhase.Cruise);
        Tick(climb with { AltitudeFt = 35_000, OatC = -40 });
        Assert.Single(_arbiter.Requests);
    }

    [Fact]
    public void IsaDeviation_LowClimb_StaysQuiet_UntilAboveFl150()
    {
        _phase.SetPhase(FlightPhase.Climb);
        // ISA at 10,000 ft = 15 − 19.8 = −4.8; OAT +10 → deviation +14.8 — over threshold,
        // but below the FL150 floor (low-level thermal noise, not the airmass).
        Tick(new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 10_000, OatC = 10,
        });

        Assert.Empty(_arbiter.Requests);
    }

    [Theory]
    [InlineData(14, FlightPhase.Climb, "ISA plus 14 — expect reduced climb performance.")]
    [InlineData(14, FlightPhase.Cruise,
        "ISA plus 14 today — expect reduced step-climb performance and a lower optimum level.")]
    [InlineData(-12, FlightPhase.Climb, "ISA minus 12 today — colder than standard.")]
    [InlineData(-12, FlightPhase.Cruise, "ISA minus 12 today — colder than standard.")]
    [InlineData(-13, FlightPhase.Cruise, "ISA minus 13 today — colder than standard.")]
    public void IsaAdvisoryText_PhaseAndSignAware(int deviation, FlightPhase phase, string expected)
        => Assert.Equal(expected, FlowMonitor.IsaAdvisoryText(deviation, phase));

    [Fact]
    public void IsaDeviation_Cold_SaysColderThanStandard_WithoutIcing()
    {
        _phase.SetPhase(FlightPhase.Cruise);
        // ISA at 30,000 ft = 15 − 59.4 = −44.4; OAT −56 → deviation −11.6 → "minus 12".
        Tick(new FlightDataSnapshot
        {
            IsValid = true, OnGround = false, AltitudeFt = 30_000, OatC = -56,
        });

        var isa = Assert.Single(_arbiter.Requests);
        Assert.Equal("ISA minus 12 today — colder than standard.", isa.Text);
        Assert.DoesNotContain("icing", isa.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InvalidSample_Ignored()
    {
        _phase.SetPhase(FlightPhase.Climb);
        Tick(new FlightDataSnapshot { IsValid = false, GearDown = true, AltitudeAglFt = 2000 });

        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void BlankText_NeverFires()
    {
        _sop.FlowMonitor.GearStillDown.Text = "";
        _phase.SetPhase(FlightPhase.Climb);
        Tick(ClimbOut(1500, gearDown: true));

        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void AdvisoryValidity_ResamplesLiveCondition()
    {
        _phase.SetPhase(FlightPhase.Climb);
        Tick(ClimbOut(1500, gearDown: true));
        var request = Assert.Single(_arbiter.Requests);

        Assert.True(request.IsStillValid!());          // condition still true live
        _source.Snapshot = ClimbOut(1600, gearDown: false);
        Assert.False(request.IsStillValid!());         // gear raised → advisory stale
    }
}
