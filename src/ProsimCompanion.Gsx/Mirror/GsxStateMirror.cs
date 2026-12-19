using System.Text.Json.Nodes;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Mirror;

/// <summary>
/// Typed mirror of the server-pushed state model. Mutated only from the WebSocket receive path;
/// readers on any thread get immutable snapshots swapped atomically. Every field is optional on
/// the wire — all extraction is null-safe. See docs/integrations/gsx-remote-api.md §4.
/// </summary>
public sealed class GsxStateMirror
{
    private readonly object _gate = new();
    private Dictionary<string, GsxServiceInfo> _services = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised after any state key is applied, with the key name (receive thread).</summary>
    public event Action<string>? Updated;

    /// <summary>Raised for state keys this mirror does not consume (excluding the known
    /// diagnostics-only "message" key) — first-flight telemetry for protocol additions.</summary>
    public event Action<string>? UnknownKeySeen;

    /// <summary>Raised with the text of a message GSX shows on screen ("Catering aborted"),
    /// when it is visible and not empty (receive thread). The lifecycle tracker reads an abort
    /// from it (rc.20, CC); the entry is still not part of <see cref="Updated"/>.</summary>
    public event Action<string>? MessageSeen;

    /// <summary>Raised when startup.sid changes between two non-empty values — the Couatl engine
    /// restarted; all cached context (airport, gate, menus, prepared gate) is invalid.</summary>
    public event Action<string?, string?>? SidChanged;

    public IReadOnlyDictionary<string, GsxServiceInfo> Services
    {
        get
        {
            lock (_gate)
            {
                return _services;
            }
        }
    }

    private string? _topLevelAirportIcao;
    private string? _handlerAirportIcao;
    private string? _parkingName;
    private string? _handlerGateKey;

    public GsxMenuInfo? Menu { get; private set; }

    /// <summary>Authoritative menu open/closed flag — trust this, never a client-side view.</summary>
    public bool MenuShown { get; private set; }

    /// <summary>Loaded airport ICAO. Live GSX 4 pushes it as the top-level <c>/airport</c> key
    /// (smoke-test verified); the handlerData shape remains a fallback.</summary>
    public string? AirportIcao => _topLevelAirportIcao ?? _handlerAirportIcao;

    /// <summary>Airport display name from <c>/airport</c> (e.g. "Heathrow").</summary>
    public string? AirportName { get; private set; }

    public IReadOnlyList<GsxParking> Parkings { get; private set; } = [];

    /// <summary>Stable key for the loaded gate context, or null when none. Live GSX 4 pushes the
    /// current parking as the top-level <c>/parking</c> string
    /// (e.g. "Terminal 5B (531-548)|Stand 546R"); handlerData.gate remains a fallback.</summary>
    public string? GateContextKey => _parkingName ?? _handlerGateKey;

    /// <summary>True when the last <c>handlerData</c> carried a non-null <c>gate</c> object —
    /// GSX's live gate context, the object a <c>handler.set</c> with target <c>gate</c> writes
    /// to. <see cref="GateContextKey"/> can be set without it (from <c>/parking</c> alone), and
    /// GSX then answers <c>no_context</c> (GSX manual 4.1.2 p.278 §8.15).</summary>
    public bool HasHandlerGate { get; private set; }

    public string? StartupSid { get; private set; }

    /// <summary>The SimBrief plan GSX has loaded, from <c>handlerData.simbrief</c> (GSX manual
    /// 4.1.2 p.275-276 §8.13; fields as on p.210); null when GSX reports none — no plan, or no
    /// handlerData yet. Not the top-level <c>simBrief</c> summary, nor the lowercase
    /// <c>simbrief</c> reload status above: neither touches this.</summary>
    public GsxPlanSummary? Plan { get; private set; }

    /// <summary>GSX's SimBrief reload status from the <c>simbrief</c> key (GSX manual 4.1.2
    /// p.273 §8.4): "loaded" or "error"; null until GSX sends the key.</summary>
    public string? SimbriefStatus { get; private set; }

    /// <summary>The error text when <see cref="SimbriefStatus"/> is "error", else empty.</summary>
    public string? SimbriefError { get; private set; }

