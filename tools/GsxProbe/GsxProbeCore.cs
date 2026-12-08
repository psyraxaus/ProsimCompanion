using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ProsimCompanion.GsxProbe;

// The capture logic of tools/GsxProbe — pure functions over JSON, no socket and no SimConnect,
// so the Core test project compiles this file too (linked) and tests it. Everything the probe
// is allowed to SEND, and everything it is allowed to KEEP, is decided here.

/// <summary>
/// The only frames the probe may send to GSX. Read-only by construction: <c>subscribe</c>
/// chooses channels, <c>state.get</c> re-sends a snapshot and "works even when GSX is not
/// running" (GSX manual 4.1.2 p.270 §7, p.280 §10). No other verb exists in this tool — no
/// <c>settings.set</c>, <c>menu.*</c>, <c>gate.*</c>, <c>handler.*</c>, <c>command.run</c>,
/// <c>input.*</c>, <c>service.*</c> — and <see cref="Frame"/> throws for anything else.
/// </summary>
internal static class GsxProbeWire
{
    public const string Subscribe = "subscribe";
    public const string StateGet = "state.get";

    /// <summary>Everything this tool may send. One constant; the send path knows no other.</summary>
    public static readonly IReadOnlyList<string> AllowedSends = [Subscribe, StateGet];

    public const int DefaultPort = 8744;

    /// <summary>The frame for an allowed send; throws for anything that is not in
    /// <see cref="AllowedSends"/>.</summary>
    public static string Frame(string send) => send switch
    {
        // Every channel the protocol has (p.270 §7): state, and the two reserved ones.
        Subscribe => """{"type":"subscribe","channels":["state","prompts","toasts"]}""",
        StateGet => """{"type":"command","id":"probe-state-get","verb":"state.get"}""",
        _ => throw new InvalidOperationException($"GsxProbe is read-only: it does not send '{send}'."),
    };

    /// <summary>The second gate, on the text that is about to go on the socket: true only for
    /// a <c>subscribe</c> frame or a <c>command</c> whose verb is <c>state.get</c> with no
    /// arguments.</summary>
    public static bool IsAllowedFrame(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            return type.GetString() switch
            {
                Subscribe => !root.TryGetProperty("verb", out _) && !root.TryGetProperty("args", out _),
                "command" => root.TryGetProperty("verb", out var verb)
                    && verb.ValueKind == JsonValueKind.String
                    && verb.GetString() == StateGet
                    && !root.TryGetProperty("args", out _),
                _ => false,
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>GSX's Remote API port from <c>%APPDATA%\Virtuali\CouatlAddons.ini</c>,
    /// <c>[gsx] remote_server_port</c>; 8744 when the file or the entry is missing (p.269 §4).
    /// The tool's own copy of the app's rule — see <c>CouatlPortLocator</c> in
    /// src/ProsimCompanion.Gsx/Transport (the tool references no app project).</summary>
    public static int LocatePort()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Virtuali", "CouatlAddons.ini");
            return File.Exists(path) ? ParsePort(File.ReadAllText(path)) : DefaultPort;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DefaultPort;
        }
    }

