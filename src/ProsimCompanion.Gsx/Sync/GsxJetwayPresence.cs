using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>Whether this stand has a jetway, and which source said so.</summary>
/// <param name="Exists">A jetway can be operated here.</param>
/// <param name="Source">For the decision log: what the answer was read from.</param>
/// <param name="Rule">Which rule decided: <c>connected</c>, <c>services</c>, <c>menu</c>,
/// <c>scenery</c>, <c>scenery+lvar</c> or <c>lvar</c>.</param>
public readonly record struct GsxJetwayPresenceResult(bool Exists, string Source, string Rule = "");

/// <summary>What the scenery knows about a jetway at a stand.</summary>
/// <param name="HasJetway">True/false when the scenery answers; null when it does not.</param>
/// <param name="Detail">For the decision log.</param>
public readonly record struct GsxJetwaySceneryVerdict(bool? HasJetway, string Detail);

/// <summary>
/// "Is there a jetway at this stand?" — one rule for the modules that ask (the jetway/stairs
/// connect, the doors, the PCA "only at a jetway stand" mode, the crew's jetway call).
/// <para>The order (owner decision 2026-12-12):</para>
/// <list type="number">
/// <item>The Remote API's service list marks <c>OperateJetways</c> not available (service
/// state 2, GSX manual 4.1.2 p.106; App. A p.291): no jetway.</item>
/// <item>GSX's own menu at this stand, when it was seen: "No Jetways here" is no jetway, an
/// "Operate Jetways" entry is a jetway.</item>
/// <item>The scenery (profile <c>hasjetway</c>, the sim's JETWAY records): a jetway at the
/// stand is a jetway, whatever the LVAR reads. No jetway at the stand - or none at the whole
/// airport - counts only together with <c>L:FSDT_GSX_JETWAY</c> = 2: two witnesses, because
/// a scenery can draw its jetways without a JETWAY record.</item>
/// <item>The service list with any other known state: a jetway (the LVAR is ignored).</item>
/// <item><c>L:FSDT_GSX_JETWAY</c>: 2 = no jetway.</item>
/// </list>
/// <para>History: until 2026-12-09 the LVAR alone decided (2 = no jetway), from the live GSX 4
/// session of 2026-08-02 — a remote stand read jetway=2 while the list still offered a
/// (non-functional) OperateJetways. On 2026-12-08 21:26Z at EGLL 546R (rc.12) the LVAR was the
/// stale one: it read 2 at a stand with a jetway, stairs were called, GSX did not pick them
/// up for 20 s, and the OperateJetways fallback connected at once (at 544L the LVAR read 1,
/// correctly) - so the list won over the LVAR. On 2026-12-11 06:15:35Z at LGTS Gate 10B
/// (rc.15) the list was the wrong one: "GSX lists OperateJetways as available; jetway LVAR=2
/// ignored", OperateJetways was triggered at a stand whose menu reads "No Jetways here", GSX
/// brought stairs and the front door stayed closed. The scenery separates the two: EGLL has
/// 142 jetway records (546R is one), LGTS has none.</para>
/// </summary>
internal static class GsxJetwayPresence
{
    /// <summary>L:FSDT_GSX_JETWAY value meaning "no jetway at this position".</summary>
    internal const int LvarNotPresent = 2;

    /// <summary>GSX's menu entry at a stand without a jetway (LGTS 2026-12-11 06:25:40Z, page
    /// 'Activate Services at LGTS/Makedonia').</summary>
    internal const string NoJetwaysMenuEntry = "No Jetways here";

    internal static GsxJetwayPresenceResult Read(IReadOnlyDictionary<string, GsxServiceInfo> services, int jetwayLvar)
        => Read(services, jetwayLvar, menuSaysJetway: null, scenery: default);

