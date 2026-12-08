using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Logging;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Protocol;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// The first tests that drive <see cref="GsxRemoteApiClient"/> over a real WebSocket, against
/// <see cref="FakeCouatlServer"/> (2026-12-08). They follow the manual's typical session (GSX
/// manual 4.1.2 p.291-292 App. E) and its restart lifecycle (p.290 §24.2). Every wait has a
/// timeout, so a hang fails the test instead of blocking the run.
/// </summary>
public sealed class GsxRemoteApiClientEndToEndTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Connect_Hello_Subscribe_Snapshot_IsReady_AndTheMirrorHoldsTheServices()
    {
        await using var server = new FakeCouatlServer();
        server.Start();
        await using var fixture = ClientFixture.Start(server);

        var session = await server.NextSessionAsync(Wait);
        var subscribe = await session.NextFrameAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.Ready && fixture.Client.Mirror.Services.Count == 2);

        // Client frames are minimal: type + channels, no "v", no "ts" (p.269 §5).
        Assert.Equal("""{"type":"subscribe","channels":["state"]}""", subscribe.ToJsonString());
        Assert.Equal(GsxServiceState.Callable, fixture.Client.Mirror.Services["Refueling"].State);
        Assert.True(fixture.Client.Mirror.Services["Refueling"].CanTrigger);
        Assert.Equal(GsxServiceState.NotAvailable, fixture.Client.Mirror.Services["Boarding"].State);
        Assert.Equal("KJFK", fixture.Client.Mirror.AirportIcao);
        Assert.Equal(3, fixture.Client.Mirror.SimbriefGen);
        Assert.True(fixture.Client.HasCapability("handlerSet"));
    }

    [Fact]
    public async Task NumericSid_AnnouncedRestart_Drop_Reconnect_RaisesSidChangedExactlyOnce()
    {
        // Commit A end to end: the sid is a JSON number, larger than int32 (p.275 §8.12).
        await using var server = new FakeCouatlServer();
        server.State["startup"] = JsonNode.Parse("""{ "active": false, "bars": [], "sid": 1718700000123 }""");
        server.Start();
        await using var fixture = ClientFixture.Start(server);
        var changes = new List<(string? Old, string? New)>();
        fixture.Client.Mirror.SidChanged += (oldSid, newSid) =>
        {
            lock (changes)
            {
                changes.Add((oldSid, newSid));
            }
        };

        var first = await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Mirror.StartupSid == "1718700000123");

        // §24.2 steps 1-3: the pre-restart signal, the drop, a new engine process.
        await first.SendEngineEventAsync(gsxRunning: false, restarting: true);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.ConnectedGsxNotRunning);
        lock (server.State)
        {
            server.State["startup"] = JsonNode.Parse("""{ "active": true, "bars": [ { "i": 1, "label": "Loading airports", "progress": 40 } ], "sid": 1718700009999 }""");
        }

        server.GsxRunning = false; // the listener is back before GSX is (§24.1)
        first.Drop();

        var second = await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Mirror.StartupSid == "1718700009999");
        await second.SendEngineEventAsync(gsxRunning: true);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.Ready);

        lock (changes)
        {
            Assert.Equal([("1718700000123", "1718700009999")], changes);
        }

        Assert.Equal(1, fixture.Log.Count(LogLevel.Information, "GSX engine restart announced; expecting reconnect"));
        // The drop was announced: no "unavailable" warning for it (quiet reconnect).
        Assert.Equal(0, fixture.Log.Count(LogLevel.Warning, "GSX Remote API unavailable"));
    }

    [Fact]
    public async Task HelloWithAuthRequired_LogsTheWarningOnce()
    {
        await using var server = new FakeCouatlServer { AuthRequired = true };
        server.Start();
        await using var fixture = ClientFixture.Start(server);

        await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.Ready && fixture.Client.Mirror.Services.Count == 2);

        Assert.Equal(1, fixture.Log.Count(LogLevel.Warning, "authRequired"));
    }

    [Fact]
    public async Task CommandAnsweredUnknownVerb_WarnsOncePerVerbPerSession()
    {
        await using var server = new FakeCouatlServer();
        server.ResultCodes["menu.open"] = "unknown_verb";
        server.ResultCodes["menu.close"] = "unknown_verb";
        server.ResultCodes["gate.select"] = "bad_args";
        server.Start();
        await using var fixture = ClientFixture.Start(server);
        var session = await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.Ready);

        var first = await fixture.Client.SendCommandAsync("menu.open", null);
        var again = await fixture.Client.SendCommandAsync("menu.open", null);
        Assert.False(first.Ok);
        Assert.Equal("unknown_verb", first.Code);
        Assert.Equal("unknown_verb", again.Code);
        Assert.Equal(1, fixture.Log.Count(LogLevel.Warning, "GSX does not know menu.open (unknown_verb)"));

        await fixture.Client.SendCommandAsync("menu.close", null);
        Assert.Equal(1, fixture.Log.Count(LogLevel.Warning, "GSX does not know menu.close (unknown_verb)"));

        // bad_args is worded as refused arguments, with what was sent (commit H).
        var refused = await fixture.Client.SendCommandAsync("gate.select", new JsonObject { ["gate"] = "" });
        Assert.Equal("bad_args", refused.Code);
        Assert.Equal(1, fixture.Log.Count(LogLevel.Warning, "GSX refused our arguments (bad_args) for gate.select"));
        Assert.Equal(0, fixture.Log.Count(LogLevel.Warning, "GSX does not know gate.select"));

        // The command frames as sent: an id, the verb, and no "args" member when there are none.
        var commands = session.Received.Where(f => f["type"]?.GetValue<string>() == "command").ToList();
        Assert.Equal(4, commands.Count);
        Assert.Equal("menu.open", commands[0]["verb"]!.GetValue<string>());
        Assert.False(commands[0].ContainsKey("args"));
        Assert.StartsWith("m-", commands[0]["id"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("""{"gate":""}""", commands[3]["args"]!.ToJsonString());

        // A new session (a new hello) may warn again.
        session.Drop();
        await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.Ready);
        await fixture.Client.SendCommandAsync("menu.open", null);
        Assert.Equal(2, fixture.Log.Count(LogLevel.Warning, "GSX does not know menu.open (unknown_verb)"));
    }

    [Fact]
    public async Task OneMessageSplitOverThreeFrames_IsParsedOnce()
    {
        await using var server = new FakeCouatlServer();
        server.Start();
        await using var fixture = ClientFixture.Start(server);
        var session = await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Client.Readiness == GsxReadiness.Ready && fixture.Client.Mirror.Services.Count == 2);

        var servicesUpdates = 0;
        fixture.Client.Mirror.Updated += entry =>
        {
            if (entry == "services")
            {
                Interlocked.Increment(ref servicesUpdates);
            }
        };

        await session.SendPatchAsync(
            "services",
            """[ { "id": "Refueling", "displayName": "Refuel", "state": "performing", "stateRaw": 5, "canTrigger": false, "progressText": "42%" } ]""",
            frames: 3);
        await ClientFixture.WaitForAsync(() => Volatile.Read(ref servicesUpdates) > 0);
        await session.SendPatchAsync("menuShown", "true"); // a second message, to prove the first ended cleanly
        await ClientFixture.WaitForAsync(() => fixture.Client.Mirror.MenuShown);

        Assert.Equal(1, Volatile.Read(ref servicesUpdates));
        var refuel = Assert.Single(fixture.Client.Mirror.Services).Value;
        Assert.Equal(GsxServiceState.Active, refuel.State);
        Assert.Equal("42%", refuel.ProgressText);
        Assert.Equal(0, fixture.Log.Count(LogLevel.Error, "Failed to process a GSX Remote API frame"));
    }

    [Fact]
    public async Task EnvelopeVersionOtherThanOne_HoldsTheClientNonReady()
    {
        await using var server = new FakeCouatlServer { EnvelopeVersion = 2 };
        server.Start();
        await using var fixture = ClientFixture.Start(server);

        var session = await server.NextSessionAsync(Wait);
        await ClientFixture.WaitForAsync(() => fixture.Log.Count(LogLevel.Warning, "speaks protocol 2") == 1);
        // Even a snapshot pushed at it changes nothing: frames of another version are not read.
        await session.SendAsync(server.SnapshotFrame());
        await Task.Delay(200);

        Assert.Equal(GsxReadiness.ConnectedGsxNotRunning, fixture.Client.Readiness);
        Assert.Empty(fixture.Client.Mirror.Services);
        Assert.Equal(1, fixture.Log.Count(LogLevel.Warning, "speaks protocol 2"));

        var result = await fixture.Client.SendCommandAsync("menu.open", null);
        Assert.Equal("gsx_not_running", result.Code); // the client's own refusal: nothing was sent
        Assert.DoesNotContain(session.Received, f => f["type"]?.GetValue<string>() == "command");
    }

    /// <summary>A real client pointed at the fake through the internal port seam, with the
    /// shortest reconnect wait the backoff allows (500 ms) and a log that can be counted.</summary>
    private sealed class ClientFixture : IAsyncDisposable
    {
        private ClientFixture(GsxRemoteApiClient client, ListLogger log)
        {
            Client = client;
            Log = log;
        }

        public GsxRemoteApiClient Client { get; }

        public ListLogger Log { get; }

        public static ClientFixture Start(FakeCouatlServer server)
        {
            var options = new GsxOptions { ReconnectIntervalMs = 500, ReconnectMaxIntervalMs = 500, CommandTimeoutMs = 3000 };
            var log = new ListLogger();
            var client = new GsxRemoteApiClient(
                new FixedMonitor(options),
                new ConnectionStatusStore(),
                new NoWireTrace(),
                log,
                () => server.Port);
            _ = client.StartAsync(CancellationToken.None);
            return new ClientFixture(client, log);
        }

        public static async Task WaitForAsync(Func<bool> condition)
        {
            var deadline = DateTimeOffset.UtcNow + Wait;
            while (!condition() && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.True(condition(), "the awaited client state was not reached in time");
        }

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(Wait);
            await Client.StopAsync(cts.Token);
            Client.Dispose();
        }
    }

    private sealed class ListLogger : ILogger<GsxRemoteApiClient>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((logLevel, formatter(state, exception)));
            }
        }

        public int Count(LogLevel level, string contains)
        {
            lock (_lines)
            {
                return _lines.Count(l => l.Level == level && l.Text.Contains(contains, StringComparison.Ordinal));
            }
        }
    }

    private sealed class NoWireTrace : IWireTrace
    {
        public bool Enabled => false;

        public void Trace(string channel, string direction, string payload)
        {
        }
    }

    private sealed class FixedMonitor(GsxOptions value) : IOptionsMonitor<GsxOptions>
    {
        public GsxOptions CurrentValue { get; } = value;

        public GsxOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<GsxOptions, string?> listener) => null;
    }
}
