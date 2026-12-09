using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>Whether this stand has a jetway, and which source said so.</summary>
/// <param name="Exists">A jetway can be operated here.</param>
/// <param name="Source">For the decision log: what the answer was read from.</param>
internal readonly record struct GsxJetwayPresenceResult(bool Exists, string Source);

/// <summary>
/// "Is there a jetway at this stand?" — one rule for the three modules that ask (the
/// jetway/stairs connect, the PCA "only at a jetway stand" mode, the crew's jetway call).
/// <para>The Remote API's service list answers first: an <c>OperateJetways</c> entry GSX marks
/// not available (service state 2, GSX manual 4.1.2 p.106; App. A p.291) is no jetway, any
/// other known state is a jetway. <c>L:FSDT_GSX_JETWAY</c> is read only when the list has no
/// usable entry.</para>
/// <para>History: until 2026-12-09 the LVAR alone decided (2 = no jetway), from the live GSX 4
/// session of 2026-08-02 — a remote stand read jetway=2 while the list still offered a
/// (non-functional) OperateJetways. On 2026-12-08 21:26Z at EGLL 546R (rc.12) the LVAR was the
/// stale one: it read 2 at a stand with a jetway, stairs were called, GSX did not pick them
/// up for 20 s, and the OperateJetways fallback connected at once (at 544L the LVAR read 1,
/// correctly). The 2026-08-02 case is still covered: an OperateJetways that does nothing is
/// dropped after the connect window and the stairs are called.</para>
/// </summary>
internal static class GsxJetwayPresence
{
    /// <summary>L:FSDT_GSX_JETWAY value meaning "no jetway at this position".</summary>
    internal const int LvarNotPresent = 2;

    internal static GsxJetwayPresenceResult Read(IReadOnlyDictionary<string, GsxServiceInfo> services, int jetwayLvar)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.TryGetValue(GsxServiceIds.OperateJetways, out var jetway) && jetway.State != GsxServiceState.Unknown)
        {
            return jetway.State == GsxServiceState.NotAvailable
                ? new(false, $"GSX lists OperateJetways as not available; jetway LVAR={jetwayLvar}")
                : new(true, $"GSX lists OperateJetways as {jetway.SemanticState}; jetway LVAR={jetwayLvar}{(jetwayLvar == LvarNotPresent ? " ignored" : "")}");
        }

        return jetwayLvar == LvarNotPresent
            ? new(false, $"jetway LVAR={jetwayLvar}, no OperateJetways state from GSX")
            : new(true, $"jetway LVAR={jetwayLvar}, no OperateJetways state from GSX");
    }
}
