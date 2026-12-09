using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// Jetway or stairs at the stand (2026-12-08 21:26Z, EGLL 546R on rc.12): L:FSDT_GSX_JETWAY
/// read 2 at a stand with a jetway, the stairs were called and not picked up for 20 s, the FO
/// announced the dropped call, and the OperateJetways fallback connected at once. GSX's own
/// service list now decides, the LVAR only without it, and a drop the fallback answers is a
/// decision — not a dropped call.
/// </summary>
public sealed class GsxJetwayStairsConnectTests : IDisposable
{
    private const string Jetway = GsxServiceIds.OperateJetways;
    private const string Stairs = GsxServiceIds.OperateStairs;

    private readonly FakeGsxRemoteApi _api = new();
    private readonly TableSimVars _simVars = new();
    private readonly Mock<IGsxTriggerSlot> _slot = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly List<GsxTriggerRequest> _requests = [];
    private readonly GsxJetwayStairsService _service;

    public GsxJetwayStairsConnectTests()
    {
        _slot
            .Setup(s => s.TryDispatchAsync(It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()))
            .Callback((GsxTriggerRequest request, CancellationToken _) => _requests.Add(request))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Dispatched));
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions { AutoConnectJetwayOrStairs = true });
        _service = new GsxJetwayStairsService(
            _api, _slot.Object, _simVars, _signals, options.Object, _diagnostics, NullLogger<GsxJetwayStairsService>.Instance);
        _api.Mirror.ApplyState("parking", JsonValue.Create("Stand 546R"));
    }

    public void Dispose() => _service.Dispose();

    private void Services(params (string Id, string State)[] services)
        => _api.Mirror.ApplyState("services", new JsonArray(
            [.. services.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = s.State, ["canTrigger"] = true })]));

    private void JetwayLvar(double value) => _simVars.Push(GsxLvarNames.Jetway.Name, value);

    private void AssertDecided(string text)
        => Assert.Contains(_diagnostics.Snapshot().RecentDecisions, d => d.Reason.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void GsxSaysTheJetwayIsCallable_AStaleLvarOf2IsIgnored_TheJetwayIsCalled()
    {
        Services((Jetway, "available"), (Stairs, "available"));
        JetwayLvar(2);

        Assert.Equal(GsxPrepStatus.Pending, _service.RunStep());

        Assert.Equal(Jetway, Assert.Single(_requests).ServiceId);
        AssertDecided("GSX lists OperateJetways as available; jetway LVAR=2 ignored");
    }

    [Fact]
    public void GsxHasNoJetwayEntry_TheLvarOf2Decides_TheStairsAreCalled()
    {
        Services((Stairs, "available"));
        JetwayLvar(2);

        Assert.Equal(GsxPrepStatus.Pending, _service.RunStep());

        Assert.Equal(Stairs, Assert.Single(_requests).ServiceId);
        AssertDecided("no jetway at this stand — jetway LVAR=2, no OperateJetways state from GSX");
    }

    [Fact]
    public void GsxSaysTheJetwayIsNotAvailable_TheStairsAreCalled_WhateverTheLvarReads()
    {
        Services((Jetway, "unavailable"), (Stairs, "available"));
        JetwayLvar(1);

        _service.RunStep();

        Assert.Equal(Stairs, Assert.Single(_requests).ServiceId);
        AssertDecided("GSX lists OperateJetways as not available");
    }

    [Fact]
    public void TheFirstCallIsDropped_TheFallbackConnects_NoDroppedCallIsReported()
    {
        Services((Jetway, "available"), (Stairs, "available"));
        _service.RunStep();
        var first = Assert.Single(_requests);
        Assert.True(first.SenderHandlesDrop); // the slot keeps this drop quiet: a fallback is callable

        first.OnResolved!(GsxTriggerResolution.Dropped);

        Assert.Equal([Jetway, Stairs], _requests.Select(r => r.ServiceId));
        Assert.False(_requests[1].SenderHandlesDrop); // the fallback's own drop is a real one
        _requests[1].OnResolved!(GsxTriggerResolution.Confirmed);

        AssertDecided("OperateStairs responding — connected by the fallback; the OperateJetways call is abandoned (no dropped-call advisory)");
        _slot.Verify(s => s.ReportDroppedCall(It.IsAny<string>()), Times.Never);
        Assert.Equal(GsxPrepStatus.Done, _service.RunStep());
    }

    [Fact]
    public void TheFirstCallIsDropped_AndTheFallbackIsGoneByThen_TheDropIsReportedAfterAll()
    {
        Services((Jetway, "available"), (Stairs, "available"));
        _service.RunStep();
        Services((Jetway, "available"), (Stairs, "unavailable"));

        _requests[0].OnResolved!(GsxTriggerResolution.Dropped);

        Assert.Single(_requests);
        _slot.Verify(s => s.ReportDroppedCall(Jetway), Times.Once);
    }

    [Fact]
    public void NoFallbackBehindTheCall_TheSlotReportsTheDropItself()
    {
        Services((Jetway, "unavailable"), (Stairs, "available"));

        _service.RunStep();

        Assert.False(Assert.Single(_requests).SenderHandlesDrop);
        _requests[0].OnResolved!(GsxTriggerResolution.Dropped);
        _slot.Verify(s => s.ReportDroppedCall(It.IsAny<string>()), Times.Never); // the slot already did
    }

    [Theory]
    [InlineData("available", 2, true)]
    [InlineData("requested", 2, true)]
    [InlineData("performing", 0, true)]
    [InlineData("completed", 2, true)]
    [InlineData("bypassed", 2, true)]
    [InlineData("unavailable", 1, false)]
    [InlineData("unavailable", 2, false)]
    [InlineData("something-new", 2, false)] // a state we cannot read is no answer: the LVAR decides
    [InlineData("something-new", 1, true)]
    [InlineData(null, 2, false)]            // no OperateJetways entry at all
    [InlineData(null, 0, true)]
    public void Presence_TheServiceListFirst_TheLvarOnlyWithoutIt(string? jetwayState, int lvar, bool exists)
    {
        var services = new Dictionary<string, GsxServiceInfo>(StringComparer.OrdinalIgnoreCase);
        if (jetwayState is not null)
        {
            services[Jetway] = new GsxServiceInfo(Jetway, Jetway, jetwayState, GsxServiceStateMapper.Map(jetwayState), true, false, null, null);
        }

        Assert.Equal(exists, GsxJetwayPresence.Read(services, lvar).Exists);
    }
}
