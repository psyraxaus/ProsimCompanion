using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Diagnostics.Ecam;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Menu;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Speech.Gsx;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// Commit AW (rc.19, 2026-12-15). Owner rule: de-icing is requested only when the doors are
/// closed and the aircraft is ready for pushback. <c>gsx.deice.askWhen = readyForPushback</c>
/// arms the policy on the real door state, the jetway/stairs and the final loadsheet - also
/// after the departure sequence completed - and holds the beacon sequence at ready-for-push.
/// <c>gsx.deice.location = remotePad</c> moves the request to after the pushback.
/// </summary>
public sealed class DeiceReadyForPushbackTests : IDisposable
{
    private static readonly DeicePushReadiness AllReady = new([], DoorsKnown: true, BridgeGone: true, FinalLoadsheetSent: true);
    private static readonly PushbackSequencer.Delays Delays = new(1, 5, 1, 5, 1, 5);

    private readonly GroundOpsSignals _signals = new();
    private readonly DeiceRequestStore _store;
    private readonly DepartureCycleState _cycle = new();
    private readonly OfpStore _ofp = new();
    private readonly FakePhaseSource _phase = new();
    private readonly TableDataRefs _dataRefs = new();
    private readonly GsxOptions _options = new();
    private readonly Mock<IGsxServiceControl> _control = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly FakeReadiness _readiness = new();
    private readonly GsxDeiceRequestService _service;
    private GsxServiceCallOutcome _callOutcome = new(GsxServiceCallStatus.Called, "ok");

    public DeiceReadyForPushbackTests()
    {
        _store = new DeiceRequestStore(_signals);
        _options.Deice.AutoRequest = GsxDeiceOptions.AutoRequestAsk;
        _options.Deice.AskWhen = GsxDeiceOptions.AskWhenReadyForPushback;
        _options.Deice.RequirePrecipitation = false; // a cold OAT alone decides: no METAR needed
        _ofp.Set(new OfpData { OriginIcao = "EFRO", DestinationIcao = "EFHK" });
        _phase.SetPhase(FlightPhase.Preflight);
        _control.Setup(c => c.TryCallAsync(It.IsAny<GsxServiceAction>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _callOutcome);

        var monitor = new Mock<IOptionsMonitor<GsxOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => _options);
        _service = new GsxDeiceRequestService(
            _store, _cycle, _ofp, new HeroWeatherStore(), _phase,
            new GsxServiceLifecycleTracker(NullLogger<GsxServiceLifecycleTracker>.Instance),
            _control.Object, _dataRefs, monitor.Object, new GsxDiagnosticsStore(), _signals, _eventLog,
            NullLogger<GsxDeiceRequestService>.Instance, _readiness);
        _dataRefs.Push(ProsimDataRefNames.TemperatureOat.Name, -12.0);
    }

    public void Dispose()
    {
        _service.Dispose();
        _store.Dispose();
    }

    private void DepartureComplete()
    {
        _cycle.MarkStarted();
        _cycle.MarkComplete();
    }

    private int DeiceCalls()
        => _control.Invocations.Count(i => i.Method.Name == nameof(IGsxServiceControl.TryCallAsync) && Equals(i.Arguments[0], GsxServiceAction.RequestDeice));

    // ---- the readiness reading ------------------------------------------------------------------

    [Fact]
    public void Ready_NeedsDoorsBridgeAndFinalLoadsheet()
    {
        Assert.True(AllReady.Ready);
        Assert.Equal("", AllReady.Missing());

        var doorOpen = AllReady with { OpenDoors = ["1L"] };
        Assert.False(doorOpen.Ready);
        Assert.Equal("door open: 1L", doorOpen.Missing());

        Assert.False((AllReady with { DoorsKnown = false }).Ready);
        Assert.False((AllReady with { BridgeGone = false }).Ready);

        var none = new DeicePushReadiness(["1L", "FWD CGO"], true, false, false);
        Assert.Equal("door open: 1L FWD CGO; jetway or stairs connected; final loadsheet not sent", none.Missing());
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(GsxServiceState.Callable, GsxServiceState.Callable, true)]
    [InlineData(GsxServiceState.Active, null, false)]
    [InlineData(GsxServiceState.Completed, null, false)]
    [InlineData(GsxServiceState.Requested, null, false)]      // moving is not gone
    [InlineData(GsxServiceState.Callable, GsxServiceState.Active, false)]
    public void BridgeGone_IsNeitherDockedNorMoving(GsxServiceState? jetway, GsxServiceState? stairs, bool expected)
        => Assert.Equal(expected, DeicePushReadinessSource.BridgeGone(jetway, stairs));

