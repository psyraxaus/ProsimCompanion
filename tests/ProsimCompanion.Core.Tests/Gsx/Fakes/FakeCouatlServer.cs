using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ProsimCompanion.Core.Tests.Gsx.Fakes;

/// <summary>
/// A fake Couatl Remote API v2 server for end-to-end client tests (2026-12-08): a raw TCP
/// listener on loopback that performs the WebSocket upgrade by hand (the
/// <c>Mixer/FakeBridgeServer</c> pattern — no HttpListener URL ACL, no Kestrel) and then speaks
/// wire protocol 1 the way the manual's typical session does (GSX manual 4.1.2 p.291-292
/// App. E): <c>hello</c> first, a <c>result</c> and a full <c>snapshot</c> on <c>subscribe</c>,
/// a <c>result</c> per <c>command</c>. A test can push patches and events, answer commands by
/// hand, split a message over several WebSocket frames, and drop the socket the way an engine
/// restart does (p.290 §24.2). Every frame the server sends carries the envelope
/// (<c>"v"</c>, <c>"ts"</c>, p.269 §5); every frame it receives is queued per session.
/// </summary>
internal sealed class FakeCouatlServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<FakeCouatlSession> _sessions = Channel.CreateUnbounded<FakeCouatlSession>();
    private Task? _acceptLoop;

    /// <summary>The envelope's <c>"v"</c> on every frame (1; another value tests the guard).</summary>
    public int EnvelopeVersion { get; set; } = 1;

    /// <summary><c>hello.protocol</c>.</summary>
    public int Protocol { get; set; } = 1;

    /// <summary><c>hello.gsxRunning</c>.</summary>
    public bool GsxRunning { get; set; } = true;

    /// <summary><c>hello.authRequired</c>; null leaves the field out.</summary>
    public bool? AuthRequired { get; set; } = false;

    /// <summary><c>hello.capabilities</c> — the manual's list (p.270 §6).</summary>
    public List<string> Capabilities { get; } =
        ["state", "services", "menu", "prompts", "billing", "settings", "handlerData", "handlerSet", "handlerAttributes", "gate"];

    /// <summary>The state model sent as the snapshot on <c>subscribe</c>: top-level keys inline
    /// beside the envelope (p.270-271 §8). Starts as a small version of the manual's example;
    /// tests replace or add keys before the client connects (or between two sessions).</summary>
    public JsonObject State { get; } = new()
    {
        ["services"] = new JsonArray(
            new JsonObject { ["id"] = "Refueling", ["displayName"] = "Refuel", ["state"] = "available", ["stateRaw"] = 1, ["canTrigger"] = true, ["progressText"] = "" },
            new JsonObject { ["id"] = "Boarding", ["displayName"] = "Boarding", ["state"] = "unavailable", ["stateRaw"] = 2, ["canTrigger"] = false, ["progressText"] = "" }),
        ["menuShown"] = false,
        ["menu"] = new JsonObject { ["title"] = "", ["entries"] = new JsonArray() },
        ["message"] = new JsonObject { ["text"] = "", ["visible"] = false },
        ["simbrief"] = new JsonObject { ["status"] = "loaded", ["error"] = "", ["gen"] = 3 },
        ["startup"] = new JsonObject { ["active"] = false, ["bars"] = new JsonArray(), ["sid"] = 123456 },
        ["handlerData"] = new JsonObject { ["airport"] = new JsonObject { ["icao"] = "KJFK" }, ["gate"] = null },
    };

    /// <summary>When true (default) a <c>subscribe</c> is answered with <c>result ok</c> and the
    /// snapshot, as §7 says; false leaves it to the test.</summary>
    public bool AutoAnswerSubscribe { get; set; } = true;

    /// <summary>When true (default) every <c>command</c> is answered: with the code scripted
    /// for its verb in <see cref="ResultCodes"/>, else <c>ok</c>. False leaves it to the test.</summary>
    public bool AutoAnswerCommands { get; set; } = true;

    /// <summary>Verb → result code. <c>"ok"</c> answers <c>ok: true</c>; anything else answers
    /// <c>ok: false</c> with <c>error.code</c> (p.281 §11).</summary>
    public Dictionary<string, string> ResultCodes { get; } = new(StringComparer.Ordinal);

    /// <summary>Into how many WebSocket frames each server message is cut (1 = one frame).</summary>
    public int FramesPerMessage { get; set; } = 1;

    public int Port { get; private set; }

    public List<FakeCouatlSession> Sessions { get; } = [];

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    /// <summary>The next client session that completed the WebSocket upgrade (the hello has
    /// been sent to it), or a timeout.</summary>
    public async Task<FakeCouatlSession> NextSessionAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await _sessions.Reader.ReadAsync(cts.Token);
    }

    /// <summary>One frame with the envelope in front: <c>{ "v", "type", "ts", …body }</c>.</summary>
    public string Envelope(string type, JsonObject? body = null)
    {
        var frame = new JsonObject
        {
            ["v"] = EnvelopeVersion,
            ["type"] = type,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        if (body is not null)
        {
            foreach (var (name, value) in body.ToList())
            {
                frame[name] = value?.DeepClone();
            }
        }

        return frame.ToJsonString();
    }

    internal string HelloFrame()
    {
        var body = new JsonObject
        {
            ["protocol"] = Protocol,
            ["engine"] = "couatl",
            ["sim"] = "MSFS",
            ["gsxRunning"] = GsxRunning,
            ["capabilities"] = new JsonArray([.. Capabilities.Select(c => JsonValue.Create(c))]),
        };
        if (AuthRequired is { } authRequired)
        {
            body["authRequired"] = authRequired;
        }

        return Envelope("hello", body);
    }

    internal string SnapshotFrame()
    {
        lock (State)
        {
            return Envelope("snapshot", State);
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = HandleAsync(tcp);
        }
    }

    private async Task HandleAsync(TcpClient tcp)
    {
        try
        {
            var stream = tcp.GetStream();
            var upgradeToken = await ReadUpgradeTokenAsync(stream, _cts.Token);
            if (upgradeToken is null)
            {
                tcp.Dispose();
                return;
            }

            // RFC 6455 §4.2.2 mandates SHA-1 for the accept value — not a security use.
#pragma warning disable CA5350
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(upgradeToken + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
            var response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _cts.Token);

            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            var session = new FakeCouatlSession(this, socket, tcp);
            lock (Sessions)
            {
                Sessions.Add(session);
            }

            // The server speaks first (p.270 §6).
            await session.SendAsync(HelloFrame());
            await _sessions.Writer.WriteAsync(session, _cts.Token);
            await session.RunAsync(_cts.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Session over — the client dropped, the test dropped it, or the server is stopping.
        }
    }

    private static async Task<string?> ReadUpgradeTokenAsync(NetworkStream stream, CancellationToken ct)
    {
        const string Header = "Sec-WebSocket-Key:";
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                return null;
            }

            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
            {
                continue;
            }

            foreach (var line in text[..end].Split("\r\n"))
            {
                if (line.StartsWith(Header, StringComparison.OrdinalIgnoreCase))
                {
                    return line[Header.Length..].Trim();
                }
            }

            return null;
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        FakeCouatlSession[] sessions;
        lock (Sessions)
        {
            sessions = [.. Sessions];
        }

        foreach (var session in sessions)
        {
            session.Dispose();
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
    }
}

/// <summary>One accepted connection of the fake Couatl server.</summary>
internal sealed class FakeCouatlSession : IDisposable
{
    private readonly FakeCouatlServer _server;
    private readonly WebSocket _socket;
    private readonly TcpClient _tcp;
    private readonly Channel<JsonObject> _frames = Channel.CreateUnbounded<JsonObject>();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public FakeCouatlSession(FakeCouatlServer server, WebSocket socket, TcpClient tcp)
    {
        _server = server;
        _socket = socket;
        _tcp = tcp;
    }

    /// <summary>Every frame the client sent on this session, in order.</summary>
    public List<JsonObject> Received { get; } = [];

    public bool Closed { get; private set; }

    /// <summary>The next frame the client sends, or a timeout.</summary>
    public async Task<JsonObject> NextFrameAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await _frames.Reader.ReadAsync(cts.Token);
    }

    /// <summary>The next <c>command</c> frame the client sends (other frames are skipped).</summary>
    public async Task<JsonObject> NextCommandAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (true)
        {
            var frame = await _frames.Reader.ReadAsync(cts.Token);
            if (frame["type"]?.GetValue<string>() == "command")
            {
                return frame;
            }
        }
    }

    /// <summary>Sends one text message, cut into <see cref="FakeCouatlServer.FramesPerMessage"/>
    /// WebSocket frames (or <paramref name="frames"/>).</summary>
    public async Task SendAsync(string json, int? frames = null)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var parts = Math.Clamp(frames ?? _server.FramesPerMessage, 1, Math.Max(1, bytes.Length));
        var size = (int)Math.Ceiling(bytes.Length / (double)parts);

        await _sendLock.WaitAsync();
        try
        {
            for (var offset = 0; offset < bytes.Length; offset += size)
            {
                var count = Math.Min(size, bytes.Length - offset);
                await _socket.SendAsync(
                    new ArraySegment<byte>(bytes, offset, count),
                    WebSocketMessageType.Text,
                    endOfMessage: offset + count >= bytes.Length,
                    CancellationToken.None);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>A coarse patch: one top-level key replaced (p.271 §8). <paramref name="valueJson"/>
    /// null sends <c>value: null</c> (the key removed).</summary>
    public Task SendPatchAsync(string stateEntry, string? valueJson, int? frames = null)
        => SendAsync(
            _server.Envelope("patch", new JsonObject
            {
                ["path"] = "/" + stateEntry.TrimStart('/'),
                ["value"] = valueJson is null ? null : JsonNode.Parse(valueJson),
            }),
            frames);

    /// <summary>The engine event (p.280 §9); <paramref name="restarting"/> true is the
    /// pre-restart heads-up sent with <c>gsxRunning: false</c> before the socket drops.</summary>
    public Task SendEngineEventAsync(bool gsxRunning, bool restarting = false)
    {
        var body = new JsonObject { ["topic"] = "engine", ["gsxRunning"] = gsxRunning };
        if (restarting)
        {
            body["restarting"] = true;
        }

        return SendAsync(_server.Envelope("event", body));
    }

    /// <summary>A startup progress event (p.280 §9) — the client ignores this topic today.</summary>
    public Task SendStartupEventAsync(string modelJson)
        => SendAsync(_server.Envelope("event", new JsonObject { ["topic"] = "startup", ["model"] = JsonNode.Parse(modelJson) }));

    /// <summary>A command result (p.281 §11): <c>"ok"</c> → <c>ok: true</c>; another code →
    /// <c>ok: false</c> with <c>error { code, message }</c>.</summary>
    public Task SendResultAsync(string? id, string code = "ok", JsonObject? payload = null)
    {
        var body = new JsonObject();
        if (id is not null)
        {
            body["id"] = id;
        }

        if (code == "ok")
        {
            body["ok"] = true;
            if (payload is not null)
            {
                body["payload"] = payload;
            }
        }
        else
        {
            body["ok"] = false;
            body["error"] = new JsonObject { ["code"] = code, ["message"] = $"fake server: {code}" };
        }

        return SendAsync(_server.Envelope("result", body));
    }

    /// <summary>Drops the connection without a close handshake — the engine tearing down.</summary>
    public void Drop()
    {
        Closed = true;
        _socket.Abort();
        _tcp.Dispose();
    }

    public void Dispose()
    {
        Drop();
        _socket.Dispose();
        _sendLock.Dispose();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (_socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (JsonNode.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)) is not JsonObject frame)
                {
                    continue;
                }

                lock (Received)
                {
                    Received.Add(frame);
                }

                await _frames.Writer.WriteAsync(frame, ct);

                switch (frame["type"]?.GetValue<string>())
                {
                    case "subscribe" when _server.AutoAnswerSubscribe:
                        // §7: a result (no id), then — for the state channel — the full snapshot.
                        await SendResultAsync(id: null);
                        await SendAsync(_server.SnapshotFrame());
                        break;
                    case "command" when _server.AutoAnswerCommands:
                        var verb = frame["verb"]?.GetValue<string>() ?? "";
                        await SendResultAsync(
                            frame["id"]?.GetValue<string>(),
                            _server.ResultCodes.TryGetValue(verb, out var code) ? code : "ok");
                        break;
                    default:
                        break;
                }
            }
        }
        finally
        {
            Closed = true;
            _frames.Writer.TryComplete();
        }
    }
}
