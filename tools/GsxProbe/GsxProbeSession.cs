using System.Buffers;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProsimCompanion.GsxProbe;

/// <summary>
/// One read-only session with GSX's Remote API: connect, take the hello, subscribe, keep the
/// snapshot as shapes, count the patches for the given time, optionally ask for one
/// <c>state.get</c> at the end, and return the capture. The ONLY place the tool writes to the
/// socket is <see cref="SendAsync"/>, which takes a name from
/// <see cref="GsxProbeWire.AllowedSends"/> and nothing else. No SimConnect here, so the Core
/// test project compiles this file too (linked) and drives it against the fake Couatl server.
/// </summary>
internal sealed class GsxProbeSession
{
    private readonly Action<string> _log;
    private readonly Dictionary<string, JsonNode?> _merged = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, int> _patchCounts = new(StringComparer.Ordinal);
    private readonly JsonObject _firstPatches = [];
    private readonly JsonArray _events = [];
    private readonly SortedDictionary<string, int> _otherEvents = new(StringComparer.Ordinal);
    private readonly JsonArray _sids = [];
    private JsonObject? _hello;
    private JsonObject? _snapshot;
    private JsonArray _settings = [];
    private JsonObject _handlerData = [];
    private List<string> _snapshotEntries = [];
    private string? _sidJsonType;
    private int _frames;
    private int _unreadable;
    private bool _awaitingStateGet;
    private JsonObject? _stateGet;

    // The read in progress and the message it is filling. Kept across the two listening
    // phases: a WebSocket read must never be cancelled (cancelling it aborts the socket, and
    // state.get could then not be sent), so a phase that runs out of time leaves the read
    // pending and the next phase picks it up.
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly ArrayBufferWriter<byte> _message = new();
    private Task<WebSocketReceiveResult>? _pendingReceive;

    public GsxProbeSession(Action<string> log)
    {
        _log = log;
    }

    /// <summary>Runs the session for <paramref name="duration"/> and returns the capture. A
    /// GSX that is not there is not an error: the capture says so.</summary>
    public async Task<JsonObject> RunAsync(Uri uri, TimeSpan duration, bool stateGet, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connect.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(uri, connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            _log($"GSX Remote API not reachable at {uri} ({ex.Message.TrimEnd('.')}). Is Couatl running? LVARs are still read.");
            return new JsonObject { ["connected"] = false, ["uri"] = uri.ToString() };
        }

        _log($"connected to {uri}");
        await ReceiveUntilAsync(socket, DateTimeOffset.UtcNow + duration, null, cancellationToken).ConfigureAwait(false);

        if (stateGet && socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            _awaitingStateGet = true;
            _log("sending state.get (read-only: GSX re-sends a full snapshot)");
            await SendAsync(socket, GsxProbeWire.StateGet, cancellationToken).ConfigureAwait(false);
            await ReceiveUntilAsync(socket, DateTimeOffset.UtcNow.AddSeconds(5), () => _stateGet is not null, cancellationToken).ConfigureAwait(false);
            if (_stateGet is null)
            {
                _stateGet = new JsonObject { ["answered"] = false };
                _log("state.get: no snapshot within 5 s");
            }
        }

        if (socket.State == WebSocketState.Open)
        {
            try
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", close.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
                // the capture is complete either way
            }
        }

