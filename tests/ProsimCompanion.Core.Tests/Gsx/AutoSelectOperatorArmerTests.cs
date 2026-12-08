using System.Text.Json.Nodes;
using Moq;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>GSX manual audit 2026-12-08, finding GSX-A02: the operator auto-select waits for
/// GSX's own gate context and is sent again after a <c>no_context</c> answer (GSX manual 4.1.2
/// p.278 §8.15).</summary>
public sealed class AutoSelectOperatorArmerTests
{
    private const string GateData = """{ "airport": { "icao": "LKPR" }, "gate": { "uiName": "Gate C 29" } }""";

    private readonly GsxStateMirror _mirror = new();
    private readonly Mock<IGsxRemoteApi> _api = new();
    private readonly Mock<IGsxDecisionLog> _decisions = new();
    private readonly Queue<GsxCommandResult> _answers = new();
    private readonly List<(string Verb, string Args)> _sent = [];
    private readonly List<string> _reasons = [];
    private readonly AutoSelectOperatorArmer _armer;

    public AutoSelectOperatorArmerTests()
    {
        _api.SetupGet(a => a.Mirror).Returns(_mirror);
        _api.SetupGet(a => a.Readiness).Returns(GsxReadiness.Ready);
        _api.Setup(a => a.HasCapability("handlerSet")).Returns(true);
        _api.Setup(a => a.SendCommandAsync(It.IsAny<string>(), It.IsAny<JsonObject?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string verb, JsonObject? args, CancellationToken _) =>
            {
                _sent.Add((verb, args?.ToJsonString() ?? ""));
                return _answers.Count > 0 ? _answers.Dequeue() : Ok();
            });
        _decisions.Setup(d => d.Record(AutoSelectOperatorArmer.DecisionAction, It.IsAny<string>()))
            .Callback((string _, string reason) => _reasons.Add(reason));

        _armer = new AutoSelectOperatorArmer(_api.Object, _decisions.Object);
    }

    private static GsxCommandResult Ok() => new(true, "ok", null, null);

    private void HandlerData(string json) => _mirror.ApplyState("handlerData", JsonNode.Parse(json));

    [Fact]
    public async Task GateKeyFromParkingOnly_HandlerGateNull_SendsNothing()
    {
        _mirror.ApplyState("parking", JsonNode.Parse("\"Gate C 29\""));
        HandlerData("""{ "airport": { "icao": "LKPR" }, "gate": null }""");

        await _armer.ArmAsync(enabled: true);

        Assert.Empty(_sent);
        Assert.Empty(_reasons);
    }

    [Fact]
    public async Task HandlerGatePresent_SendsOnce_ThenNothingForTheSameGateSession()
    {
        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": 123456 }"""));
        HandlerData(GateData);

        await _armer.ArmAsync(enabled: true);
        HandlerData(GateData); // a second handlerData update, same gate session
        await _armer.ArmAsync(enabled: true);

        var sent = Assert.Single(_sent);
        Assert.Equal("handler.set", sent.Verb);
        Assert.Equal("""{"target":"gate","name":"autoSelectOperator","value":true}""", sent.Args);
        Assert.Equal(["armed for gate session Gate C 29|123456"], _reasons);
    }

    [Fact]
    public async Task NoContext_IsRetriedOnTheNextUpdate_AndASuccessLatches()
    {
        _answers.Enqueue(GsxCommandResult.Synthetic("no_context"));
        HandlerData(GateData);

        await _armer.ArmAsync(enabled: true);
        await _armer.ArmAsync(enabled: true); // next handlerData update: sent again, ok
        await _armer.ArmAsync(enabled: true); // latched now

        Assert.Equal(2, _sent.Count);
        Assert.Equal(2, _reasons.Count);
        Assert.Contains("no_context", _reasons[0], StringComparison.Ordinal);
        Assert.Contains("will retry", _reasons[0], StringComparison.Ordinal);
        Assert.StartsWith("armed for gate session Gate C 29|", _reasons[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not_writable")]
    [InlineData("bad_value")]
    [InlineData("timeout")]
    public async Task OtherFailures_AreNotRetried(string code)
    {
        _answers.Enqueue(GsxCommandResult.Synthetic(code));
        HandlerData(GateData);

        await _armer.ArmAsync(enabled: true);
        await _armer.ArmAsync(enabled: true);

        Assert.Single(_sent);
        Assert.Equal([$"write failed ({code}); operator menu handler remains the fallback"], _reasons);
    }

    [Fact]
    public async Task ANewGateSession_SendsAgain()
    {
        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": 123456 }"""));
        HandlerData(GateData);
        await _armer.ArmAsync(enabled: true);

        _mirror.ApplyState("startup", JsonNode.Parse("""{ "sid": 654321 }""")); // Couatl restart
        await _armer.ArmAsync(enabled: true);

        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task Disabled_NotReady_OrNoCapability_SendsNothing()
    {
        HandlerData(GateData);

        await _armer.ArmAsync(enabled: false);

        _api.SetupGet(a => a.Readiness).Returns(GsxReadiness.ConnectedGsxNotRunning);
        await _armer.ArmAsync(enabled: true);

        _api.SetupGet(a => a.Readiness).Returns(GsxReadiness.Ready);
        _api.Setup(a => a.HasCapability("handlerSet")).Returns(false);
        await _armer.ArmAsync(enabled: true);

        Assert.Empty(_sent);
    }
}