    [Fact]
    public void Source_ReadsTheRealProsimDoors()
    {
        var doorsFeed = new TableDataRefs();
        var api = new Mock<ProsimCompanion.Gsx.IGsxRemoteApi>();
        api.SetupGet(a => a.Mirror).Returns(new GsxStateMirror());
        var source = new DeicePushReadinessSource(
            api.Object, new LoadsheetStore(), Mock.Of<ProsimCompanion.Gsx.Sync.IPushbackGroundActions>(), new DoorStateReader(doorsFeed));

        // No door value yet: a door that cannot be read is not a closed door.
        Assert.False(source.Read().DoorsKnown);

        foreach (var door in new[]
                 {
                     ProsimDataRefNames.Door1L, ProsimDataRefNames.Door1R, ProsimDataRefNames.Door2L, ProsimDataRefNames.Door2R,
                     ProsimDataRefNames.Door3L, ProsimDataRefNames.Door3R, ProsimDataRefNames.Door4L, ProsimDataRefNames.Door4R,
                     ProsimDataRefNames.DoorCargoForward, ProsimDataRefNames.DoorCargoAft, ProsimDataRefNames.DoorCargoBulk,
                 })
        {
            doorsFeed.Push(door.Name, false);
        }

        var closed = source.Read();
        Assert.True(closed.DoorsKnown);
        Assert.Empty(closed.OpenDoors);
        Assert.True(closed.BridgeGone);
        Assert.False(closed.FinalLoadsheetSent);

        // 2026-12-14: door 1L reopened after the sequence had closed it.
        doorsFeed.Push(ProsimDataRefNames.Door1L.Name, true);
        Assert.Equal(["1L"], source.Read().OpenDoors);
    }

    // ---- the arming -----------------------------------------------------------------------------

    [Fact]
    public void Arms_OnlyWithDoorsJetwayAndFinalLoadsheet_AlsoAfterTheCycleIsComplete()
    {
        DepartureComplete();
        _service.Start();

        foreach (var notReady in new[]
                 {
                     AllReady with { OpenDoors = ["1L"] },
                     AllReady with { BridgeGone = false },
                     AllReady with { FinalLoadsheetSent = false },
                     AllReady with { DoorsKnown = false },
                 })
        {
            _readiness.Value = notReady;
            _service.ReadyTick();
            Assert.Equal(DeicePolicyVerdict.Pending, _store.Snapshot().Verdict);
        }

        _readiness.Value = AllReady;
        _service.ReadyTick();

        var snapshot = _store.Snapshot();
        Assert.Equal(DeicePolicyVerdict.Ask, snapshot.Verdict);
        Assert.NotNull(snapshot.Question);
        Assert.False(snapshot.AtPad);
    }