    internal static GsxJetwayPresenceResult Read(
        IReadOnlyDictionary<string, GsxServiceInfo> services,
        int jetwayLvar,
        bool? menuSaysJetway,
        GsxJetwaySceneryVerdict scenery)
    {
        ArgumentNullException.ThrowIfNull(services);

        var listed = services.TryGetValue(GsxServiceIds.OperateJetways, out var jetway) && jetway.State != GsxServiceState.Unknown;
        if (listed && jetway!.State == GsxServiceState.NotAvailable)
        {
            return new(false, $"GSX lists OperateJetways as not available; jetway LVAR={jetwayLvar}", "services");
        }

        if (menuSaysJetway is { } menu)
        {
            return menu
                ? new(true, $"GSX's menu offers the jetway here; jetway LVAR={jetwayLvar}", "menu")
                : new(false, $"GSX's menu reads '{NoJetwaysMenuEntry}'; jetway LVAR={jetwayLvar}", "menu");
        }

        if (scenery.HasJetway == true)
        {
            return new(true, $"{scenery.Detail}; jetway LVAR={jetwayLvar}{(jetwayLvar == LvarNotPresent ? " ignored" : "")}", "scenery");
        }

        if (scenery.HasJetway == false && jetwayLvar == LvarNotPresent)
        {
            return new(
                false,
                $"{scenery.Detail} and jetway LVAR={jetwayLvar}{(listed ? $"; GSX's list ({jetway!.SemanticState}) ignored" : "")}",
                "scenery+lvar");
        }

        if (listed)
        {
            return new(true, $"GSX lists OperateJetways as {jetway!.SemanticState}; jetway LVAR={jetwayLvar}{(jetwayLvar == LvarNotPresent ? " ignored" : "")}", "services");
        }

        return jetwayLvar == LvarNotPresent
            ? new(false, $"jetway LVAR={jetwayLvar}, no OperateJetways state from GSX", "lvar")
            : new(true, $"jetway LVAR={jetwayLvar}, no OperateJetways state from GSX", "lvar");
    }

