using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// The trigger slot is the single serialized service.trigger path (campaign #77). These tests
/// drive the confirm/timeout watcher with a short confirm window so drop/retry paths run in
/// real time without long sleeps.
/// </summary>
public sealed class GsxTriggerSlotTests : IDisposable
{
    private static readonly TimeSpan ShortWindow = TimeSpan.FromMilliseconds(300);

    private readonly Mock<IGsxRemoteApi> _api = new();
    private readonly GsxStateMirror _mirror = new();
    private readonly GsxServiceLifecycleTracker _lifecycle = new(NullLogger<GsxServiceLifecycleTracker>.Instance);
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly string _sessionsDir = Path.Combine(Path.GetTempPath(), $"slot-tests-{Guid.NewGuid():N}");
    private readonly JsonlEventLog _eventLog;
    private readonly List<string> _sentServices = [];
    private GsxCommandResult _sendResult = new(true, "ok", null, null);

    public GsxTriggerSlotTests()
    {
        _eventLog = new JsonlEventLog(_sessionsDir, NullLogger<JsonlEventLog>.Instance);
        _api.SetupGet(a => a.Mirror).Returns(_mirror);
        _api
            .Setup(a => a.SendCommandAsync("service.trigger", It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .Callback((string _, JsonObject? args, CancellationToken _) =>
            {
                lock (_sentServices)
                {
                    _sentServices.Add((string?)args?["service"] ?? "");
                }
            })
            .ReturnsAsync(() => _sendResult);
    }

    public void Dispose()
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try
        {
            Directory.Delete(_sessionsDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private GsxTriggerSlot CreateSlot()
    {
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions());
        return new GsxTriggerSlot(
            _api.Object,
            _lifecycle,
            options.Object,
            _diagnostics,
            _eventLog,
            NullLogger<GsxTriggerSlot>.Instance);
    }

    /// <summary>Seeds the mirror with one service in the given semantic wire state.</summary>
    private void SeedService(string id, string state)
        => _mirror.ApplyState("services", new JsonArray(new JsonObject
        {
            ["id"] = id,
            ["state"] = state,
            ["canTrigger"] = true,
        }));

    private async Task<GsxTriggerResolution> WaitForResolutionAsync(TaskCompletionSource<GsxTriggerResolution> tcs)
    {
        var winner = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(tcs.Task, winner);
        return await tcs.Task;
    }

    [Fact]
    public async Task Dispatch_SendsTheTrigger_AndOccupiesTheSlot()
    {
        using var slot = CreateSlot();

        var dispatch = await slot.TryDispatchAsync(
            new GsxTriggerRequest("Refueling", "test") { ConfirmWindow = TimeSpan.FromSeconds(5) });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, dispatch.Status);
        Assert.Equal("Refueling", slot.InFlightServiceId);
        Assert.Equal(["Refueling"], _sentServices);
    }

    [Fact]
    public async Task SecondDispatch_WhileOccupied_IsBusy_NamingTheHolder()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(
            new GsxTriggerRequest("Refueling", "test") { ConfirmWindow = TimeSpan.FromSeconds(5) });

        var second = await slot.TryDispatchAsync(
            new GsxTriggerRequest("Catering", "test") { SlotWait = TimeSpan.Zero });

        Assert.Equal(GsxTriggerDispatchStatus.Busy, second.Status);
        Assert.Equal("Refueling", second.BusyServiceId);
        Assert.Equal(["Refueling"], _sentServices);
    }

    [Fact]
    public async Task RejectedSend_FreesTheSlotImmediately()
    {
        using var slot = CreateSlot();
        _sendResult = new(false, "not_connected", null, null);

        var dispatch = await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "test"));

