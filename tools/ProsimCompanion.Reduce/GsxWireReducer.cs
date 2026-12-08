using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProsimCompanion.Core.Logging;

namespace ProsimCompanion.Reduce;

/// <summary>
/// Reduces the GSX channel of the wire trace (<c>logs/ProsimCompanion-wire-*.log</c>, only in a
/// bundle exported with the wire trace on) to the report's <c>gsx</c> section: what the app
/// sent and how GSX answered, what GSX pushed, and the facts no other stream holds — the
/// JSON type of <c>startup.sid</c>, the state entries GSX sends that the manual does not
/// list, the warnings on an accepted <c>gate.select</c>. Frame shapes: GSX manual 4.1.2
/// pp. 269-282 (Remote API v2, wire protocol 1).
/// <para>The trace line is the wire-trace writer's: component <c>GsxRemoteApi</c>, message
/// <c>"&lt;&lt;" "&lt;frame&gt;"</c> (received) or <c>"&gt;&gt;" "&lt;frame&gt;"</c> (sent) with every quote of
/// the frame written as <c>\"</c>, and <c>"&lt;&lt;" (previous frame repeated N more times)</c> where
/// the writer folded repeats.</para>
/// </summary>
public static partial class GsxWireReducer
{
    /// <summary>The wire-trace channel of the GSX Remote API client.</summary>
    public const string Channel = "GsxRemoteApi";

    private const int MaxListed = 20;

    /// <summary>Every top-level state entry the manual documents: the snapshot list (p.270-271
    /// §8) and the inherited status-page entries (p.273 §8.6). Case matters — <c>simbrief</c>
    /// and <c>simBrief</c> are two entries (p.273 §8.7). An entry outside this set is GSX
    /// sending something the manual does not describe.</summary>
    public static readonly IReadOnlySet<string> DocumentedStateEntries = new HashSet<string>(StringComparer.Ordinal)
    {
        "services", "menuShown", "menu", "message", "simbrief", "commandIcons", "commandIconsSvg",
        "statusHtml", "receipt", "settings", "prompt", "search", "startup", "handlerData",
        "state", "stateText", "airport", "parking", "gateProperties", "aircraft", "airline",
        "simBrief", "operators", "billing",
    };

    private static readonly HashSet<string> EnvelopeFields = new(StringComparer.Ordinal) { "v", "type", "ts", "id" };