    [Fact]
    public void StepsTurn_AndBoardingComplete_DoNotArmThisMode_AndTheDepartureIsNotHeld()
    {
        _cycle.MarkStarted();
        _readiness.Value = AllReady with { OpenDoors = ["1L"] };
        _service.Start();

        _store.MarkStepNext();

        var snapshot = _store.Snapshot();
        Assert.Equal(DeicePolicyVerdict.Pending, snapshot.Verdict);
        // No DeIce step is kept on the board once its turn passed without a verdict.
        Assert.Empty(DeiceRequestPolicy.EffectiveSteps([], snapshot, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void DoorReopenedAfterTheQuestion_DoesNotTakeTheQuestionBack()
    {
        DepartureComplete();
        _service.Start();
        _readiness.Value = AllReady;
        _service.ReadyTick();
        Assert.NotNull(_store.Snapshot().Question);

        _readiness.Value = AllReady with { OpenDoors = ["1L"] };
        _dataRefs.Push(ProsimDataRefNames.TemperatureOat.Name, -13.0); // a re-evaluation

        Assert.NotNull(_store.Snapshot().Question);
        Assert.True(GsxDeiceRequestService.ArmedAtReadyForPushback(_store.Snapshot(), _readiness.Value));
        Assert.False(GsxDeiceRequestService.ArmedAtReadyForPushback(DeiceRequestSnapshot.Empty, _readiness.Value));
    }

    [Fact]
    public async Task Yes_AfterTheCycleIsComplete_CallsDeicingAtTheStand()
    {
        DepartureComplete();
        _service.Start();
        _readiness.Value = AllReady;
        _service.ReadyTick();

        Assert.True(_store.Accept("voice"));
        await Task.Yield();

        Assert.Equal(1, DeiceCalls());
    }

    [Fact]
    public void AutoMode_AfterTheCycleIsComplete_CallsDeicingOnce()
    {
        _options.Deice.AutoRequest = GsxDeiceOptions.AutoRequestAuto;
        DepartureComplete();
        _service.Start();
        _readiness.Value = AllReady;

        _service.ReadyTick();
        _dataRefs.Push(ProsimDataRefNames.TemperatureOat.Name, -14.0);

        Assert.True(_store.Snapshot().RequestThisCycle);
        Assert.Equal(1, DeiceCalls());
    }

    [Theory]
    [InlineData(GsxDeiceOptions.AskWhenStepIsNext)]
    [InlineData(GsxDeiceOptions.AskWhenAfterBoardingComplete)]
    public void OtherAskWhenValues_AreUnchanged(string askWhen)
    {
        _options.Deice.AskWhen = askWhen;
        _readiness.Value = AllReady;
        _cycle.MarkStarted();
        _service.Start();

        // Ready for pushback arms nothing in these modes.
        _service.ReadyTick();
        Assert.Equal(DeicePolicyVerdict.Pending, _store.Snapshot().Verdict);

        // The step's turn does, as before.
        _store.MarkStepNext();
        Assert.Equal(DeicePolicyVerdict.Ask, _store.Snapshot().Verdict);

        // And nothing holds the beacon sequence.
        Assert.Null(DeiceRequestPolicy.HoldForPush(_store.Snapshot(), _options.Deice, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void OtherAskWhenValues_AfterTheCycleIsComplete_StillDoNotEvaluate()
    {
        _options.Deice.AskWhen = GsxDeiceOptions.AskWhenAfterBoardingComplete;
        _readiness.Value = AllReady;
        DepartureComplete();
        _service.Start();

        _dataRefs.Push(ProsimDataRefNames.TemperatureOat.Name, -15.0);

        Assert.Equal(DeicePolicyVerdict.Pending, _store.Snapshot().Verdict);
    }

    [Fact]
    public void Defaults_AreStepIsNext_AndStand()
    {
        var defaults = new GsxDeiceOptions();
        Assert.Equal(GsxDeiceOptions.AskWhenStepIsNext, defaults.AskWhen);
        Assert.Equal(GsxDeiceOptions.LocationStand, defaults.Location);
        Assert.False(GsxDeiceOptions.AsksAtReadyForPushback("typo"));
        Assert.False(GsxDeiceOptions.AtRemotePad("typo"));
    }

    // ---- the hold of the beacon sequence -----------------------------------------------------

    [Fact]
    public void HoldForPush_FollowsTheQuestionAndTheTreatment()
    {
        var now = DateTimeOffset.UtcNow;
        var deice = _options.Deice;

        // Not decided yet: a bounded hold.
        var pending = DeiceRequestPolicy.HoldForPush(_store.Snapshot(), deice, now);
        Assert.True(pending!.Bounded);

        // The question stands.
        _store.Publish(DeicePolicyVerdict.Ask, "cold", -12, "snow", "EFRO", "Request it?");
        var open = DeiceRequestPolicy.HoldForPush(_store.Snapshot(), deice, now);
        Assert.False(open!.Bounded);
        Assert.Contains("question", open.Reason, StringComparison.Ordinal);

        // Yes: held until GSX completes the treatment.
        _store.Accept("voice");
        Assert.Contains("waiting for GSX", DeiceRequestPolicy.HoldForPush(_store.Snapshot(), deice, now)!.Reason, StringComparison.Ordinal);

        _store.MarkCompleted(new DeiceCompletion(now, 4, 75, "services"));
        Assert.Null(DeiceRequestPolicy.HoldForPush(_store.Snapshot(), deice, now));

        // The "No" to GSX's own ice warning after a completed treatment still stands.
        Assert.False(GsxQuestionCatalog.IceWarningAnswer(_store.Snapshot(), now));
    }

    [Fact]
    public void HoldForPush_EndsOnADecline_ANotRequiredVerdict_AndAutoRequestOff()
    {
        var now = DateTimeOffset.UtcNow;
        _store.Publish(DeicePolicyVerdict.Ask, "cold", -12, "snow", "EFRO", "Request it?");
        _store.Decline("voice", "declined by the captain (voice)");
        Assert.Null(DeiceRequestPolicy.HoldForPush(_store.Snapshot(), _options.Deice, now));

        _signals.RaiseFlightCycleReset();
        _store.Publish(DeicePolicyVerdict.NotRequired, "warm", 12, "none", "EFRO", "Request it?");
        Assert.Null(DeiceRequestPolicy.HoldForPush(_store.Snapshot(), _options.Deice, now));

        _signals.RaiseFlightCycleReset();
        _options.Deice.AutoRequest = GsxDeiceOptions.AutoRequestOff;
        Assert.Null(DeiceRequestPolicy.HoldForPush(_store.Snapshot(), _options.Deice, now));
    }

    private static PushbackSequencer.Inputs Push(string? hold = null, bool bounded = false, bool requested = false)
        => new(Armed: true, BeaconOn: true, ApuRunning: true, AnyDoorOpen: false, CallPushback: true, PushbackCallable: true,
            PushbackRequested: requested, DeiceHold: hold, DeiceHoldBounded: bounded);

    private static PushbackSequencer AtReadyForPush(PushbackSequencer.Inputs inputs)
    {
        var sequencer = new PushbackSequencer((_, _) => 2);
        for (var i = 0; i < 20 && sequencer.Step != PushbackSequenceStep.ReadyForPush; i++)
        {
            sequencer.Tick(inputs, Delays);
        }

        Assert.Equal(PushbackSequenceStep.ReadyForPush, sequencer.Step);
        return sequencer;
    }

    [Fact]
    public void Sequence_HoldsAtReadyForPush_UntilDeicingIsSettled()
    {
        var held = Push("the captain's de-icing question is open");
        var sequencer = AtReadyForPush(held);

        var first = sequencer.Tick(held, Delays);
        Assert.Equal(PushbackAction.None, first.Action);
        Assert.Contains("held for de-icing", first.Transition, StringComparison.Ordinal);

        for (var i = 0; i < 300; i++)
        {
            var tick = sequencer.Tick(held, Delays);
            Assert.Equal(PushbackAction.None, tick.Action);
            Assert.Null(tick.Transition); // announced once
        }

        Assert.Equal(PushbackSequenceStep.ReadyForPush, sequencer.Step);

        var released = sequencer.Tick(Push(), Delays);
        Assert.Contains("no longer holds", released.Transition, StringComparison.Ordinal);
        Assert.Equal(PushbackAction.CallPushback, sequencer.Tick(Push(), Delays).Action);
    }

    [Fact]
    public void Sequence_BoundedHold_IsGivenUpAfterItsWait()
    {
        var held = Push("the de-icing policy has not decided yet", bounded: true);
        var sequencer = AtReadyForPush(held);

        PushbackTickResult last = default;
        var ticks = 0;
        while (ticks < 200 && (last.Transition is null || !last.Transition.Contains("not holding the push any longer", StringComparison.Ordinal)))
        {
            last = sequencer.Tick(held, Delays);
            ticks++;
        }

        Assert.Equal(PushbackSequencer.DeiceDecisionWaitSec + 1, ticks);
        Assert.Equal(PushbackAction.CallPushback, sequencer.Tick(held, Delays).Action);
    }

    [Fact]
    public void Sequence_ThePilotsOwnPushbackRequest_EndsTheHold()
    {
        var held = Push("de-icing requested — waiting for GSX to complete it");
        var sequencer = AtReadyForPush(held);
        sequencer.Tick(held, Delays);

        var requested = sequencer.Tick(held with { PushbackRequested = true }, Delays);
        Assert.Contains("requested by the pilot", requested.Transition, StringComparison.Ordinal);
        Assert.Equal(PushbackAction.CallPushback, sequencer.Tick(held with { PushbackRequested = true }, Delays).Action);
    }

    [Fact]
    public void Sequence_WithoutAHold_IsAsBefore()
    {
        var sequencer = AtReadyForPush(Push());
        Assert.Equal(PushbackAction.CallPushback, sequencer.Tick(Push(), Delays).Action);
    }

    // ---- the remote pad -------------------------------------------------------------------------

    [Fact]
    public async Task RemotePad_NothingAtTheStand_RequestAfterClear_Once()
    {
        _options.Deice.Location = GsxDeiceOptions.LocationRemotePad;
        DepartureComplete();
        _service.Start();
        _readiness.Value = AllReady;
        _service.ReadyTick();
        Assert.True(_store.Snapshot().AtPad);

        Assert.True(_store.Accept("voice"));
        await Task.Yield();

        var snapshot = _store.Snapshot();
        Assert.Equal(0, DeiceCalls());
        Assert.False(snapshot.RequestAtStand);
        Assert.Empty(DeiceRequestPolicy.EffectiveSteps([], snapshot, DateTimeOffset.UtcNow));
        // Answered: nothing holds the push, and GSX's own offer at the pushback gets No.
        Assert.Null(DeiceRequestPolicy.HoldForPush(snapshot, _options.Deice, DateTimeOffset.UtcNow));
        Assert.False(GsxQuestionCatalog.IceWarningAnswer(snapshot, DateTimeOffset.UtcNow));
        Assert.Equal(DeiceQuestionPhrases.PadReadback, DeiceQuestionPhrases.Create(_store).YesLine(snapshot.Asking.Question ?? Question()));

        _signals.RaisePushbackProgress(PushbackStage.PushComplete);
        Assert.Equal(0, DeiceCalls());

        _signals.RaisePushbackProgress(PushbackStage.Clear);
        _signals.RaisePushbackProgress(PushbackStage.Clear);
        await Task.Yield();

        Assert.Equal(1, DeiceCalls());
    }

    [Fact]
    public void Stand_YesLineIsTheOldOne()
    {
        _store.Publish(DeicePolicyVerdict.Ask, "cold", -12, "snow", "EFRO", "Request it?");
        Assert.Equal("Copied — requesting de-icing.", DeiceQuestionPhrases.Create(_store).YesLine(Question()));
    }

    [Fact]
    public async Task RemotePad_Declined_NoRequestAfterClear()
    {
        _options.Deice.Location = GsxDeiceOptions.LocationRemotePad;
        DepartureComplete();
        _service.Start();
        _readiness.Value = AllReady;
        _service.ReadyTick();
        _store.Decline("voice", "declined by the captain (voice)");

        _signals.RaisePushbackProgress(PushbackStage.Clear);
        await Task.Yield();

        Assert.Equal(0, DeiceCalls());
    }

    [Fact]
    public async Task RemotePad_GsxRefuses_IsReported_AndTheAirportFallsBackToStand()
    {
        _options.Deice.Location = GsxDeiceOptions.LocationRemotePad;
        _callOutcome = new GsxServiceCallOutcome(GsxServiceCallStatus.NotCallable, "de-icing is not callable here");
        var unavailable = new List<string>();
        _signals.DeicePadUnavailable += unavailable.Add;
        DepartureComplete();
        _service.Start();
        _readiness.Value = AllReady;
        _service.ReadyTick();
        _store.Accept("voice");

        await _service.RequestAtPadAsync("EFRO");

        Assert.Equal(["EFRO"], unavailable);

        // The next departure from that airport: the stand again.
        _signals.RaiseFlightCycleReset();
        _cycle.BeginNewLegCycle();
        DepartureComplete();
        _service.ReadyTick();

        var next = _store.Snapshot();
        Assert.Equal(DeicePolicyVerdict.Ask, next.Verdict);
        Assert.False(next.AtPad);
    }

    private static CaptainsQuestion Question()
        => new(DeiceRequestStore.QuestionDefinition.Topic, DateTimeOffset.UtcNow, "Request it?", null, 1, [], null);

    private sealed class FakeReadiness : IDeicePushReadinessSource
    {
        public DeicePushReadiness Value { get; set; } = new(["1L"], true, false, false);

        public DeicePushReadiness Read() => Value;
    }
}