    public static int ParsePort(string iniText)
    {
        var inSection = false;
        var port = DefaultPort;
        foreach (var raw in iniText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                var end = line.IndexOf(']', 1);
                inSection = end > 1 && line[1..end].Trim().Equals("gsx", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (!inSection || separator <= 0 || !line[..separator].Trim().Equals("remote_server_port", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[(separator + 1)..];
            var comment = value.IndexOfAny([';', '#']);
            if (comment >= 0)
            {
                value = value[..comment];
            }

            if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 65535)
            {
                port = parsed;
            }
        }

        return port;
    }
}

/// <summary>What the probe keeps of what GSX sends: shapes (names and JSON types) for
/// everything, values only where the task names them. No text-type setting value, no free
/// text from the plan, nothing from the hello beyond the documented fields.</summary>
internal static partial class GsxProbeShapes
{
    /// <summary>Every top-level state entry the manual documents (p.270-271 §8, p.273 §8.6);
    /// the same 24 as the app's coverage guard and the reducer. Case matters:
    /// <c>simbrief</c> (reload status) and <c>simBrief</c> (plan summary) are two entries.</summary>
    public static readonly IReadOnlyList<string> DocumentedStateEntries =
    [
        "services", "menuShown", "menu", "message", "simbrief", "commandIcons", "commandIconsSvg",
        "statusHtml", "receipt", "settings", "prompt", "search", "startup", "handlerData",
        "state", "stateText", "airport", "parking", "gateProperties", "aircraft", "airline",
        "simBrief", "operators", "billing",
    ];

    /// <summary>Snapshot entries kept IN FULL (data URIs shortened): where GSX thinks the
    /// aircraft is and what it is showing. A parked aircraft may never cause a patch of these,
    /// so without the snapshot value the "GSX does not recognise our stand" case (issue #44)
    /// would leave no evidence. The same entries a first patch already keeps in full — no new
    /// kind of data. <c>settings</c> and <c>handlerData</c> are never in this list.</summary>
    public static readonly IReadOnlyList<string> SnapshotValuesKept =
        ["parking", "airport", "gateProperties", "menu", "menuShown", "message", "state", "stateText"];

    /// <summary>Entries whose number and boolean values are kept (their text is not).</summary>
    public static readonly IReadOnlyList<string> NumbersAndBoolsKept = ["simbrief", "startup", "billing", "operators", "airline"];

    /// <summary>The settings field types whose value is kept: a switch (0/1), a number, a
    /// choice (p.274 §8.9). A <c>text</c> field can hold a SimBrief username or a path, an
    /// <c>info</c> row a folder — their values are never kept.</summary>
    public static readonly IReadOnlyList<string> SettingsTypesWithValue = ["toggle", "range", "choice"];

    /// <summary>The handlerData values that are kept, per member; every other field is name
    /// and type only (aircraft p.215-216, simbrief p.210, the gate's identity p.276).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> HandlerValuesKept =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["aircraft"] = ["icaoType", "handlerName", "refueling", "maxPassengers", "isCargo"],
            ["simbrief"] = ["callsign", "icao_airline", "flight_number", "originICAO", "destinationICAO", "passengers"],
            // The gate's identity, and what decides whether GSX recognises the aircraft there:
            // its position and heading, its size, and the active MARS sub-position ("L" / "R",
            // or none) — handler proxy fields, GSX manual 4.1.2 p.207-208. Only what GSX sends.
            ["gate"] =
            [
                "uiName", "uiGateName", "bglName", "number", "gate", "name",
                "activeMarsId", "lat", "lon", "heading", "index", "type", "parkingSystem", "radiusLeft", "radiusRight",
            ],
        };

    /// <summary>The hello fields that are kept (p.270 §6). Anything else in a hello — a future
    /// pairing token, say — is not read at all.</summary>
    public static readonly IReadOnlyList<string> HelloFieldsKept = ["protocol", "engine", "sim", "gsxRunning", "authRequired", "capabilities"];

    public static string TypeOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        _ => "undefined",
    };

