using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Tests.Skalarki;
using ProsimCompanion.Speech.Monitoring;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The captain's answer to a flow advisory (EGLL→EFHK on rc.13, 2026-12-10: 03:23:51Z
/// "icing conditions", 03:24:00Z "No anti-ice." → "Repeat please."; 03:24:17Z resolved,
/// 03:24:18Z the advisory again, 03:24:20Z resolved).
/// </summary>
public sealed class FlowAdvisoryDeclineTests : IDisposable
{
    private readonly SopOptions _sop = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly FakeFlightSource _source = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 10, 3, 23, 51, TimeSpan.Zero));
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly FlowMonitor _monitor;
    private long _now = 1_000_000;

    private static readonly FlightDataSnapshot Icing = new()
    {
        IsValid = true, OnGround = false, TatC = 5, InCloud = true,
    };

    public FlowAdvisoryDeclineTests()
    {
        // These tests are about the other rules of the advisory: no raise or resolve time
        // (rc.19 added both; FlowIcingRulesTests covers them with the defaults).
        _sop.Weather.IcingRaiseSeconds = 0;
        _sop.Weather.IcingResolveSeconds = 0;
        _sop.FlowMonitor.RateLimitSeconds = 0; // the rate limit must not be what keeps it quiet
        _monitor = new FlowMonitor(
            SpeechTestSupport.SopMonitor(_sop),
            SpeechTestSupport.SpeechMonitor(new SpeechOptions()),
            _arbiter,
            _source,
            _phase,
            _eventLog,
            NullLogger<FlowMonitor>.Instance,
            time: _clock);
        _phase.SetPhase(FlightPhase.Descent);
    }

    public void Dispose() => _monitor.Dispose();

    private void Tick(FlightDataSnapshot s, long advanceMs = 1000)
    {
        _now += advanceMs;
        _clock.Advance(TimeSpan.FromMilliseconds(advanceMs));
        _source.Snapshot = s;
        _monitor.ProcessSample(s, _now);
    }

    private int IcingAdvisories => _arbiter.Requests.Count(r => r.Tag == "icingConditions");

    private List<JsonElement>? _events;

    private async Task<List<JsonElement>> Events(string type)
    {
        if (_events is null)
        {
            await _eventLog.DisposeAsync();
            _events = [.. File.ReadAllLines(_eventLog.Path).Select(l => JsonDocument.Parse(l).RootElement)];
        }

        return [.. _events
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload"))];
    }

    [Theory]
    [InlineData("no anti ice", true)]
    [InlineData("negative", true)]
    [InlineData("not required", true)]
    [InlineData("disregard", true)]
    [InlineData("copied", true)]
    [InlineData("noted", true)]
    [InlineData("no", true)]
    [InlineData("negative on the anti ice", true)]
    [InlineData("no i think we should wait for the other aircraft first", false)]
    [InlineData("nose light on", false)]
    [InlineData("engine anti ice on", false)]
    [InlineData("", false)]
    public void IsDecline_ShortRefusalsAndAcknowledgements(string normalized, bool expected)
        => Assert.Equal(expected, AdvisoryDecline.IsDecline(normalized, "icingConditions"));

    // Found in review, 2026-12-11: any short utterance that started with "no" was a decline.
    [Theory]
    [InlineData("icingConditions", "no anti ice", true)]
    [InlineData("icingConditions", "no engine anti ice", true)]
    [InlineData("icingConditions", "no anti ice today thanks", true)]
    [InlineData("icingConditions", "not required thanks", true)]
    [InlineData("icingConditions", "no thanks", true)]
    [InlineData("icingConditions", "negative", true)]
    [InlineData("antiIceLeftOn", "no wing anti ice", true)]
    [InlineData("landingLightsOn", "no landing lights", true)]
    [InlineData("gearStillDown", "negative on the gear", true)]
    [InlineData("isaDeviation", "negative", true)]
    [InlineData("icingConditions", "negative gear down", false)]
    [InlineData("icingConditions", "no go around", false)]
    [InlineData("icingConditions", "negative flaps three", false)]
    [InlineData("icingConditions", "no landing lights off", false)]
    [InlineData("icingConditions", "no anti ice on", false)]
    [InlineData("landingLightsOn", "no landing lights off", false)]
    [InlineData("landingLightsOn", "no anti ice", false)]          // another advisory's subject
    [InlineData("isaDeviation", "no anti ice", false)]
    [InlineData(null, "no anti ice", false)]
    public void IsDecline_OnlyAPlainRefusal_OrOneWithTheAdvisorysOwnSubject(string? advisory, string normalized, bool expected)
        => Assert.Equal(expected, AdvisoryDecline.IsDecline(normalized, advisory));

    [Fact]
    public void PendingAdvisory_IsTheOneInsideTheWindow()
    {
        Assert.Null(_monitor.PendingAdvisory);

        Tick(Icing);
        Assert.Equal("icingConditions", _monitor.PendingAdvisory);

        _clock.Advance(AdvisoryDecline.AnswerWindow + TimeSpan.FromSeconds(1));
        Assert.Null(_monitor.PendingAdvisory);
    }

    [Fact]
    public void EveryAdvisoryId_HasItsSubjectWords()
    {
        string[] ids =
        [
            "landingLightsOn", "landingLightsOff", "flapsNotRetracted", "gearStillDown", "parkingBrakeWithThrust",
            "seatbeltSignsOff", "beaconOffEngineRunning", "spoilersNotArmed", "transponderNotSet",
            "icingConditions", "antiIceLeftOn",
        ];
        Assert.All(ids, id => Assert.NotEmpty(FlowMonitor.DeclineSubjects(id)));
        Assert.Empty(FlowMonitor.DeclineSubjects("isaDeviation"));
        Assert.Empty(FlowMonitor.DeclineSubjects("no such advisory"));
    }

    [Fact]
    public async Task DeclineInsideTheWindow_IsAcknowledged_AndAFlickerDoesNotFireAgain()
    {
        Tick(Icing);
        Assert.Equal(1, IcingAdvisories);

        _clock.Advance(TimeSpan.FromSeconds(9));
        Assert.True(_monitor.TryAcknowledge("No anti-ice."));
        Assert.Equal("Copied.", _arbiter.Requests[^1].Text);
        Assert.Equal("flow.acknowledged", _arbiter.Requests[^1].Tag);

        // One answer per advisory.
        Assert.False(_monitor.TryAcknowledge("Negative."));

        // The 03:24:17–03:24:20Z flicker: clear for a moment, back within 3 s, clear again.
        Tick(Icing with { TatC = 15 });
        Tick(Icing, advanceMs: 2000);
        Tick(Icing with { TatC = 15 });
        Tick(Icing);
        Assert.Equal(1, IcingAdvisories);

        var acknowledged = Assert.Single(await Events("flow.acknowledged"));
        Assert.Equal("icingConditions", acknowledged.GetProperty("id").GetString());
        Assert.Equal("No anti-ice.", acknowledged.GetProperty("heard").GetString());
        Assert.Single(await Events("flow.advisory"));
    }

    [Fact]
    public void AcknowledgedAdvisory_SpeaksAgain_AfterItsConditionWasClearLongEnough()
    {
        Tick(Icing);
        Assert.True(_monitor.TryAcknowledge("Negative."));

        Tick(Icing with { TatC = 15 });
        Tick(Icing with { TatC = 15 }, advanceMs: FlowMonitor.AcknowledgedRearmMs - 2000);
        Tick(Icing);
        Assert.Equal(1, IcingAdvisories); // back before the clear time was over: clock starts again

        Tick(Icing with { TatC = 15 });
        Tick(Icing with { TatC = 15 }, advanceMs: FlowMonitor.AcknowledgedRearmMs);
        Tick(Icing);
        Assert.Equal(2, IcingAdvisories);
    }

    [Fact]
    public async Task DeclineOutsideTheWindow_IsNotAnAnswer_TodaysBehaviour()
    {
        Tick(Icing);
        _clock.Advance(AdvisoryDecline.AnswerWindow + TimeSpan.FromSeconds(1));

        Assert.False(_monitor.TryAcknowledge("No anti-ice."));
        Assert.DoesNotContain(_arbiter.Requests, r => r.Text == "Copied.");

        // Not acknowledged: the edge logic is as before (clear, back → the advisory again).
        Tick(Icing with { TatC = 15 });
        Tick(Icing);
        Assert.Equal(2, IcingAdvisories);
        Assert.Empty(await Events("flow.acknowledged"));
    }

    [Fact]
    public void Decline_WithNoAdvisorySpoken_IsNotAnAnswer()
        => Assert.False(_monitor.TryAcknowledge("Negative."));
}