    /// <summary>What GSX's menu says about a jetway at the stand: null when the page has
    /// neither entry (a submenu, a question).</summary>
    internal static bool? MenuVerdict(IReadOnlyList<string>? entries)
    {
        if (entries is null)
        {
            return null;
        }

        foreach (var entry in entries)
        {
            var text = entry.Trim();
            if (text.StartsWith("No Jetway", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (text.StartsWith("Operate Jetway", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return null;
    }

    /// <summary>
    /// The scenery's answer for the stand GSX names (<paramref name="gateKey"/>, e.g.
    /// "Terminal 5B (531-548)|Stand 546R"): the stand's own jetway flag when the catalogue has
    /// the stand; else "no jetway" when the sim's facility data answered and not one stand of
    /// the airport has a jetway (LGTS: 55 parkings, 0 jetways - and GSX's "Gate 10B" is not a
    /// scenery stand name there). Unknown otherwise.
    /// </summary>
    internal static GsxJetwaySceneryVerdict SceneryVerdict(AirportParkings? catalogue, string? gateKey)
    {
        if (catalogue is null || catalogue.Parkings.Count == 0 || string.IsNullOrWhiteSpace(gateKey))
        {
            return default;
        }

        var standText = gateKey[(gateKey.LastIndexOf('|') + 1)..].Trim();
        if (ParkingTokenResolver.Resolve(catalogue, standText) is { Confidence: not ParkingMatchConfidence.Ambiguous } match
            && match.Parking.HasJetway is { } atStand)
        {
            return new(atStand, $"the scenery lists {(atStand ? "a jetway" : "no jetway")} at {match.Parking.DisplayName}");
        }

        return catalogue.Sources.HasFlag(ParkingDataSources.Facility) && !catalogue.Parkings.Any(p => p.HasJetway == true)
            ? new(false, $"the scenery lists no jetway at {catalogue.Icao} ({catalogue.Parkings.Count} stands)")
            : default;
    }
}

/// <summary>
/// The evidence for <see cref="GsxJetwayPresence"/> at the stand GSX names now: what GSX's
/// menu said there, what the scenery lists, and a "no jetway" answer once given. The answer
/// is kept for the stand because the witnesses change under our own calls (LGTS 2026-12-11:
/// <c>L:FSDT_GSX_JETWAY</c> read 2 at 06:15:35Z and something else when the stairs docked at
/// 06:17:51Z, after the app's OperateJetways trigger - the doors then saw "a jetway" and
/// left the front door closed). A connected jetway, or GSX's menu offering one, ends it.
/// </summary>
public sealed class GsxJetwayEvidence : IDisposable
{
    private static readonly TimeSpan SceneryLookupTimeout = TimeSpan.FromSeconds(5);

    private readonly IGsxRemoteApi _api;
    private readonly IAirportParkingCatalog? _parkings;
    private readonly ILogger<GsxJetwayEvidence> _logger;
    private readonly object _gate = new();
    private string? _gateKey;
    private bool? _menu;
    private GsxJetwaySceneryVerdict _scenery;
    private bool _settled = true;
    private GsxJetwayPresenceResult? _noJetway;

    public GsxJetwayEvidence(
        IGsxRemoteApi api,
        ILogger<GsxJetwayEvidence> logger,
        IAirportParkingCatalog? parkings = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(logger);
        _api = api;
        _logger = logger;
        _parkings = parkings;
        _api.Mirror.Updated += OnMirrorUpdated;
        _api.Mirror.SidChanged += OnSidChanged;
        Refresh();
    }

    /// <summary>False while the scenery is still being asked about a stand GSX just named
    /// (a few milliseconds with the catalogue cached; 5 s at most).</summary>
    public bool Settled
    {
        get
        {
            Refresh();
            lock (_gate)
            {
                return _settled;
            }
        }
    }

    /// <summary>The answer for the stand GSX names now.</summary>
    public GsxJetwayPresenceResult Read(int jetwayLvar)
    {
        Refresh();
        var services = _api.Mirror.Services;
        lock (_gate)
        {
            // A jetway that is connected is a jetway (the mirror reads a docked jetway as
            // active or completed).
            if (services.GetValueOrDefault(GsxServiceIds.OperateJetways)?.State is GsxServiceState.Active or GsxServiceState.Completed)
            {
                _noJetway = null;
                return new(true, "the jetway is connected", "connected");
            }

            if (_noJetway is { } kept && _menu != true)
            {
                return kept;
            }

            var result = GsxJetwayPresence.Read(services, jetwayLvar, _menu, _scenery);
            _noJetway = result.Exists ? null : result with { Source = result.Source + " (kept for this stand)" };
            return result;
        }
    }

    public void Dispose()
    {
        _api.Mirror.Updated -= OnMirrorUpdated;
        _api.Mirror.SidChanged -= OnSidChanged;
    }

    private void OnSidChanged(string? oldSid, string? newSid)
    {
        lock (_gate)
        {
            _gateKey = null;
            _menu = null;
            _scenery = default;
            _noJetway = null;
            _settled = true;
        }

        Refresh();
    }

    private void OnMirrorUpdated(string entry)
    {
        if (entry is "menu" or "menuShown")
        {
            var mirror = _api.Mirror;
            if (!mirror.MenuShown || mirror.GateContextKey is null || GsxJetwayPresence.MenuVerdict(mirror.Menu?.Entries) is not { } verdict)
            {
                return;
            }

            Refresh();
            lock (_gate)
            {
                _menu = verdict;
                if (verdict)
                {
                    _noJetway = null;
                }
            }

            return;
        }

        Refresh();
    }

    /// <summary>A new stand: the evidence of the last one is dropped and the scenery is asked.</summary>
    private void Refresh()
    {
        var gateKey = _api.Mirror.GateContextKey;
        var icao = _api.Mirror.AirportIcao;
        lock (_gate)
        {
            if (string.Equals(gateKey, _gateKey, StringComparison.Ordinal))
            {
                return;
            }

            _gateKey = gateKey;
            _menu = null;
            _scenery = default;
            _noJetway = null;
            _settled = gateKey is null || _parkings is null || string.IsNullOrWhiteSpace(icao);
            if (_settled)
            {
                return;
            }
        }

        _ = LoadSceneryAsync(gateKey!, icao!);
    }

    private async Task LoadSceneryAsync(string gateKey, string icao)
    {
        GsxJetwaySceneryVerdict verdict = default;
        try
        {
            using var timeout = new CancellationTokenSource(SceneryLookupTimeout);
            var catalogue = await _parkings!.GetAsync(icao, false, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            verdict = GsxJetwayPresence.SceneryVerdict(catalogue, gateKey);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Jetway evidence: the stand catalogue for {Icao} did not answer", icao);
        }

        lock (_gate)
        {
            if (!string.Equals(gateKey, _gateKey, StringComparison.Ordinal))
            {
                return; // GSX names another stand by now
            }

            _scenery = verdict;
            _settled = true;
        }

        _logger.LogInformation(
            "Jetway evidence at {Gate}: {Detail}",
            gateKey, verdict.HasJetway is null ? "the scenery does not say" : verdict.Detail);
    }
}