    /// <summary>
    /// The shape of a value, <paramref name="depth"/> levels of members deep: a scalar is its
    /// type name; an object is <c>{ member: shape }</c>, or <c>"object{n}"</c> once the depth is
    /// used up; an array is <c>{ "$array": n, "$of": shape of the first element }</c> (the
    /// array does not use up a level), or <c>"array[n]"</c> when it is empty or the depth is used up. With <paramref name="keepNumbersAndBools"/> a number or a boolean is
    /// kept as its value — text never is.
    /// </summary>
    public static JsonNode Shape(JsonElement value, int depth, bool keepNumbersAndBools = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                if (depth <= 0)
                {
                    return JsonValue.Create($"object{{{value.EnumerateObject().Count()}}}");
                }

                var members = new JsonObject();
                foreach (var member in value.EnumerateObject())
                {
                    members[member.Name] = Shape(member.Value, depth - 1, keepNumbersAndBools);
                }

                return members;

            case JsonValueKind.Array:
                var count = value.GetArrayLength();
                if (depth <= 0 || count == 0)
                {
                    return JsonValue.Create($"array[{count}]");
                }

                return new JsonObject
                {
                    ["$array"] = count,
                    // The array itself is not a level of names: its element is described at the same depth.
                    ["$of"] = Shape(value[0], depth, keepNumbersAndBools),
                };

            case JsonValueKind.Number when keepNumbersAndBools:
            case JsonValueKind.True when keepNumbersAndBools:
            case JsonValueKind.False when keepNumbersAndBools:
                return JsonNode.Parse(value.GetRawText())!;

            default:
                return JsonValue.Create(TypeOf(value));
        }
    }

    /// <summary>The hello, by allow-list.</summary>
    public static JsonObject Hello(JsonElement hello)
    {
        var kept = new JsonObject();
        foreach (var name in HelloFieldsKept)
        {
            if (hello.ValueKind == JsonValueKind.Object && hello.TryGetProperty(name, out var value))
            {
                kept[name] = JsonNode.Parse(value.GetRawText());
            }
        }

        return kept;
    }

    /// <summary>The snapshot: per top-level entry its JSON type and, for an object or an array,
    /// the member tree two levels deep — or, for the entries of <see cref="SnapshotValuesKept"/>,
    /// the value itself. The five entries of
    /// <see cref="NumbersAndBoolsKept"/> keep their numbers and booleans; <c>settings</c> and
    /// <c>handlerData</c> are described by their own functions. Envelope fields are left out.</summary>
    public static JsonObject Snapshot(JsonElement frame)
    {
        var entries = new JsonObject();
        foreach (var member in StateEntries(frame))
        {
            var entry = new JsonObject { ["type"] = TypeOf(member.Value) };
            if (SnapshotValuesKept.Contains(member.Name))
            {
                entry["value"] = PatchValue(member.Name, member.Value);
            }
            else if (member.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                entry["shape"] = member.Name switch
                {
                    "settings" => JsonValue.Create("see settings"),
                    "handlerData" => JsonValue.Create("see handlerData"),
                    _ => Shape(member.Value, 2, NumbersAndBoolsKept.Contains(member.Name)),
                };
            }

            entries[member.Name] = entry;
        }

        return entries;
    }

    /// <summary>The top-level state entries of a snapshot frame (inline beside the envelope,
    /// p.270-271 §8).</summary>
    public static IEnumerable<JsonProperty> StateEntries(JsonElement frame)
        => frame.ValueKind == JsonValueKind.Object
            ? frame.EnumerateObject().Where(m => m.Name is not ("v" or "type" or "ts" or "id"))
            : [];

    /// <summary>
    /// The settings model as a flat list of fields (p.274 §8.9): tab, subtab, the field's id
    /// (GSX's <c>key</c>), type and label, the numeric bounds of a range, the option list of a
    /// choice — and the VALUE only for the types in <see cref="SettingsTypesWithValue"/>. A
    /// field of any other type that has a value gets <c>"valueKept": false</c> instead.
    /// </summary>
    public static JsonArray Settings(JsonElement settings)
    {
        var fields = new JsonArray();
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array)
        {
            return fields;
        }

        foreach (var tab in tabs.EnumerateArray())
        {
            var tabId = Text(tab, "id") ?? Text(tab, "label");
            AddFields(fields, tab, tabId, null);
            if (tab.ValueKind == JsonValueKind.Object && tab.TryGetProperty("subtabs", out var subtabs) && subtabs.ValueKind == JsonValueKind.Array)
            {
                foreach (var subtab in subtabs.EnumerateArray())
                {
                    AddFields(fields, subtab, tabId, Text(subtab, "id") ?? Text(subtab, "label"));
                }
            }
        }

        return fields;
    }

    private static void AddFields(JsonArray into, JsonElement holder, string? tab, string? subtab)
    {
        if (holder.ValueKind != JsonValueKind.Object || !holder.TryGetProperty("fields", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var field in list.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object))
        {
            var type = Text(field, "type") ?? "";
            var row = new JsonObject { ["tab"] = tab };
            if (subtab is not null)
            {
                row["subtab"] = subtab;
            }

            row["field"] = Text(field, "key");
            row["type"] = type;
            row["label"] = Text(field, "label");

            var hasValue = field.TryGetProperty("value", out var value);
            if (hasValue && SettingsTypesWithValue.Contains(type) && value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                row["value"] = JsonNode.Parse(value.GetRawText());
            }
            else if (hasValue)
            {
                row["valueKept"] = false;
                row["valueType"] = TypeOf(value);
            }

            foreach (var numeric in (string[])["min", "max", "step", "float", "maxlength", "audioCheck", "disabled"])
            {
                if (field.TryGetProperty(numeric, out var bound) && bound.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    row[numeric] = JsonNode.Parse(bound.GetRawText());
                }
            }

            if (Text(field, "unit") is { } unit)
            {
                row["unit"] = unit;
            }

            if (type == "choice" && field.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                row["choices"] = JsonNode.Parse(choices.GetRawText());
            }

            if (field.TryGetProperty("buttons", out var buttons) && buttons.ValueKind == JsonValueKind.Array)
            {
                row["buttons"] = new JsonArray([.. buttons.EnumerateArray().Select(b => (JsonNode?)JsonValue.Create(Text(b, "key")))]);
            }

            into.Add(row);
        }
    }

    /// <summary>How many settings fields of each type.</summary>
    public static SortedDictionary<string, int> SettingsCountByType(JsonArray settings)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var field in settings)
        {
            var type = field?["type"]?.GetValue<string>() is { Length: > 0 } named ? named : "(none)";
            counts[type] = counts.GetValueOrDefault(type) + 1;
        }

        return counts;
    }

    /// <summary>
    /// handlerData (p.275-276 §8.13): per member — aircraft, handler, airport, gate, simbrief,
    /// and any other GSX sends — its field names with their JSON types (an array as
    /// <c>array[n]</c>), and the values of the fields in <see cref="HandlerValuesKept"/> only.
    /// A member that is null (context not loaded) is the text "null".
    /// </summary>
    public static JsonObject HandlerData(JsonElement handlerData)
    {
        var described = new JsonObject();
        if (handlerData.ValueKind != JsonValueKind.Object)
        {
            return described;
        }

        foreach (var member in handlerData.EnumerateObject())
        {
            if (member.Value.ValueKind != JsonValueKind.Object)
            {
                described[member.Name] = TypeOf(member.Value);
                continue;
            }

            var fields = new JsonObject();
            var values = new JsonObject();
            var kept = HandlerValuesKept.GetValueOrDefault(member.Name) ?? [];
            foreach (var field in member.Value.EnumerateObject())
            {
                fields[field.Name] = field.Value.ValueKind == JsonValueKind.Array
                    ? $"array[{field.Value.GetArrayLength()}]"
                    : TypeOf(field.Value);
                if (kept.Contains(field.Name) && field.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                {
                    values[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                }
            }

            var entry = new JsonObject { ["fields"] = fields };
            if (values.Count > 0)
            {
                entry["values"] = values;
            }

            described[member.Name] = entry;
        }

        return described;
    }

    /// <summary>What is kept of one patch's value ("the first patch of each entry in full"):
    /// in full with the data URIs shortened — except <c>settings</c> and <c>handlerData</c>,
    /// which go through their own descriptions so a first patch can never carry what the
    /// snapshot may not.</summary>
    public static JsonNode? PatchValue(string stateEntry, JsonElement value) => stateEntry switch
    {
        "settings" => Settings(value),
        "handlerData" => HandlerData(value),
        _ => value.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(StripDataUris(value.GetRawText())),
    };

    /// <summary>The summary: documented entries the snapshot did not carry, entries it carried
    /// that the manual does not document, the JSON type of <c>startup.sid</c>, and the settings
    /// fields by type.</summary>
    public static JsonObject Summary(IEnumerable<string> snapshotEntries, string? sidJsonType, JsonArray settings)
    {
        var seen = snapshotEntries.ToHashSet(StringComparer.Ordinal);
        var counts = new JsonObject();
        foreach (var (type, count) in SettingsCountByType(settings))
        {
            counts[type] = count;
        }

        return new JsonObject
        {
            ["documentedButMissing"] = new JsonArray([.. DocumentedStateEntries.Where(e => !seen.Contains(e)).Select(e => (JsonNode?)JsonValue.Create(e))]),
            ["notInTheManual"] = new JsonArray([.. seen.Where(e => !DocumentedStateEntries.Contains(e)).Order(StringComparer.Ordinal).Select(e => (JsonNode?)JsonValue.Create(e))]),
            ["sidJsonType"] = sidJsonType ?? "(no startup.sid seen)",
            ["settingsFields"] = settings.Count,
            ["settingsFieldsByType"] = counts,
        };
    }

    /// <summary>Does GSX know where the aircraft is? <c>parkingRecognised</c>: the <c>parking</c>
    /// entry is a non-empty name AND <c>handlerData.gate</c> is there. <c>positionMenuShown</c>:
    /// a menu is shown whose title contains "Position" (GSX's "Select Position at …" — what it
    /// raises when it does not know the stand, issue #44); the title is returned for the log.</summary>
    public static (bool ParkingRecognised, bool PositionMenuShown, string? MenuTitle) ParkingFlags(
        JsonNode? parking, JsonNode? handlerData, JsonNode? menuShown, JsonNode? menu)
    {
        var named = parking is JsonValue name && name.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);
        var gate = handlerData is JsonObject data && data["gate"] is JsonObject;
        var shown = menuShown is JsonValue flag && flag.TryGetValue<bool>(out var on) && on;
        var title = menu is JsonObject page && page["title"] is JsonValue heading && heading.TryGetValue<string>(out var words) ? words : null;
        return (named && gate, shown && title?.Contains("Position", StringComparison.OrdinalIgnoreCase) == true, title);
    }

    /// <summary>The JSON type of <c>startup.sid</c> in a startup value, or null when there is none.</summary>
    public static string? SidJsonType(JsonElement startup)
        => startup.ValueKind == JsonValueKind.Object && startup.TryGetProperty("sid", out var sid) ? TypeOf(sid) : null;

    /// <summary>The same rule as the app's <c>GsxWireText.StripDataUris</c> (copied — the tool
    /// references no app project): every <c>data:&lt;mime&gt;;base64,…</c> becomes
    /// <c>data:&lt;mime&gt;(&lt;n&gt; bytes)</c>.</summary>
    public static string StripDataUris(string text)
        => text.Contains(";base64,", StringComparison.Ordinal)
            ? DataUri().Replace(text, match =>
            {
                var encoded = match.Groups["data"].Value.Replace("\\/", "/", StringComparison.Ordinal);
                var padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
                var bytes = Math.Max(0, (encoded.Length * 3 / 4) - padding);
                return string.Create(CultureInfo.InvariantCulture, $"data:{match.Groups["mime"].Value}({bytes} bytes)");
            })
            : text;

    private static string? Text(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"data:(?<mime>[A-Za-z0-9.+-]+/[A-Za-z0-9.+-]+)(?:;[A-Za-z0-9.=_-]+)*?;base64,(?<data>(?:[A-Za-z0-9+/=]|\\/)*)", RegexOptions.CultureInvariant)]
    private static partial Regex DataUri();
}