    /// <summary>Null when the trace holds no GSX channel line (wire trace off, or GSX never
    /// connected) — "no evidence", which is not the same as "nothing happened".</summary>
    public static GsxWireReport? Reduce(IEnumerable<CmTraceEntry> wireEntries)
    {
        ArgumentNullException.ThrowIfNull(wireEntries);

        var state = new Accumulator();
        foreach (var entry in wireEntries
            .Where(e => string.Equals(e.Component, Channel, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Timestamp))
        {
            state.Add(entry);
        }

        return state.Frames == 0 && state.FoldedRepeats == 0 ? null : state.Build();
    }

    /// <summary>Splits a trace message into direction and frame text. False for a line that
    /// is not a frame (the fold note is reported through <paramref name="repeats"/>).</summary>
    public static bool TryReadLine(string message, out string direction, out string frame, out int repeats)
    {
        direction = "";
        frame = "";
        repeats = 0;

        var fold = FoldLine().Match(message);
        if (fold.Success)
        {
            _ = int.TryParse(fold.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out repeats);
            return false;
        }

        var match = FrameLine().Match(message);
        if (!match.Success)
        {
            return false;
        }

        direction = match.Groups["direction"].Value;
        // The writer puts a backslash before every quote of the frame and nothing else, so
        // taking it away again restores the frame exactly (an escaped quote inside a JSON
        // string, \", was written \\" and comes back as \").
        frame = match.Groups["frame"].Value.Replace("\\\"", "\"", StringComparison.Ordinal);
        return true;
    }

    private static string JsonType(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => "number",
        JsonValueKind.String => "string",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        _ => "undefined",
    };

    private static string? Text(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? Flag(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : null;

    [GeneratedRegex("""^"(?<direction><<|>>)" "(?<frame>.*)"\s*$""", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex FrameLine();

    [GeneratedRegex("""^"(?:<<|>>)" \(previous frame repeated (?<count>\d+) more times\)\s*$""", RegexOptions.CultureInvariant)]
    private static partial Regex FoldLine();

    private sealed class Accumulator
    {
        private readonly Dictionary<string, (string Verb, string? Args, DateTimeOffset At)> _open = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, GsxVerbCount> _verbs = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> _patches = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> _unknown = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> _otherEvents = new(StringComparer.Ordinal);
        private readonly List<GsxHelloSeen> _hellos = [];
        private readonly List<GsxEngineEventSeen> _engine = [];
        private readonly List<GsxSidSeen> _sids = [];
        private readonly List<GsxGateWarning> _gateWarnings = [];
        private DateTimeOffset? _first;
        private DateTimeOffset? _last;
        private int _sent;
        private int _received;
        private int _snapshots;
        private int _startupEvents;
        private int _unreadable;
        private int _resultsWithoutCommand;

        public int Frames => _sent + _received;

        public int FoldedRepeats { get; private set; }

        public void Add(CmTraceEntry entry)
        {
            if (!TryReadLine(entry.Message, out var direction, out var text, out var repeats))
            {
                FoldedRepeats += repeats;
                return;
            }

            var at = entry.Timestamp.ToUniversalTime();
            _first ??= at;
            _last = at;
            if (direction == ">>")
            {
                _sent++;
            }
            else
            {
                _received++;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                _unreadable++;
                return;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    _unreadable++;
                    return;
                }

                var type = Text(root, "type");
                if (direction == ">>")
                {
                    if (type == "command")
                    {
                        Sent(root, at);
                    }

                    return;
                }

                switch (type)
                {
                    case "hello":
                        _hellos.Add(new GsxHelloSeen(
                            at,
                            root.TryGetProperty("protocol", out var protocol) && protocol.TryGetInt32(out var p) ? p : null,
                            Flag(root, "gsxRunning"),
                            Flag(root, "authRequired"),
                            root.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
                                ? [.. caps.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!)]
                                : []));
                        break;
                    case "result":
                        Result(root, at);
                        break;
                    case "snapshot":
                        _snapshots++;
                        foreach (var member in root.EnumerateObject().Where(m => !EnvelopeFields.Contains(m.Name)))
                        {
                            StateEntry(member.Name, member.Value, "snapshot", at);
                        }

                        break;
                    case "patch":
                        var path = (Text(root, "path") ?? "").TrimStart('/');
                        if (path.Length > 0)
                        {
                            _patches[path] = _patches.GetValueOrDefault(path) + 1;
                            StateEntry(path, root.TryGetProperty("value", out var value) ? value : default, "patch", at);
                        }

                        break;
                    case "event":
                        Event(root, at);
                        break;
                    default:
                        break;
                }
            }
        }

        private void Sent(JsonElement root, DateTimeOffset at)
        {
            var verb = Text(root, "verb") ?? "(no verb)";
            var count = _verbs.GetValueOrDefault(verb) ?? new GsxVerbCount(0, new SortedDictionary<string, int>(StringComparer.Ordinal));
            _verbs[verb] = count with { Sent = count.Sent + 1 };

            if (Text(root, "id") is { Length: > 0 } id)
            {
                _open[id] = (verb, root.TryGetProperty("args", out var args) ? args.GetRawText() : null, at);
            }
        }

        private void Result(JsonElement root, DateTimeOffset at)
        {
            // A result without an id answers the subscribe (p.270 §7) — not a command.
            if (Text(root, "id") is not { Length: > 0 } id)
            {
                return;
            }

            if (!_open.Remove(id, out var command))
            {
                _resultsWithoutCommand++;
                return;
            }

            var ok = Flag(root, "ok") ?? false;
            var payload = root.TryGetProperty("payload", out var p) ? p : default;
            var error = root.TryGetProperty("error", out var e) ? e : default;
            var code = ok ? Text(payload, "code") ?? "ok" : Text(error, "code") ?? "error";

            var count = _verbs[command.Verb];
            var results = new SortedDictionary<string, int>(count.Results.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal);
            results[code] = results.GetValueOrDefault(code) + 1;
            _verbs[command.Verb] = count with { Results = results };

            // gate.select: warnings are best-effort and non-fatal, e.g. ["too_small"] (p.276 §8.14).
            if (command.Verb == "gate.select" && ok
                && payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array
                && warnings.GetArrayLength() > 0
                && _gateWarnings.Count < MaxListed)
            {
                var gate = payload.TryGetProperty("gate", out var g) ? g : default;
                _gateWarnings.Add(new GsxGateWarning(
                    at,
                    command.Args,
                    Text(gate, "uiName") ?? Text(gate, "gate"),
                    [.. warnings.EnumerateArray().Select(w => w.ValueKind == JsonValueKind.String ? w.GetString()! : w.GetRawText())]));
            }
        }

        private void StateEntry(string name, JsonElement value, string source, DateTimeOffset at)
        {
            if (!DocumentedStateEntries.Contains(name))
            {
                _unknown[name] = _unknown.GetValueOrDefault(name) + 1;
            }

            if (name == "startup")
            {
                Sid(value, source, at);
            }
        }

        private void Event(JsonElement root, DateTimeOffset at)
        {
            switch (Text(root, "topic"))
            {
                case "engine":
                    if (_engine.Count < MaxListed)
                    {
                        _engine.Add(new GsxEngineEventSeen(at, Flag(root, "gsxRunning"), Flag(root, "restarting") ?? false));
                    }

                    break;
                case "startup":
                    _startupEvents++;
                    Sid(root.TryGetProperty("model", out var model) ? model : default, "event", at);
                    break;
                case { Length: > 0 } topic:
                    _otherEvents[topic] = _otherEvents.GetValueOrDefault(topic) + 1;
                    break;
                default:
                    _otherEvents["(no topic)"] = _otherEvents.GetValueOrDefault("(no topic)") + 1;
                    break;
            }
        }

        /// <summary>One row per CHANGE of the sid (value or JSON type): the snapshot repeats it
        /// on every subscribe and the boot events on every bar.</summary>
        private void Sid(JsonElement startup, string source, DateTimeOffset at)
        {
            if (startup.ValueKind != JsonValueKind.Object || !startup.TryGetProperty("sid", out var sid))
            {
                return;
            }

            var text = sid.ValueKind == JsonValueKind.String ? sid.GetString() ?? "" : sid.GetRawText();
            var jsonType = JsonType(sid);
            if (_sids.Count > 0 && _sids[^1].Value == text && _sids[^1].JsonType == jsonType)
            {
                return;
            }

            if (_sids.Count < MaxListed)
            {
                _sids.Add(new GsxSidSeen(at, text, jsonType, source));
            }
        }

        public GsxWireReport Build()
        {
            var unanswered = _open
                .OrderBy(kv => kv.Value.At)
                .Select(kv => new GsxUnansweredCommand(kv.Value.At, kv.Key, kv.Value.Verb, kv.Value.Args))
                .ToList();
            var notes = new List<string>();
            if (_unreadable > 0)
            {
                notes.Add($"{_unreadable} frame(s) did not parse as JSON (a line cut at a size roll, or a frame the writer truncated)");
            }

            if (_resultsWithoutCommand > 0)
            {
                notes.Add($"{_resultsWithoutCommand} result(s) answered a command sent before the trace began");
            }

            if (unanswered.Count > MaxListed)
            {
                notes.Add($"commandsWithoutResult lists the first {MaxListed} of {unanswered.Count}");
            }

            return new GsxWireReport(
                _first,
                _last,
                _sent,
                _received,
                FoldedRepeats,
                _hellos.Count > MaxListed ? _hellos[^MaxListed..] : _hellos,
                _verbs,
                [.. unanswered.Take(MaxListed)],
                _snapshots,
                _patches,
                _unknown,
                _engine,
                _startupEvents,
                _otherEvents,
                _sids,
                _gateWarnings,
                notes);
        }
    }
}
