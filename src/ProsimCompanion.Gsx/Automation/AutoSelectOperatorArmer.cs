using System.Text.Json.Nodes;

namespace ProsimCompanion.Gsx.Automation;

/// <summary>
/// Locked decision 7: <c>handler.set autoSelectOperator</c> once per gate session (gate
/// context + startup sid), feature-detected via the <c>handlerSet</c> capability. Moved out
/// of <see cref="GsxAutomationService"/> so the latch is testable without the shell.
/// <para>GSX manual audit 2026-12-08 (finding GSX-A02): the gate-context key can come from
/// the top-level <c>/parking</c> string while <c>handlerData.gate</c> is still null, and GSX
/// then refuses the write with <c>no_context</c> — "wait until handlerData.gate is non-null"
/// (GSX manual 4.1.2 p.278 §8.15). The latch was set before the send, so that refusal was
/// never retried in the gate session. Now the write waits for
/// <see cref="Mirror.GsxStateMirror.HasHandlerGate"/>, and a <c>no_context</c> answer frees
/// the latch for the next <c>handlerData</c> update. Every other outcome keeps it: no retry
/// loop on <c>not_writable</c>, <c>bad_value</c> or a timeout.</para>
/// </summary>
internal sealed class AutoSelectOperatorArmer
{
    internal const string DecisionAction = "autoSelectOperator";
    private const string NoContextCode = "no_context";

    private readonly IGsxRemoteApi _api;
    private readonly IGsxDecisionLog _decisions;
    private readonly object _gate = new();
    private string? _armedId;

    public AutoSelectOperatorArmer(IGsxRemoteApi api, IGsxDecisionLog decisions)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(decisions);

        _api = api;
        _decisions = decisions;
    }

    /// <summary>One attempt, called on every <c>handlerData</c> mirror update. Sends at most
    /// one <c>handler.set</c> per gate session unless GSX answered <c>no_context</c>.</summary>
    /// <param name="enabled"><c>gsx.autoSelectOperator</c>.</param>
    public async Task ArmAsync(bool enabled)
    {
        if (!enabled
            || _api.Readiness != GsxReadiness.Ready
            || !_api.HasCapability("handlerSet"))
        {
            return;
        }

        var mirror = _api.Mirror;
        var gateContext = mirror.GateContextKey;
        if (gateContext is null || !mirror.HasHandlerGate)
        {
            return;
        }

        var sessionId = $"{gateContext}|{mirror.StartupSid}";
        lock (_gate)
        {
            if (string.Equals(sessionId, _armedId, StringComparison.Ordinal))
            {
                return;
            }

            // Latch first: a second handlerData patch during the send must not send again.
            _armedId = sessionId;
        }

        var result = await _api.SendCommandAsync("handler.set", new JsonObject
        {
            ["target"] = "gate",
            ["name"] = "autoSelectOperator",
            ["value"] = true,
        }).ConfigureAwait(false);

        if (result.Ok)
        {
            _decisions.Record(DecisionAction, $"armed for gate session {sessionId}");
            return;
        }

        if (string.Equals(result.Code, NoContextCode, StringComparison.Ordinal))
        {
            lock (_gate)
            {
                if (string.Equals(_armedId, sessionId, StringComparison.Ordinal))
                {
                    _armedId = null;
                }
            }

            _decisions.Record(DecisionAction, "GSX has no gate context yet (no_context); will retry when the gate loads");
            return;
        }

        _decisions.Record(DecisionAction, $"write failed ({result.Code}); operator menu handler remains the fallback");
    }
}
