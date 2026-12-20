using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Abnormals;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// rc.21, DG (flight of 2026-12-19, finding E2): seven failures arrived in the tick the
/// aircraft got power and cleared together 50 s later. The 10 s burst hold let them go: three
/// master warnings, an APU fire procedure, seven tech-log offers and "7 abnormals handled" in
/// the debrief. A burst at power-up is held for 90 s; one that goes away in its hold is a
/// test. The tech log (FailureMonitor.FailureDetected) and the debrief (the event
/// failure.detected) get nothing from it.
/// </summary>
public sealed class FailureBurstRc21Tests : IAsyncDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static readonly (string Id, string Title)[] Seven =
    [
        ("apu-fire", "APU FIRE"), ("elec-apu-gen-fault", "ELEC APU GEN FAULT"), ("eng-1-fire", "ENG 1 FIRE"),
        ("eng-2-fire", "ENG 2 FIRE"), ("nav-ir-1-fault", "NAV IR 1 FAULT"), ("nav-ir-2-fault", "NAV IR 2 FAULT"),
        ("nav-ir-3-fault", "NAV IR 3 FAULT"),
    ];

    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly FakeDataRefs _dataRefs = new();
    private readonly JsonlEventLog _log = SpeechTestSupport.TempEventLog();
    private readonly FailureMonitor _monitor;
    private readonly List<string> _detected = [];

    public FailureBurstRc21Tests()
    {
        _monitor = new FailureMonitor(_arbiter, _dataRefs, _phase, _log, NullLogger<FailureMonitor>.Instance);
        _monitor.FailureDetected += (id, _) => _detected.Add(id);
        _monitor.Load([.. Seven.Select(f => Fault(f.Id, f.Title))]);
        _phase.SetPhase(FlightPhase.ColdAndDark);
    }

    public async ValueTask DisposeAsync()
    {
        _monitor.Dispose();
        await _log.DisposeAsync();
    }

    private static string Ref(string id) => "test.fault." + id;

    private static AbnormalDefinition Fault(string id, string title) => new()
    {
        Id = id,
        Title = title,
        Severity = id.Contains("fire", StringComparison.Ordinal) ? "warning" : "caution",
        Announce = "ECAM, " + title + ".",
        Trigger = new AbnormalTrigger
        {
            Condition = new VerifyCondition { Dataref = Ref(id), Op = ComparisonOp.GreaterThan, Value = 0 },
            Logic = "any",
            DebounceSeconds = 1, // as the shipped definitions: 0.5 s at least (the loader's floor)
        },
    };

    private void Set(double value, params string[] ids)
    {
        foreach (var id in ids.Length == 0 ? Seven.Select(f => f.Id) : ids)
        {
            _dataRefs.Values[Ref(id)] = value;
        }
    }

    /// <summary>One tick each second from <paramref name="from"/> to <paramref name="to"/> (seconds after T0).</summary>
    private void Run(int from, int to)
    {
        for (var second = from; second <= to; second++)
        {
            _monitor.ProcessTick(T0.AddSeconds(second));
        }
    }

    private async Task<List<(string Type, JsonElement Payload)>> EventsAsync()
    {
        var path = _log.Path;
        await _log.DisposeAsync();
        return [.. File.ReadAllLines(path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Select(e => (e.GetProperty("type").GetString()!, e.GetProperty("payload").Clone()))];
    }

    /// <summary>The flight of 2026-12-19: power at 0 s, the seven there at once, gone at 50 s.</summary>
    [Fact]
    public async Task ThePowerUpBurstOf20261219_IsATest_NothingIsSaid_NoAbnormalRuns_NothingIsDetected()
    {
        Set(1);
        Run(-5, -1);                       // cold and dark: the triggers are not armed
        _phase.SetPhase(FlightPhase.Preflight);
        Run(0, 49);                        // power: the seven rise in one tick and stay 50 s
        Set(0);
        Run(50, 120);

        Assert.Empty(_arbiter.Requests);   // no master warning, no ECAM line, no "has cleared"
        Assert.Empty(_detected);           // the tech log is offered nothing
        Assert.False(_monitor.DialogueActive);
        Assert.Empty(_monitor.ActiveAbnormalTitles);

        var events = await EventsAsync();
        Assert.DoesNotContain(events, e => e.Type is "failure.detected" or "failure.cleared" or "abnormal.started"); // the debrief counts nothing
        var held = Assert.Single(events, e => e.Type == "failure.burst-held").Payload;
        Assert.True(held.GetProperty("powerUp").GetBoolean());
        Assert.Equal(T0.AddSeconds(90), held.GetProperty("holdUntilUtc").GetDateTimeOffset());
        var classified = Assert.Single(events, e => e.Type == "failure.burst-classified").Payload;
        Assert.Equal(Seven.Select(f => f.Id).Order(StringComparer.Ordinal), classified.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!));
        Assert.Equal("power-up", classified.GetProperty("reason").GetString());
        Assert.Equal("test", classified.GetProperty("classification").GetString());
        Assert.Equal(50.0, classified.GetProperty("heldSeconds").GetDouble());
    }

    [Fact]
    public async Task APowerUpBurstThatStays_IsCalledAfterTheLongHold_AndIsNotClassified()
    {
        Set(1);
        Run(-2, -1);
        _phase.SetPhase(FlightPhase.Preflight);
        Run(0, 89);
        Assert.Empty(_detected);

        Run(90, 91);

        Assert.Equal(7, _detected.Count);
        Assert.NotEmpty(_arbiter.Requests);
        Assert.DoesNotContain(await EventsAsync(), e => e.Type == "failure.burst-classified");
    }

    [Fact]
    public async Task OneFaultOfAPowerUpBurstThatStays_IsCalled_TheRestIsNot()
    {
        Set(1);
        Run(-2, -1);
        _phase.SetPhase(FlightPhase.Preflight);
        Run(0, 49);
        Set(0, [.. Seven.Select(f => f.Id).Where(id => id != "elec-apu-gen-fault")]);
        Run(50, 95);

        Assert.Equal(["elec-apu-gen-fault"], _detected);
        Assert.DoesNotContain(await EventsAsync(), e => e.Type == "failure.burst-classified");
    }

    /// <summary>A real single fault keeps today's path, at power-up too.</summary>
    [Fact]
    public async Task ASingleFaultAtPowerUp_IsCalledAtOnce()
    {
        Set(1, "elec-apu-gen-fault");
        Run(-2, -1);
        _phase.SetPhase(FlightPhase.Preflight);
        Run(0, 1);

        Assert.Equal(["elec-apu-gen-fault"], _detected);
        var events = await EventsAsync();
        Assert.DoesNotContain(events, e => e.Type is "failure.burst-held" or "failure.burst-classified");
    }

    /// <summary>Not at power-up (this run did not see cold and dark, or power is older than
    /// 30 s): the hold is the 10 s of before.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABurstThatIsNotAtPowerUp_KeepsTheTenSecondHold(bool powerUpLongAgo)
    {
        if (powerUpLongAgo)
        {
            Run(-100, -99);
            _phase.SetPhase(FlightPhase.Preflight);
            Run(-98, -1); // power 98 s before the burst
        }
        else
        {
            _phase.SetPhase(FlightPhase.Preflight); // the app started with the aircraft powered
        }

        Set(1);
        Run(0, 9);
        Assert.Empty(_detected);
        Run(10, 11);

        Assert.Equal(7, _detected.Count);
        var held = Assert.Single(await EventsAsync(), e => e.Type == "failure.burst-held").Payload;
        Assert.False(held.GetProperty("powerUp").GetBoolean());
    }

    /// <summary>The fire test of the overhead panel (issue #123): gone in the 10 s hold. It
    /// was silent before; now it leaves one record too.</summary>
    [Fact]
    public async Task ABurstThatClearsInTheTenSecondHold_IsClassified_ClearedInHold()
    {
        _phase.SetPhase(FlightPhase.Preflight);
        Set(1, "eng-1-fire", "eng-2-fire", "apu-fire");
        Run(0, 6);
        Set(0);
        Run(7, 20);

        Assert.Empty(_detected);
        Assert.Empty(_arbiter.Requests);
        var classified = Assert.Single(await EventsAsync(), e => e.Type == "failure.burst-classified").Payload;
        Assert.Equal("cleared-in-hold", classified.GetProperty("reason").GetString());
        Assert.Equal(["apu-fire", "eng-1-fire", "eng-2-fire"], classified.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!));
    }

    [Fact]
    public void WithAnEngineRunning_APowerUpBurstIsNotHeld()
    {
        Set(1);
        Run(-2, -1);
        _phase.SetPhase(FlightPhase.Preflight);
        _phase.Data = new FlightDataSnapshot { IsValid = true, OnGround = true, AnyEngineRunning = true };
        Run(0, 1);

        Assert.Equal(7, _detected.Count);
    }

    [Fact]
    public void TheGuard_GivesTheLongHold_OnlyInThePowerUpWindow()
    {
        var rises = Seven.Select(f => (f.Id, (DateTimeOffset?)T0)).ToArray();

        Assert.Equal(new AbnormalBurstGuard.Hold(T0.AddSeconds(90), true), AbnormalBurstGuard.Judge(rises, true, false, T0));
        Assert.Equal(new AbnormalBurstGuard.Hold(T0.AddSeconds(90), true), AbnormalBurstGuard.Judge(rises, true, false, T0.AddSeconds(-30)));
        Assert.Equal(new AbnormalBurstGuard.Hold(T0.AddSeconds(10), false), AbnormalBurstGuard.Judge(rises, true, false, T0.AddSeconds(-31)));
        Assert.Equal(new AbnormalBurstGuard.Hold(T0.AddSeconds(10), false), AbnormalBurstGuard.Judge(rises, true, false, null));
        Assert.Null(AbnormalBurstGuard.Judge(rises, false, false, T0));
        Assert.Null(AbnormalBurstGuard.Judge(rises, true, true, T0));
        Assert.Null(AbnormalBurstGuard.Judge([("elec-gen-1-fault", T0)], true, false, T0));
    }
}