        // A read still pending when the socket is disposed ends in an exception nobody awaits.
        _ = _pendingReceive?.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return Build(uri);
    }

    /// <summary>The one send. <paramref name="send"/> must be in
    /// <see cref="GsxProbeWire.AllowedSends"/>; the frame is checked once more as text.</summary>
    private static async Task SendAsync(ClientWebSocket socket, string send, CancellationToken cancellationToken)
    {
        var frame = GsxProbeWire.Frame(send);
        if (!GsxProbeWire.IsAllowedFrame(frame))
        {
            throw new InvalidOperationException("GsxProbe is read-only: the frame is not on the allow-list.");
        }

        await socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Receives until <paramref name="until"/>, until <paramref name="done"/> says
    /// so, or until the socket closes. Time running out leaves the read pending — it is never
    /// cancelled.</summary>
    private async Task ReceiveUntilAsync(ClientWebSocket socket, DateTimeOffset until, Func<bool>? done, CancellationToken cancellationToken)
    {
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested && done?.Invoke() != true)
            {
                var remaining = until - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return;
                }

                _pendingReceive ??= socket.ReceiveAsync(new ArraySegment<byte>(_buffer), CancellationToken.None);
                if (await Task.WhenAny(_pendingReceive, Task.Delay(remaining, cancellationToken)).ConfigureAwait(false) != _pendingReceive)
                {
                    return; // the time is over (or Ctrl+C): the read stays pending
                }

                var result = await _pendingReceive.ConfigureAwait(false);
                _pendingReceive = null;
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _log("GSX closed the connection");
                    return;
                }

                _message.Write(_buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var text = Encoding.UTF8.GetString(_message.WrittenSpan);
                _message.ResetWrittenCount();
                var send = Handle(text);
                if (send is not null)
                {
                    await SendAsync(socket, send, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            _pendingReceive = null;
            _log($"the connection dropped: {ex.Message}");
        }
    }

    /// <summary>Takes one received frame into the capture. Returns the name of an allowed send
    /// to make in answer (only ever <c>subscribe</c>, after the hello), or null.</summary>
    internal string? Handle(string text)
    {
        _frames++;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            _unreadable++;
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                _unreadable++;
                return null;
            }

            switch (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null)
            {
                case "hello":
                    _hello = GsxProbeShapes.Hello(root);
                    _log($"hello: {_hello.ToJsonString()}");
                    return GsxProbeWire.Subscribe;

                case "snapshot":
                    if (_awaitingStateGet && _snapshot is not null)
                    {
                        CompareStateGet(root);
                    }
                    else
                    {
                        Snapshot(root);
                    }

                    break;

                case "patch":
                    Patch(root);
                    break;

                case "event":
                    Event(root);
                    break;

                default:
                    break; // results (the subscribe / state.get acknowledgements) carry nothing to keep
            }
        }

        return null;
    }

    private void Snapshot(JsonElement root)
    {
        _snapshot = GsxProbeShapes.Snapshot(root);
        _snapshotEntries = [.. GsxProbeShapes.StateEntries(root).Select(m => m.Name)];
        foreach (var member in GsxProbeShapes.StateEntries(root))
        {
            _merged[member.Name] = JsonNode.Parse(member.Value.GetRawText());
            Special(member.Name, member.Value, "snapshot");
        }

        _log($"snapshot: {_snapshotEntries.Count} top-level entries: {string.Join(", ", _snapshotEntries)}");
        _log($"settings: {_settings.Count} field(s) — {string.Join(", ", GsxProbeShapes.SettingsCountByType(_settings).Select(kv => $"{kv.Value} {kv.Key}"))}");
        _log($"handlerData: {string.Join(", ", _handlerData.Select(kv => $"{kv.Key}={(kv.Value is JsonObject member ? $"{(member["fields"] as JsonObject)?.Count ?? 0} fields" : kv.Value?.ToString())}"))}");
    }

    private void Special(string stateEntry, JsonElement value, string source)
    {
        switch (stateEntry)
        {
            case "settings":
                _settings = GsxProbeShapes.Settings(value);
                break;
            case "handlerData":
                _handlerData = GsxProbeShapes.HandlerData(value);
                break;
            case "startup":
                if (GsxProbeShapes.SidJsonType(value) is { } sidType)
                {
                    _sidJsonType = sidType;
                    var sid = value.GetProperty("sid");
                    var sidText = sid.ValueKind == JsonValueKind.String ? sid.GetString() : sid.GetRawText();
                    if (_sids.Count == 0 || _sids[^1]?["value"]?.GetValue<string>() != sidText)
                    {
                        _sids.Add(new JsonObject { ["value"] = sidText, ["jsonType"] = sidType, ["source"] = source });
                        _log($"startup.sid = {sidText} (JSON {sidType}, from the {source})");
                    }
                }

                break;
            default:
                break;
        }
    }

    private void Patch(JsonElement root)
    {
        var path = root.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()!.TrimStart('/') : "";
        if (path.Length == 0)
        {
            return;
        }

        var hasValue = root.TryGetProperty("value", out var value);
        var count = _patchCounts[path] = _patchCounts.GetValueOrDefault(path) + 1;
        _merged[path] = hasValue && value.ValueKind != JsonValueKind.Null ? JsonNode.Parse(value.GetRawText()) : null;
        if (hasValue)
        {
            Special(path, value, "patch");
        }

        if (count == 1)
        {
            _firstPatches[path] = hasValue ? GsxProbeShapes.PatchValue(path, value) : null;
            _log($"patch /{path} (first; {(hasValue ? GsxProbeShapes.TypeOf(value) : "no value")})");
        }
    }

    private void Event(JsonElement root)
    {
        var topic = root.TryGetProperty("topic", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "(no topic)";
        if (topic == "engine")
        {
            var entry = new JsonObject { ["atUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) };
            foreach (var flag in (string[])["gsxRunning", "restarting"])
            {
                if (root.TryGetProperty(flag, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    entry[flag] = value.GetBoolean();
                }
            }

            _events.Add(entry);
            _log($"event engine: {entry.ToJsonString()}");
            return;
        }

        if (topic == "startup" && root.TryGetProperty("model", out var model))
        {
            Special("startup", model, "event");
        }

        _otherEvents[topic] = _otherEvents.GetValueOrDefault(topic) + 1;
    }

    /// <summary>state.get's snapshot against the first snapshot with every patch applied —
    /// entry by entry; only the NAMES of entries that differ are kept.</summary>
    private void CompareStateGet(JsonElement root)
    {
        var fresh = GsxProbeShapes.StateEntries(root).ToDictionary(m => m.Name, m => JsonNode.Parse(m.Value.GetRawText()), StringComparer.Ordinal);
        var differing = new List<string>();
        foreach (var name in fresh.Keys.Union(_merged.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            fresh.TryGetValue(name, out var now);
            _merged.TryGetValue(name, out var merged);
            if (!JsonNode.DeepEquals(now, merged))
            {
                differing.Add(name);
            }
        }

        _stateGet = new JsonObject
        {
            ["answered"] = true,
            ["equalsSnapshotPlusPatches"] = differing.Count == 0,
            ["differingEntries"] = new JsonArray([.. differing.Select(d => (JsonNode?)JsonValue.Create(d))]),
        };
        _log(differing.Count == 0
            ? "state.get: the same as the snapshot plus the patches"
            : $"state.get: differs from the snapshot plus the patches in: {string.Join(", ", differing)}");
    }

    private JsonObject Build(Uri uri)
    {
        var patches = new JsonObject();
        foreach (var (name, count) in _patchCounts)
        {
            patches[name] = count;
        }

        var other = new JsonObject();
        foreach (var (topic, count) in _otherEvents)
        {
            other[topic] = count;
        }

        var capture = new JsonObject
        {
            ["connected"] = true,
            ["uri"] = uri.ToString(),
            ["framesReceived"] = _frames,
            ["framesUnreadable"] = _unreadable,
            ["hello"] = _hello,
            ["snapshot"] = _snapshot,
            ["settings"] = _settings,
            ["handlerData"] = _handlerData,
            ["startupSids"] = _sids,
            ["patchCounts"] = patches,
            ["firstPatches"] = _firstPatches,
            ["engineEvents"] = _events,
            ["otherEvents"] = other,
            ["summary"] = GsxProbeShapes.Summary(_snapshotEntries, _sidJsonType, _settings),
        };

        // Does GSX know the stand? From the state as it stood at the end of the run.
        var flags = GsxProbeShapes.ParkingFlags(
            _merged.GetValueOrDefault("parking"), _merged.GetValueOrDefault("handlerData"),
            _merged.GetValueOrDefault("menuShown"), _merged.GetValueOrDefault("menu"));
        var summary = capture["summary"]!.AsObject();
        summary["parkingRecognised"] = flags.ParkingRecognised;
        summary["positionMenuShown"] = flags.PositionMenuShown;
        _log($"parking recognised: {flags.ParkingRecognised} (parking = {(_merged.GetValueOrDefault("parking") is { } parking ? parking.ToJsonString() : "none")}, handlerData.gate {(flags.ParkingRecognised || (_merged.GetValueOrDefault("handlerData") as JsonObject)?["gate"] is JsonObject ? "present" : "absent")})");
        _log($"position menu shown: {flags.PositionMenuShown} (menuShown = {_merged.GetValueOrDefault("menuShown")?.ToJsonString() ?? "none"}, menu title = \"{flags.MenuTitle}\")");
        if (_stateGet is not null)
        {
            capture["stateGet"] = _stateGet;
        }

        if (_snapshot is null)
        {
            _log("no snapshot arrived — GSX did not answer the subscribe");
        }

        return capture;
    }
}