        Assert.Equal(GsxTriggerDispatchStatus.Rejected, dispatch.Status);
        Assert.Equal("not_connected", dispatch.RejectCode);
        Assert.Null(slot.InFlightServiceId);
    }

    [Fact]
    public async Task MirrorEdge_ConfirmsTheTrigger_AndMarksTheCycleCalled()
    {
        using var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "test")
        {
            ConfirmWindow = TimeSpan.FromSeconds(5),
            OnResolved = tcs.SetResult,
        });
        Assert.False(_lifecycle.IsPending("Refueling"));

        SeedService("Refueling", "requested");

        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(tcs));
        Assert.Null(slot.InFlightServiceId);
        // MarkCalled happens on confirmation, never before the send (campaign #77).
        Assert.True(_lifecycle.IsPending("Refueling"));
    }

    [Fact]
    public async Task SilentDrop_WithoutRetry_ResolvesDropped_AndFreesTheSlot()
    {
        using var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "test")
        {
            ConfirmWindow = ShortWindow,
            OnResolved = tcs.SetResult,
        });

        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(tcs));
        Assert.Null(slot.InFlightServiceId);
        Assert.Equal(["Refueling"], _sentServices);
        Assert.False(_lifecycle.IsPending("Refueling"));
    }

    [Fact]
    public async Task SilentDrop_WithRetryOnce_ResendsExactlyOnce_ThenResolvesDropped()
    {
        using var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("GPU", "test")
        {
            ConfirmWindow = ShortWindow,
            RetryOnce = true,
            OnResolved = tcs.SetResult,
        });

        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(tcs));
        Assert.Equal(["GPU", "GPU"], _sentServices);
        Assert.Null(slot.InFlightServiceId);

        // Issue #76: the drop is surfaced, not just logged — the Flight Status row and the
        // FO advisory both read this view.
        var dropped = _diagnostics.Snapshot().DroppedCall;
        Assert.NotNull(dropped);
        Assert.Equal("GPU", dropped.ServiceId);
        Assert.Null(dropped.OpenMenu);
    }

    [Fact]
    public async Task SilentDrop_TheSenderHandlesIt_NoEventNoRowNoStreak_UntilTheSenderReportsIt()
    {
        // 2026-12-08 EGLL 546R: "ground did not pick up the operate stairs call" was spoken
        // while the jetway fallback was already connecting.
        var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        await slot.TryDispatchAsync(new GsxTriggerRequest("OperateStairs", "jetway/stairs connect")
        {
            ConfirmWindow = ShortWindow,
            SenderHandlesDrop = true,
            OnResolved = tcs.SetResult,
        });

        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(tcs));
        Assert.Null(slot.InFlightServiceId);
        Assert.Null(_diagnostics.Snapshot().DroppedCall);
        Assert.Contains(
            _diagnostics.Snapshot().RecentDecisions,
            d => d.Reason.Contains("left to jetway/stairs connect (it has a fallback; no dropped-call advisory)", StringComparison.Ordinal));

        slot.ReportDroppedCall("OperateStairs"); // the fallback could not run after all
        Assert.Equal("OperateStairs", _diagnostics.Snapshot().DroppedCall?.ServiceId);

        slot.Dispose();
        await _eventLog.DisposeAsync();
        var dropped = File.ReadAllLines(_eventLog.Path).Where(line => line.Contains("\"gsx-call-dropped\"", StringComparison.Ordinal)).ToList();
        Assert.Contains("\"consecutive\":1", Assert.Single(dropped), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DroppedCallView_IsRetired_ByTheNextConfirmedCall()
    {
        using var slot = CreateSlot();
        var dropped = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        await slot.TryDispatchAsync(new GsxTriggerRequest("GPU", "test") { ConfirmWindow = ShortWindow, OnResolved = dropped.SetResult });
        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(dropped));
        Assert.NotNull(_diagnostics.Snapshot().DroppedCall);

        var confirmed = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        await slot.TryDispatchAsync(new GsxTriggerRequest("Boarding", "test") { ConfirmWindow = TimeSpan.FromSeconds(5), OnResolved = confirmed.SetResult });
        SeedService("Boarding", "requested");
        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(confirmed));

        Assert.Null(_diagnostics.Snapshot().DroppedCall);
    }

    [Fact]
    public async Task RetriedTrigger_ConfirmedOnSecondAttempt_ResolvesConfirmed()
    {
        using var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmAfterSecondSend = false;
        _api
            .Setup(a => a.SendCommandAsync("service.trigger", It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .Callback((string _, JsonObject? args, CancellationToken _) =>
            {
                lock (_sentServices)
                {
                    _sentServices.Add((string?)args?["service"] ?? "");
                    if (_sentServices.Count == 2 && !confirmAfterSecondSend)
                    {
                        confirmAfterSecondSend = true;
                        SeedService("GPU", "requested");
                    }
                }
            })
            .ReturnsAsync(() => _sendResult);

        await slot.TryDispatchAsync(new GsxTriggerRequest("GPU", "test")
        {
            ConfirmWindow = ShortWindow,
            RetryOnce = true,
            OnResolved = tcs.SetResult,
        });

        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(tcs));
        Assert.Equal(["GPU", "GPU"], _sentServices);
    }

    // ---- De-icing: the LVAR is the second witness (EFHK 2026-12-11) ----

    private void SetDeiceLvar(int state)
        => _diagnostics.UpdateDeiceLvars(new GsxDeiceLvarView(DateTimeOffset.UtcNow, state, state.ToString(), 0));

    [Fact]
    public async Task DeIce_LvarReachesRequested_ServicesUnchanged_Confirmed_NoRetry_NoDrop()
    {
        // 02:36:30Z trigger DeIce; 02:36:32Z the LVAR 0 -> 4 Requested; /services kept DeIce
        // "available" until 02:40:48Z. The app retried at 02:36:40Z and called it dropped.
        using var slot = CreateSlot();
        SeedService("DeIce", "available");
        SetDeiceLvar(0);
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("DeIce", "command")
        {
            ConfirmWindow = TimeSpan.FromSeconds(5),
            RetryOnce = true,
            OnResolved = tcs.SetResult,
        });
        SetDeiceLvar(4);

        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(tcs));
        Assert.Equal(["DeIce"], _sentServices);
        Assert.Null(_diagnostics.Snapshot().DroppedCall);
        Assert.Null(slot.InFlightServiceId);
    }

    [Fact]
    public async Task DeIce_NeitherWitnessMoves_RetriesOnce_ThenDropped_AsBefore()
    {
        using var slot = CreateSlot();
        SeedService("DeIce", "available");
        SetDeiceLvar(0);
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("DeIce", "command")
        {
            ConfirmWindow = ShortWindow,
            RetryOnce = true,
            OnResolved = tcs.SetResult,
        });

        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(tcs));
        Assert.Equal(["DeIce", "DeIce"], _sentServices);
        Assert.Equal("DeIce", _diagnostics.Snapshot().DroppedCall?.ServiceId);
    }

    [Fact]
    public async Task DeIce_AnOldCompletedState_DoesNotConfirmANewCall()
    {
        // State 6 of the treatment before stands for about 50 s (02:40:08Z - 02:40:58Z): it
        // was reached before this send, so it says nothing about this call.
        using var slot = CreateSlot();
        _diagnostics.UpdateDeiceLvars(new GsxDeiceLvarView(DateTimeOffset.UtcNow.AddSeconds(-30), 6, "6", 3));
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("DeIce", "command")
        {
            ConfirmWindow = ShortWindow,
            OnResolved = tcs.SetResult,
        });

        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(tcs));
    }

    [Fact]
    public async Task DeIce_LvarLeftRestWithoutAConfirmingState_IsNotRetried()
    {
        using var slot = CreateSlot();
        SetDeiceLvar(0);
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("DeIce", "command")
        {
            ConfirmWindow = ShortWindow,
            RetryOnce = true,
            OnResolved = tcs.SetResult,
        });
        SetDeiceLvar(3); // bypassed: GSX took the call some way - a retry can only disturb it

        Assert.Equal(GsxTriggerResolution.Dropped, await WaitForResolutionAsync(tcs));
        Assert.Equal(["DeIce"], _sentServices);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task DeIce_AlreadyInHand_IsNotSentAgain(int lvarState)
    {
        using var slot = CreateSlot();
        _diagnostics.UpdateDeiceLvars(new GsxDeiceLvarView(DateTimeOffset.UtcNow.AddMinutes(-1), lvarState, lvarState.ToString(), 3));
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        var dispatch = await slot.TryDispatchAsync(new GsxTriggerRequest("DeIce", "command") { OnResolved = tcs.SetResult });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, dispatch.Status);
        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(tcs));
        Assert.Empty(_sentServices);
        Assert.Null(slot.InFlightServiceId);
    }

    [Fact]
    public async Task ServiceInProgressMenu_AfterTheCall_IsGsxsConfirmation_NoRetry()
    {
        // 02:36:41Z, after the second trigger: /menu {"title":"Service in progress",
        // "entries":["Complete now","Abort service","Back"]}. A further trigger opens it again.
        using var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);

        await slot.TryDispatchAsync(new GsxTriggerRequest("GPU", "test")
        {
            ConfirmWindow = ShortWindow,
            RetryOnce = true,
            OnResolved = tcs.SetResult,
        });
        _mirror.ApplyState("menu", new JsonObject
        {
            ["title"] = "Service in progress",
            ["entries"] = new JsonArray("Complete now", "Abort service", "Back"),
        });
        _mirror.ApplyState("menuShown", JsonValue.Create(true));

        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(tcs));
        Assert.Equal(["GPU"], _sentServices);
        Assert.Null(_diagnostics.Snapshot().DroppedCall);
    }

    [Fact]
    public async Task NoConfirmSend_HoldsTheSlotForSpacing_ThenFrees()
    {
        using var slot = CreateSlot();

        var dispatch = await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateStairs", "test") { NoConfirm = true });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, dispatch.Status);
        // Occupied during the spacing interval — a back-to-back second toggle is refused,
        // which is the fix for the zero-spacing jetway+stairs removal pair.
        Assert.Equal("OperateStairs", slot.InFlightServiceId);
        var second = await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateJetways", "test") { NoConfirm = true, SlotWait = TimeSpan.Zero });
        Assert.Equal(GsxTriggerDispatchStatus.Busy, second.Status);

        // The spacing wait (2 s) then frees the slot on its own.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (slot.InFlightServiceId is not null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        Assert.Null(slot.InFlightServiceId);
    }

    [Fact]
    public async Task SlotWait_OutlastsTheHolder_AndDispatches()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "test")
        {
            ConfirmWindow = ShortWindow, // drops ~300 ms in, freeing the slot
        });

        var second = await slot.TryDispatchAsync(new GsxTriggerRequest("Catering", "test")
        {
            SlotWait = TimeSpan.FromSeconds(8),
            ConfirmWindow = TimeSpan.FromSeconds(5),
        });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, second.Status);
        Assert.Equal(["Refueling", "Catering"], _sentServices);
    }

    /// <summary>Issue #157 (EFHK 2026-10-04): "confirm fuel" let the sequencer send Refueling,
    /// then the command's own request waited for the slot and sent Refueling a second time
    /// the moment GSX confirmed the first. A request for the service in flight answers Busy
    /// at once — it never waits to send the same service again.</summary>
    [Fact]
    public async Task SameServiceWhileInFlight_IsBusyAtOnce_AndNeverSentTwice()
    {
        using var slot = CreateSlot();
        var tcs = new TaskCompletionSource<GsxTriggerResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "sequencer")
        {
            ConfirmWindow = TimeSpan.FromSeconds(5),
            SlotWait = TimeSpan.Zero,
            OnResolved = tcs.SetResult,
        });

        var started = DateTimeOffset.UtcNow;
        var second = await slot.TryDispatchAsync(
            new GsxTriggerRequest("refueling", "command") { RetryOnce = true, SlotWait = TimeSpan.FromSeconds(8) });

        Assert.Equal(GsxTriggerDispatchStatus.Busy, second.Status);
        Assert.Equal("Refueling", second.BusyServiceId);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(2), "the duplicate must not wait for the slot");

        // GSX confirms the first call: nothing is waiting to re-send.
        SeedService("Refueling", "requested");
        Assert.Equal(GsxTriggerResolution.Confirmed, await WaitForResolutionAsync(tcs));
        await Task.Delay(700);
        Assert.Equal(["Refueling"], _sentServices);
    }

    /// <summary>A toggle send (NoConfirm) keeps the slot wait: a retraction that follows a
    /// connect of the same service is a real second call.</summary>
    [Fact]
    public async Task ToggleSend_ForTheServiceInFlight_StillWaitsForTheSlot()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(new GsxTriggerRequest("OperateJetways", "connect")
        {
            ConfirmWindow = ShortWindow, // drops ~300 ms in, freeing the slot
        });

        var removal = await slot.TryDispatchAsync(new GsxTriggerRequest("OperateJetways", "removal")
        {
            NoConfirm = true,
            SlotWait = TimeSpan.FromSeconds(8),
        });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, removal.Status);
        Assert.Equal(["OperateJetways", "OperateJetways"], _sentServices);
    }

    [Fact]
    public async Task Reset_ClearsTheInFlightTrigger_AndItsWatcherNeverResolves()
    {
        using var slot = CreateSlot();
        var resolved = false;
        await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "test")
        {
            ConfirmWindow = TimeSpan.FromSeconds(5),
            OnResolved = _ => resolved = true,
        });

        slot.Reset("arrival cycle boundary");

        Assert.Null(slot.InFlightServiceId);
        SeedService("Refueling", "requested");
        await Task.Delay(1200); // two watcher polls — it must have exited, not confirmed
        Assert.False(resolved);
        Assert.False(_lifecycle.IsPending("Refueling"));
    }

    [Fact]
    public async Task ChangedEvent_FiresOnDispatchOutcomes()
    {
        using var slot = CreateSlot();
        var changes = 0;
        slot.Changed += () => Interlocked.Increment(ref changes);
        _sendResult = new(false, "timeout", null, null);

        await slot.TryDispatchAsync(new GsxTriggerRequest("Refueling", "test"));

        Assert.True(changes >= 1);
    }

    private static async Task WaitForFreeSlotAsync(GsxTriggerSlot slot)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (slot.InFlightServiceId is not null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        Assert.Null(slot.InFlightServiceId);
    }

    /// <summary>Issue #225: the jetway/stairs retraction is a NoConfirm toggle with four senders
    /// (beacon sequence, on-final hook, stairs-after-departure, the crew). A second toggle for
    /// the same service while the first is still inside its spacing would re-connect what the
    /// first just retracted — it is refused at once, like the watched duplicate of #157.</summary>
    [Fact]
    public async Task SameToggleInsideSpacing_IsBusyAtOnce_AndNeverSentTwice()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateJetways", "jetway/stairs removal") { NoConfirm = true });

        var started = DateTimeOffset.UtcNow;
        var second = await slot.TryDispatchAsync(
            new GsxTriggerRequest("operatejetways", "jetway/stairs removal")
            {
                NoConfirm = true,
                SlotWait = TimeSpan.FromSeconds(8),
            });

        Assert.Equal(GsxTriggerDispatchStatus.Busy, second.Status);
        Assert.Equal("OperateJetways", second.BusyServiceId);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(1.5), "the duplicate toggle must not wait for the slot");
        Assert.Equal(["OperateJetways"], _sentServices);
    }

    /// <summary>Once the spacing has run, the same toggle is a genuine second call again (the
    /// latch that stops a same-cycle repeat lives in the jetway service, not here).</summary>
    [Fact]
    public async Task SameToggleAfterSpacing_IsSentAgain()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateJetways", "jetway/stairs removal") { NoConfirm = true });
        await WaitForFreeSlotAsync(slot);

        var second = await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateJetways", "jetway/stairs removal") { NoConfirm = true, SlotWait = TimeSpan.Zero });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, second.Status);
        Assert.Equal(["OperateJetways", "OperateJetways"], _sentServices);
    }

    /// <summary>A different toggle behind a toggle is the jetway+stairs pair: it waits out the
    /// spacing and goes.</summary>
    [Fact]
    public async Task DifferentToggleInsideSpacing_WaitsForTheSlot_ThenSends()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateJetways", "jetway/stairs removal") { NoConfirm = true });

        var second = await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateStairs", "jetway/stairs removal")
            {
                NoConfirm = true,
                SlotWait = TimeSpan.FromSeconds(8),
            });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, second.Status);
        Assert.Equal(["OperateJetways", "OperateStairs"], _sentServices);
    }

    /// <summary>The mixed pair the other way round: a watched connect behind the same service's
    /// toggle is a real second call and keeps the wait (the #157 guard is watched-behind-watched
    /// only; the #225 guard is toggle-behind-toggle only).</summary>
    [Fact]
    public async Task WatchedSend_BehindTheSameToggle_StillWaitsForTheSlot()
    {
        using var slot = CreateSlot();
        await slot.TryDispatchAsync(
            new GsxTriggerRequest("OperateJetways", "jetway/stairs removal") { NoConfirm = true });

        var connect = await slot.TryDispatchAsync(new GsxTriggerRequest("OperateJetways", "jetway/stairs connect")
        {
            ConfirmWindow = TimeSpan.FromSeconds(5),
            SlotWait = TimeSpan.FromSeconds(8),
        });

        Assert.Equal(GsxTriggerDispatchStatus.Dispatched, connect.Status);
        Assert.Equal(["OperateJetways", "OperateJetways"], _sentServices);
    }
}