    /// <summary>The reload generation counter: it goes up each time a SimBrief reload
    /// completes — the confirmation of <c>command.run RELOAD_SIMBRIEF</c>. Null until GSX
    /// sends the key. Not to be confused with the camelCase <c>simBrief</c> key, the
    /// flight-plan summary (p.273 §8.7), which this mirror does not read.</summary>
    public int? SimbriefGen { get; private set; }

    /// <summary>Applies one top-level state key (from a snapshot entry or a coarse patch).
    /// Null value removes the key.</summary>
    public void ApplyState(string key, JsonNode? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        // EXACT case, before the case-insensitive switch: GSX has two keys that differ only in
        // case (manual 4.1.2 p.273 §8.7) — "simbrief" is the reload status {status, error, gen},
        // "simBrief" the flight-plan summary. Read case-insensitively, the summary would wipe
        // the generation counter the reload confirmation waits on.
        if (string.Equals(key, "simbrief", StringComparison.Ordinal))
        {
            var simbrief = value as JsonObject;
            SimbriefStatus = GsxFrame.ReadString(simbrief?["status"]);
            SimbriefError = GsxFrame.ReadString(simbrief?["error"]);
            SimbriefGen = GsxFrame.ReadInt(simbrief?["gen"]);
            Updated?.Invoke(key);
            return;
        }

        switch (key.ToLowerInvariant())
        {
            case "services":
                ApplyServices(value as JsonArray);
                break;
            case "menu":
                Menu = ParseMenu(value as JsonObject);
                break;
            case "menushown":
                MenuShown = GsxFrame.ReadBool(value) ?? false;
                break;
            case "handlerdata":
                ApplyHandlerData(value as JsonObject);
                break;
            case "airport":
                var airport = value as JsonObject;
                _topLevelAirportIcao = GsxFrame.ReadString(airport?["icao"]);
                AirportName = GsxFrame.ReadString(airport?["name"]);
                break;
            case "parking":
                _parkingName = GsxFrame.ReadString(value);
                break;
            case "startup":
                ApplyStartup(value as JsonObject);
                break;
            case "message":
                // Not mirror state: only the text of a visible message goes out (rc.20, CC).
                if (value is JsonObject message
                    && GsxFrame.ReadBool(message["visible"]) != false
                    && GsxFrame.ReadString(message["text"]) is { Length: > 0 } messageText)
                {
                    MessageSeen?.Invoke(messageText);
                }

                return;
            default:
                // Unknown keys are ignored (protocol-1 additive rules) but surfaced for the
                // first-flight log so protocol additions are noticed.
                UnknownKeySeen?.Invoke(key);
                return;
        }

        Updated?.Invoke(key);
    }

    private void ApplyServices(JsonArray? array)
    {
        var services = new Dictionary<string, GsxServiceInfo>(StringComparer.OrdinalIgnoreCase);
        if (array is not null)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject entry)
                {
                    continue;
                }

