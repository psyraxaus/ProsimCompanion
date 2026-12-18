using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Gsx;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// Commit AV (rc.19, 2026-12-15): an unanswered de-icing question is never a silent "no" in
/// icing conditions. 2026-12-14 EFRO: OAT -12 with freezing precipitation, the question went
/// unanswered for five minutes (dead microphone), the timeout declined it, and the Before
/// Start checklist and the pushback request passed without a word.
/// </summary>
public sealed class DeiceReminderTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly GroundOpsSignals _signals = new();
    private readonly DeiceRequestStore _store;
    private readonly SpeechStatusStore _speechStatus = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phase = new();
    private readonly ChecklistActivity _checklist = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly GsxOptions _options = new();
    private readonly FoLineGate _gate;
    private readonly DeiceReminderService _service;
    private bool _checklistBusy;
    private int _waits;

    public DeiceReminderTests()
    {
        _store = new DeiceRequestStore(_signals);
        _options.Deice.AutoRequest = GsxDeiceOptions.AutoRequestAsk;
        _options.Deice.RemindWhenUnanswered = true;
        _phase.SetPhase(FlightPhase.Preflight);
        _checklist.Attach(() => _checklistBusy);
        _gate = new FoLineGate(NullLogger<FoLineGate>.Instance, checklist: _checklist, phase: _phase)
        {
            Delay = (_, _) =>
            {
                // A running checklist ends after three slices of waiting.
                if (++_waits >= 3)
                {
                    _checklistBusy = false;
                }

                return Task.CompletedTask;
            },
        };

        var monitor = new Mock<IOptionsMonitor<GsxOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => _options);
        _service = new DeiceReminderService(
            _store, _speechStatus, _signals, _arbiter, _gate, monitor.Object, _eventLog, NullLogger<DeiceReminderService>.Instance);
    }

    public void Dispose()
    {
        _service.Dispose();
        _gate.Dispose();
        _store.Dispose();
    }

    private void Ask(string precip, bool keepOpen)
        => _store.Publish(DeicePolicyVerdict.Ask, "cold", -12, precip, "EFRO", "Captain, conditions call for de-icing. Request it?", Ttl, keepOpen);

    private static DateTimeOffset AfterTimeout => DateTimeOffset.UtcNow + Ttl + TimeSpan.FromSeconds(1);

    // ---- the policy: which verdicts are "icing" ---------------------------------------------

    [Theory]
    [InlineData("freezing precipitation", "freezing precipitation", true)]
    [InlineData("snow", "snow", true)]
    [InlineData("rain", "rain at -1 °C (at or below 3 °C)", true)]
    [InlineData("freezing fog", "freezing fog", true)]
    [InlineData("none", "frost likely (temperature/dew point -3/-4, spread 1 °C)", true)]
    [InlineData("none", "cold OAT", false)]
    [InlineData("unknown", "cold OAT", false)]
    [InlineData("none", null, false)]
    public void IcingMoisture_IsPrecipitationFreezingFogOrFrost(string precip, string? evidence, bool expected)
    {
        var result = new DeiceRequestPolicy.Result(DeicePolicyVerdict.Ask, "reason", -5, precip, evidence);
        Assert.Equal(expected, DeiceRequestPolicy.IcingMoisture(result));
    }

    // ---- the store: the timeout ----------------------------------------------------------------

    [Fact]
    public void Timeout_WithFreezingPrecipitation_StaysOpen_AndStopsHoldingTheDeparture()
    {
        Ask("freezing precipitation", keepOpen: true);
        var raised = 0;
        var answered = 0;
        var keptOpen = 0;
        _store.QuestionRaised += (_, _) => raised++;
        _store.Answered += (_, _) => answered++;
        _store.KeptOpen += (_, _) => keptOpen++;
        Assert.True(_store.Snapshot().HoldsDeparture(DateTimeOffset.UtcNow));

        _store.ExpireOverdue(AfterTimeout);
        _store.ExpireOverdue(AfterTimeout.AddMinutes(30));

        var snapshot = _store.Snapshot();
        Assert.Null(snapshot.Declined);
        Assert.NotNull(snapshot.Question);
        Assert.Null(snapshot.Question!.Ttl);
        Assert.True(snapshot.QuestionOpen(AfterTimeout.AddHours(2)));
        Assert.True(snapshot.KeptOpenAfterTimeout);
        Assert.Equal(0, raised);   // kept open is not asked again by itself
        Assert.Equal(0, answered);
        Assert.Equal(1, keptOpen);

        // The departure sequence no longer waits: no step placed, no hold reason.
        Assert.False(snapshot.HoldsDeparture(AfterTimeout));
        Assert.Null(DeiceRequestPolicy.HoldReason(snapshot, AfterTimeout));
        Assert.Null(DeiceRequestPolicy.SkipReason(snapshot));
        Assert.Empty(DeiceRequestPolicy.EffectiveSteps([], snapshot, AfterTimeout));
    }

    [Fact]
    public void Timeout_WithoutTheFlag_DeclinesAsBefore()
    {
        Ask("none", keepOpen: false);
        (bool Accepted, string Source)? answer = null;
        _store.Answered += (_, a) => answer = a;

        _store.ExpireOverdue(AfterTimeout);

        var snapshot = _store.Snapshot();
        Assert.NotNull(snapshot.Declined);
        Assert.Contains("no answer within 5 minutes", snapshot.Declined, StringComparison.Ordinal);
        Assert.False(snapshot.KeptOpenAfterTimeout);
        Assert.Equal((false, "timeout"), answer);
    }

    [Fact]
    public void KeptOpenQuestion_IsStillAnswerable_AndTheCardSaysItStands()
    {
        Ask("snow", keepOpen: true);
        _store.ExpireOverdue(AfterTimeout);

        var view = GsxPresentation.Deice(_store.Snapshot(), GsxDiagnosticsSnapshot.Empty, AfterTimeout);
        Assert.NotNull(view.Question);

        Assert.True(_store.Accept("web"));
        Assert.True(_store.Snapshot().RequestThisCycle);
    }

    [Fact]
    public void FlightCycleReset_ClearsTheKeptOpenState()
    {
        Ask("snow", keepOpen: true);
        _store.ExpireOverdue(AfterTimeout);
        Assert.NotNull(_store.Remind(DeiceReminderService.MomentBeforeStart));

        _signals.RaiseFlightCycleReset();

        var snapshot = _store.Snapshot();
        Assert.False(snapshot.KeptOpenAfterTimeout);
        Assert.False(snapshot.KeepOpenOnTimeout);
        Assert.Equal("", snapshot.Reminded);
    }

    // ---- the reminders -------------------------------------------------------------------------

    [Fact]
    public async Task BeforeStart_ReVoicesTheKeptOpenQuestion_Once_AfterTheChecklist()
    {
        Ask("freezing precipitation", keepOpen: true);
        _store.ExpireOverdue(AfterTimeout);
        var raised = new List<CaptainsQuestion>();
        _store.QuestionRaised += (_, q) => raised.Add(q);
        _checklistBusy = true; // the Before Start checklist itself is running

        await _service.RunAsync(DeiceReminderService.MomentBeforeStart, CancellationToken.None);
        await _service.RunAsync(DeiceReminderService.MomentBeforeStart, CancellationToken.None);

        var question = Assert.Single(raised);
        Assert.True(question.Reminder);
        Assert.Null(question.Ttl);
        Assert.Equal(DeiceQuestionPhrases.StillOpenPrompt, DeiceQuestionPhrases.Table.SpokenPrompt(question));
        Assert.True(_waits >= 3); // waited for the checklist: the same deferral as every FO line
        Assert.Empty(_arbiter.Requests); // the shared question dialogue voices it, not this service
    }

    [Fact]
    public async Task PushbackRequest_ReVoicesOnceMore_ThenNeverAgain()
    {
        Ask("snow", keepOpen: true);
        _store.ExpireOverdue(AfterTimeout);
        var raised = 0;
        _store.QuestionRaised += (_, _) => raised++;

        await _service.RunAsync(DeiceReminderService.MomentBeforeStart, CancellationToken.None);
        await _service.RunAsync(DeiceReminderService.MomentPushback, CancellationToken.None);
        await _service.RunAsync(DeiceReminderService.MomentPushback, CancellationToken.None);

        Assert.Equal(2, raised);
        Assert.Empty(_arbiter.Requests);
        Assert.Null(_store.Snapshot().Declined); // never declined, never blocks
    }

    [Fact]
    public async Task ChecklistStartEdge_AndPushbackSignal_ReachTheService()
    {
        Ask("snow", keepOpen: true);
        _store.ExpireOverdue(AfterTimeout);
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        _store.QuestionRaised += (_, _) =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                raised.TrySetResult();
            }
        };
        _service.Start();

        _speechStatus.Update(s => s with { SpokenChecklist = "Cockpit Preparation" });
        Assert.Equal(0, Volatile.Read(ref count));
        _speechStatus.Update(s => s with { SpokenChecklist = "Before Start" });
        _signals.RaisePushbackRequested();

        await raised.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref count));
    }

    [Fact]
    public async Task PushbackRequest_AfterATimeoutDecline_GivesTheOneLine()
    {
        Ask("none", keepOpen: false);
        _store.ExpireOverdue(AfterTimeout);
        var raised = 0;
        _store.QuestionRaised += (_, _) => raised++;

        await _service.RunAsync(DeiceReminderService.MomentBeforeStart, CancellationToken.None);
        Assert.Empty(_arbiter.Requests);

        await _service.RunAsync(DeiceReminderService.MomentPushback, CancellationToken.None);
        await _service.RunAsync(DeiceReminderService.MomentPushback, CancellationToken.None);

        var request = Assert.Single(_arbiter.Requests);
        Assert.Equal("De-icing was not requested.", request.Text);
        Assert.Equal("deice.reminder", request.Tag);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task PushbackRequest_AfterTheCaptainSaidNo_SaysNothing()
    {
        Ask("snow", keepOpen: true);
        Assert.True(_store.Decline("voice", "declined by the captain (voice)"));

        await _service.RunAsync(DeiceReminderService.MomentPushback, CancellationToken.None);

        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public async Task OptionOff_NothingIsSaid_AndNothingIsReRaised()
    {
        _options.Deice.RemindWhenUnanswered = false;
        Ask("none", keepOpen: false);
        _store.ExpireOverdue(AfterTimeout);
        var raised = 0;
        _store.QuestionRaised += (_, _) => raised++;

        await _service.RunAsync(DeiceReminderService.MomentBeforeStart, CancellationToken.None);
        await _service.RunAsync(DeiceReminderService.MomentPushback, CancellationToken.None);

        Assert.Empty(_arbiter.Requests);
        Assert.Equal(0, raised);
    }

    // ---- 2026-12-19: "de-icing later" - the captain put the question off ----

    [Fact]
    public async Task PutOffByTheCaptain_IsAskedAgainBeforeStart_AlsoWithTheOptionOff()
    {
        _options.Deice.RemindWhenUnanswered = false;
        Ask("none", keepOpen: false);
        var deferred = 0;
        _store.Deferred += (_, _) => deferred++;
        Assert.True(_store.Defer("voice"));
        Assert.True(_store.Defer("voice")); // said twice: still open, one edge
        Assert.Equal(1, deferred);
        Assert.Equal(CaptainsQuestionExpiry.Never, _store.ExpireOverdue(AfterTimeout));
        var raised = new List<CaptainsQuestion>();
        _store.QuestionRaised += (_, q) => raised.Add(q);

        await _service.RunAsync(DeiceReminderService.MomentBeforeStart, CancellationToken.None);

        var question = Assert.Single(raised);
        Assert.True(question.Reminder);
        Assert.Null(_store.Snapshot().Declined);
    }

    [Fact]
    public void Defer_WithNoOpenQuestion_OrAfterAnAnswer_DoesNothing()
    {
        Assert.False(_store.Defer("voice"));
        Ask("none", keepOpen: false);
        _store.Decline("voice", "captain said 'negative'");

        Assert.False(_store.Defer("voice"));
        Assert.False(_store.Snapshot().DeferredByCaptain);
        Assert.NotNull(_store.Snapshot().Declined);
    }

    [Fact]
    public void OptionDefaultsOff()
        => Assert.False(new GsxDeiceOptions().RemindWhenUnanswered);

    [Theory]
    [InlineData("Before Start", true)]
    [InlineData("before start", true)]
    [InlineData("BeforeStart", true)]
    [InlineData("After Start", false)]
    [InlineData("Before Start Below the Line", false)]
    [InlineData("", false)]
    public void IsBeforeStart_MatchesOnlyThatChecklist(string name, bool expected)
        => Assert.Equal(expected, DeiceReminderService.IsBeforeStart(name));
}