/// <summary>The LVARs the probe READS over SimConnect — it writes none. GSX's settings
/// read-backs (p.108), every LVAR the app's <c>GsxLvarNames</c> declares (copied; a test keeps
/// the two in step), both de-ice state names and the cargo exit pairs. The <c>SET_*</c> LVARs
/// are inputs, not state, and are deliberately not in the list.</summary>
internal static class GsxProbeLvars
{
    /// <summary>The aircraft's own position, read with the LVARs (name, SimConnect unit): what
    /// GSX compares against each parking's coordinates to recognise the stand (GSX manual 4.1.2
    /// p.50, Distance Threshold). Read only, like everything else here.</summary>
    public static readonly IReadOnlyList<(string Name, string Unit)> Aircraft =
    [
        ("PLANE LATITUDE", "Degrees"),
        ("PLANE LONGITUDE", "Degrees"),
        ("PLANE HEADING DEGREES TRUE", "Degrees"),
        ("SIM ON GROUND", "Bool"),
        ("GROUND VELOCITY", "Knots"),
    ];

    public static readonly IReadOnlyList<(string Name, string Group)> All =
    [
        // GSX settings as GSX reports them (manual p.108) — what the setup check (F14) needs.
        ("L:FSDT_GSX_SETTINGS_AUTOMODE", "settings"),
        ("L:FSDT_GSX_SETTINGS_PROGRESS_REFUEL", "settings"),
        ("L:FSDT_GSX_SETTINGS_DETECT_CUST_REFUEL", "settings"),
        ("L:FSDT_GSX_SETTINGS_GOOD_ENGINE_START", "settings"),
        ("L:FSDT_GSX_SETTINGS_PUSHBACK_FULLFREEZE", "settings"),

        // Gate readback (p.109).
        ("L:FSDT_GSX_SetGate_Name", "gate"),
        ("L:FSDT_GSX_SetGate_Number", "gate"),
        ("L:FSDT_GSX_SetGate_Suffix", "gate"),

        // Jetway / stairs (not in the manual).
        ("L:FSDT_GSX_JETWAY", "jetway"),
        ("L:FSDT_GSX_STAIRS", "jetway"),
        ("L:FSDT_GSX_OPERATEJETWAYS_STATE", "jetway"),
        ("L:FSDT_GSX_OPERATESTAIRS_STATE", "jetway"),

        // Refuel, passengers, cargo (p.106-108).
        ("L:FSDT_GSX_FUELHOSE_CONNECTED", "refuel"),
        ("L:FSDT_GSX_NUMPASSENGERS", "passengers"),
        ("L:FSDT_GSX_NUMPASSENGERS_BOARDING_TOTAL", "passengers"),
        ("L:FSDT_GSX_NUMPASSENGERS_DEBOARDING_TOTAL", "passengers"),
        ("L:FSDT_GSX_BOARDING_CARGO_PERCENT", "cargo"),
        ("L:FSDT_GSX_DEBOARDING_CARGO_PERCENT", "cargo"),
        ("L:FSDT_GSX_BOARDING_CARGO_EXIT_0", "cargo"),
        ("L:FSDT_GSX_BOARDING_CARGO_EXIT_1", "cargo"),
        ("L:FSDT_GSX_DEBOARDING_CARGO_EXIT_0", "cargo"),
        ("L:FSDT_GSX_DEBOARDING_CARGO_EXIT_1", "cargo"),

        // Doors: GSX's requests, and the flags add-ons write (read here, never written).
        ("L:FSDT_GSX_DISABLE_DOORS_MSG", "doors"),
        ("L:FSDT_GSX_AIRCRAFT_CARGO_1_TOGGLE", "doors"),
        ("L:FSDT_GSX_AIRCRAFT_CARGO_2_TOGGLE", "doors"),
        ("L:FSDT_GSX_AIRCRAFT_SERVICE_1_TOGGLE", "doors"),
        ("L:FSDT_GSX_AIRCRAFT_SERVICE_2_TOGGLE", "doors"),
        ("L:FSDT_GSX_MENU_OPEN", "inputs"),
        ("L:FSDT_GSX_CREW_NOT_BOARDING", "inputs"),
        ("L:FSDT_GSX_PILOTS_NOT_BOARDING", "inputs"),
        ("L:FSDT_GSX_CREW_NOT_DEBOARDING", "inputs"),
        ("L:FSDT_GSX_PILOTS_NOT_DEBOARDING", "inputs"),

        // Pushback (STATUS and VEHICLE state are not in the manual; pin and Frozen p.107-108).
        ("L:FSDT_GSX_PUSHBACK_STATUS", "pushback"),
        ("L:FSDT_GSX_VEHICLE_PUSHBACK_STATE", "pushback"),
        ("L:FSDT_GSX_BYPASS_PIN", "pushback"),
        ("L:FSDT_VAR_Frozen", "pushback"),

        // De-icing: the fluid type and BOTH state names — the app's and the manual's (p.106).
        ("L:FSDT_GSX_DEICING_TYPE", "deice"),
        ("L:FSDT_GSX_DEICING_STATE", "deice"),
        ("L:FSDT_GSX_DEICE_STATE", "deice"),
    ];
}