                var id = GsxFrame.ReadString(entry["id"]);
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var semanticState = GsxFrame.ReadString(entry["state"]);
                services[id] = new GsxServiceInfo(
                    id,
                    GsxFrame.ReadString(entry["displayName"]) ?? id,
                    semanticState,
                    GsxServiceStateMapper.Map(semanticState),
                    GsxFrame.ReadBool(entry["canTrigger"]) ?? false,
                    GsxFrame.ReadBool(entry["waiting"]) ?? false,
                    GsxFrame.ReadString(entry["operator"]),
                    GsxFrame.ReadString(entry["progressText"]));
            }
        }

        lock (_gate)
        {
            _services = services;
        }
    }

    private static GsxMenuInfo? ParseMenu(JsonObject? menu)
    {
        if (menu is null)
        {
            return null;
        }

        var entries = new List<string>();
        if (menu["entries"] is JsonArray entryArray)
        {
            foreach (var entry in entryArray)
            {
                entries.Add(GsxFrame.ReadString(entry) ?? "");
            }
        }

        var disabled = new bool[entries.Count];
        if (menu["disabled"] is JsonArray disabledArray)
        {
            for (var i = 0; i < disabled.Length && i < disabledArray.Count; i++)
            {
                disabled[i] = GsxFrame.ReadBool(disabledArray[i]) ?? false;
            }
        }

        return new GsxMenuInfo(GsxFrame.ReadString(menu["title"]) ?? "", entries, disabled);
    }

    private void ApplyHandlerData(JsonObject? handlerData)
    {
        if (handlerData is null)
        {
            _handlerAirportIcao = null;
            Parkings = [];
            _handlerGateKey = null;
            HasHandlerGate = false;
            Plan = null;
            return;
        }

        var airport = handlerData["airport"] as JsonObject;
        _handlerAirportIcao = GsxFrame.ReadString(airport?["icao"]);

        var parkings = new List<GsxParking>();
        if (airport?["parkings"] is JsonArray parkingArray)
        {
            foreach (var item in parkingArray)
            {
                if (item is not JsonObject parking)
                {
                    continue;
                }

                parkings.Add(new GsxParking(
                    GsxFrame.ReadString(parking["uiName"]),
                    GsxFrame.ReadString(parking["uiGateName"]),
                    GsxFrame.ReadString(parking["bglName"]),
                    GsxFrame.ReadInt(parking["number"]),
                    // Coordinates may arrive as lat/lon or latitude/longitude.
                    GsxFrame.ReadDouble(parking["lat"]) ?? GsxFrame.ReadDouble(parking["latitude"]),
                    GsxFrame.ReadDouble(parking["lon"]) ?? GsxFrame.ReadDouble(parking["longitude"])));
            }
        }
        Parkings = parkings;

        // Field names exactly as the handler proxy's (p.210); every one optional, and a
        // number where a string is expected (flight_number, passengers) is read as its text.
        Plan = handlerData["simbrief"] is JsonObject plan
            ? new GsxPlanSummary(
                GsxFrame.ReadString(plan["callsign"]),
                GsxFrame.ReadString(plan["icao_airline"]),
                GsxFrame.ReadScalarText(plan["flight_number"]),
                GsxFrame.ReadString(plan["originICAO"]),
                GsxFrame.ReadString(plan["destinationICAO"]),
                GsxFrame.ReadInt(plan["passengers"])
                    ?? (int.TryParse(GsxFrame.ReadString(plan["passengers"]), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pax) ? pax : null))
            : null;

        var gate = handlerData["gate"] as JsonObject;
        HasHandlerGate = gate is not null;
        _handlerGateKey = gate is null
            ? null
            : GsxFrame.ReadString(gate["uiName"])
                ?? GsxFrame.ReadString(gate["bglName"])
                ?? GsxFrame.ReadInt(gate["number"])?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? "loaded";
    }

    private void ApplyStartup(JsonObject? startup)
    {
        // Number or string: the manual shows a number (4.1.2 p.275 §8.12), our first spec a string.
        var newSid = GsxFrame.ReadScalarText(startup?["sid"]);
        var oldSid = StartupSid;
        StartupSid = newSid;

        if (!string.IsNullOrEmpty(oldSid)
            && !string.IsNullOrEmpty(newSid)
            && !string.Equals(oldSid, newSid, StringComparison.Ordinal))
        {
            SidChanged?.Invoke(oldSid, newSid);
        }
    }
}

/// <summary>One mirrored service. <see cref="SemanticState"/> is the wire string; control flow
/// uses <see cref="State"/> (mapped). Everything else is display/diagnostics.</summary>
public sealed record GsxServiceInfo(
    string Id,
    string DisplayName,
    string? SemanticState,
    GsxServiceState State,
    bool CanTrigger,
    bool Waiting,
    string? Operator,
    string? ProgressText);

/// <summary>The mirrored menu; entry index is the <c>menu.pick</c> index; <see cref="Disabled"/>
/// is parallel to <see cref="Entries"/>.</summary>
public sealed record GsxMenuInfo(string Title, IReadOnlyList<string> Entries, IReadOnlyList<bool> Disabled);

public sealed record GsxParking(
    string? UiName,
    string? UiGateName,
    string? BglName,
    int? Number,
    double? Latitude,
    double? Longitude);