/// <summary>Where the aircraft is against where GSX's gate is — the numbers behind "GSX does not
/// recognise our stand": GSX matches the aircraft's position to a parking within a distance
/// threshold, 25 m by default (GSX manual 4.1.2 p.50).</summary>
internal static class GsxProbeGeo
{
    private const double EarthRadiusMeters = 6_371_008.8;

    /// <summary>Great-circle distance in metres between two points given in degrees (haversine).</summary>
    public static double DistanceMeters(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        static double Radians(double degrees) => degrees * Math.PI / 180.0;
        var dLat = Radians(latitude2 - latitude1);
        var dLon = Radians(longitude2 - longitude1);
        var a = (Math.Sin(dLat / 2) * Math.Sin(dLat / 2))
            + (Math.Cos(Radians(latitude1)) * Math.Cos(Radians(latitude2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2));
        return 2 * EarthRadiusMeters * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
    }

    /// <summary>The smaller angle between two headings, 0 to 180 degrees.</summary>
    public static double HeadingDifference(double heading1, double heading2)
    {
        var difference = Math.Abs(heading1 - heading2) % 360.0;
        return difference > 180.0 ? 360.0 - difference : difference;
    }

    /// <summary>
    /// Adds <c>aircraft {lat, lon, hdg}</c>, <c>gate {lat, lon, hdg, activeMarsId, uiName}</c>
    /// and, when both positions are known, <c>distanceM</c> and <c>headingDiffDeg</c> to the
    /// summary. The gate comes from the capture's <c>handlerData.gate.values</c>. Returns the
    /// log line, or null when a side is missing.
    /// </summary>
    public static string? AddPosition(JsonObject summary, JsonNode? handlerData, double? latitude, double? longitude, double? heading)
    {
        if (latitude is not null || longitude is not null || heading is not null)
        {
            summary["aircraft"] = new JsonObject { ["lat"] = latitude, ["lon"] = longitude, ["hdg"] = heading };
        }

        var values = (handlerData as JsonObject)?["gate"] is JsonObject gate ? gate["values"] as JsonObject : null;
        double? Number(string name) => values?[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
        var gateLat = Number("lat");
        var gateLon = Number("lon");
        var gateHeading = Number("heading");
        if (values is not null)
        {
            summary["gate"] = new JsonObject
            {
                ["lat"] = gateLat,
                ["lon"] = gateLon,
                ["hdg"] = gateHeading,
                ["activeMarsId"] = values["activeMarsId"]?.DeepClone(),
                ["uiName"] = values["uiName"]?.DeepClone(),
            };
        }

        if (latitude is not { } lat || longitude is not { } lon || gateLat is not { } toLat || gateLon is not { } toLon)
        {
            return null;
        }

        var distance = Math.Round(DistanceMeters(lat, lon, toLat, toLon), 1);
        summary["distanceM"] = distance;
        double? headingDifference = heading is { } hdg && gateHeading is { } toHdg ? Math.Round(HeadingDifference(hdg, toHdg)) : null;
        if (headingDifference is not null)
        {
            summary["headingDiffDeg"] = headingDifference;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"distance to GSX gate: {distance:0.0} m, heading diff {(headingDifference is { } d ? d.ToString("0", CultureInfo.InvariantCulture) + "°" : "unknown")}");
    }
}
