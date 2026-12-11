using ProsimCompanion.Core.Day;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx.Menu;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>GSX manual audit 2026-12-08, finding GSX-A04: with
/// <c>gsx.simbriefReloadViaCommand</c> the SimBrief reload is GSX's own
/// <c>command.run RELOAD_SIMBRIEF</c>, confirmed on <c>simbrief.gen</c> (GSX manual 4.1.2 p.280
/// §10, p.273 §8.4). Off, the menu walk runs as before (GsxSimbriefReloadServiceTests).</summary>
public sealed class GsxSimbriefReloadCommandTests : IAsyncDisposable
{
    private const string GateMenu = "Activate Services at Gate D57";

    private readonly string _dir = Directory.CreateTempSubdirectory("pc-reload-cmd-").FullName;
    private readonly JsonlEventLog _eventLog;
    private readonly FakeGsxRemoteApi _api = new();
    private readonly Mock<IFlightPhaseSource> _flight = new();
    private readonly OfpStore _ofp = new();
    private readonly GsxOptions _options = new() { MenuOpenTimeoutMs = 300, IntentVerifyTimeoutMs = 300, SimbriefReloadViaCommand = true };
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly ProsimCompanion.Gsx.Automation.DepartureCycleLatches _latches = new();
    private readonly GsxSimbriefReloadService _service;
    private readonly DutyDaySignals _dutyDay = new();
    private bool _airborne;
    private string _commandRunCode = "ok";
    private bool _bumpGenOnCommand = true;

    public GsxSimbriefReloadCommandTests()
    {
        _eventLog = new JsonlEventLog(_dir, NullLogger<JsonlEventLog>.Instance);
        _flight.SetupGet(f => f.CurrentPhase).Returns(FlightPhase.Preflight);
        _flight.Setup(f => f.Snapshot()).Returns(() => new FlightStateView(
            FlightPhase.Preflight,
            new FlightDataSnapshot { IsValid = true, OnGround = true, ParkBrakeSet = true },
            _airborne,
            true));

        var options = new FakeOptionsMonitor(_options);
        _service = new GsxSimbriefReloadService(
            _api,
            new GsxMenuIntentExecutor(_api, new GsxMenuOpener(_api, Mock.Of<ISimVars>(), NullLogger<GsxMenuOpener>.Instance), options, NullLogger<GsxMenuIntentExecutor>.Instance),
            _ofp,
            _flight.Object,
            options,
            _diagnostics,
            _eventLog,
            NullLogger<GsxSimbriefReloadService>.Instance,
            _latches,
            new AfterDutyQuiet(_dutyDay, _ofp))
        {
            CommandConfirmWindow = TimeSpan.FromMilliseconds(400),
        };

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        Simbrief(gen: 3);
        _api.OnCommand = Gsx;
    }

    public async ValueTask DisposeAsync()
    {
        _service.Dispose();
        await _eventLog.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private void Simbrief(int gen, string status = "loaded", string error = "")
        => _api.Mirror.ApplyState("simbrief", new JsonObject { ["status"] = status, ["error"] = error, ["gen"] = gen });

    /// <summary>GSX: command.run answers <see cref="_commandRunCode"/> and, when ok, completes
    /// the reload (simbrief.gen + 1); the menu side has a SimBrief line on the gate menu.</summary>
    private GsxCommandResult Gsx(string verb, JsonObject? args)
    {
        switch (verb)
        {
            case "command.run":
                if (_commandRunCode != "ok")
                {
                    return GsxCommandResult.Synthetic(_commandRunCode);
                }

                if (_bumpGenOnCommand)
                {
                    Simbrief((_api.Mirror.SimbriefGen ?? 0) + 1);
                }

                break;
            case "menu.open":
                _api.Mirror.ApplyState("menu", new JsonObject
                {
                    ["title"] = GateMenu,
                    ["entries"] = new JsonArray("Reposition Aircraft", "SimBrief"),
                });
                _api.Mirror.ApplyState("menuShown", JsonValue.Create(true));
                break;
            case "menu.pick":
                _api.Mirror.ApplyState("handlerData", new JsonObject { ["airport"] = new JsonObject { ["icao"] = "EGLL" } });
                break;
            case "menu.close":
                _api.Mirror.ApplyState("menuShown", JsonValue.Create(false));
                break;
        }

        return new GsxCommandResult(true, "ok", null, null);
    }

    private int Count(string verb)
    {
        lock (_api.Commands)
        {
            return _api.Commands.Count(c => c.Verb == verb);
        }
    }

    private async Task<List<JsonElement>> ReloadEventsAsync()
    {
        await _eventLog.DisposeAsync();
        return File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "gsx-simbrief-reload")
            .Select(e => e.GetProperty("payload"))
            .ToList();
    }

    [Fact]
    public async Task OptionOn_SendsExactlyTheReloadCommand_AndAHigherGenConfirms()
    {
        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Contains("simbrief.gen 3 → 4", outcome.Detail);
        var sent = Assert.Single(_api.Commands);
        Assert.Equal("command.run", sent.Verb);
        Assert.Equal("""{"command":"RELOAD_SIMBRIEF"}""", sent.Args!.ToJsonString());

        var reload = Assert.Single(await ReloadEventsAsync());
        Assert.Equal("command", reload.GetProperty("method").GetString());
        Assert.Equal(3, reload.GetProperty("genBefore").GetInt32());
        Assert.Equal(4, reload.GetProperty("genAfter").GetInt32());
        Assert.Equal("Reloaded", reload.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task OptionOn_NoGenIncreaseInTheWindow_IsSentUnconfirmed()
    {
        _bumpGenOnCommand = false;

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.SentUnconfirmed, outcome.Status);
        Assert.Equal(1, Count("command.run"));
        Assert.Equal(0, Count("menu.open")); // acknowledged: never a menu walk on top
    }

    [Fact]
    public async Task OptionOn_TheCamelCaseSimBriefKey_DoesNotDisturbTheCounter()
    {
        // GSX manual 4.1.2 p.273 §8.7: "simBrief" is the flight-plan summary, another object.
        _api.Mirror.ApplyState("simBrief", new JsonObject { ["origin"] = "EGLL", ["destination"] = "EHAM" });

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Contains("simbrief.gen 3 → 4", outcome.Detail);
    }

    [Fact]
    public async Task OptionOn_GsxReportsAnError_IsNotPerformed_WithGsxsText()
    {
        _api.OnCommand = (verb, _) =>
        {
            if (verb == "command.run")
            {
                Simbrief(4, status: "error", error: "SimBrief username not set");
            }

            return new GsxCommandResult(true, "ok", null, null);
        };

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, outcome.Status);
        Assert.Contains("SimBrief username not set", outcome.Detail);
    }

    [Theory]
    [InlineData("unknown_verb")]
    [InlineData("bad_args")]
    public async Task CommandUnknownToGsx_WalksTheMenu_ThisAttemptAndTheNext_UntilANewGsxSession(string code)
    {
        _commandRunCode = code;

        var first = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, first.Status);
        Assert.Equal(1, Count("command.run"));
        Assert.Equal(1, Count("menu.pick")); // the walk took over in the same attempt

        var second = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, second.Status);
        Assert.Equal(1, Count("command.run")); // not asked again in this GSX session
        Assert.Equal(2, Count("menu.pick"));

        // A new GSX session: the connection drops and comes back with a new hello.
        _service.Start();
        _api.RaiseReadiness(GsxReadiness.Disconnected);
        _api.RaiseReadiness(GsxReadiness.Ready);
        _commandRunCode = "ok";

        var third = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, third.Status);
        Assert.Equal(2, Count("command.run"));
        Assert.Equal(2, Count("menu.pick"));

        var events = await ReloadEventsAsync();
        Assert.Equal(["menu", "menu", "command"], events.Select(e => e.GetProperty("method").GetString()));
    }

    [Theory]
    [InlineData("gsx_not_running")]
    [InlineData("timeout")]
    [InlineData("not_available")]
    public async Task OtherRefusals_AreNotPerformed_AndDoNotFallBackToTheMenu(string code)
    {
        _commandRunCode = code;

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, outcome.Status);
        Assert.Contains(code, outcome.Detail);
        Assert.Equal(0, Count("menu.open"));

        _commandRunCode = "ok"; // the command is tried again next time
        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, (await _service.ReloadAsync("web")).Status);
        Assert.Equal(2, Count("command.run"));
    }

    [Fact]
    public async Task OptionOff_WalksTheMenu_AndSendsNoCommand()
    {
        _options.SimbriefReloadViaCommand = false;

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Equal(0, Count("command.run"));
        Assert.Equal(1, Count("menu.pick"));

        var reload = Assert.Single(await ReloadEventsAsync());
        Assert.Equal("menu", reload.GetProperty("method").GetString());
        Assert.False(reload.TryGetProperty("genBefore", out _));
    }

    [Fact]
    public async Task Automatic_NewOfp_UsesTheCommand_OncePerRequestId()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        _service.Start(); // the OFP "A" in the store counts as new for this GSX session

        await WaitForAsync(() => Count("command.run") == 1);
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" }); // the same plan again
        await Task.Delay(200);
        Assert.Equal(1, Count("command.run"));

        _ofp.Set(new OfpData { RequestId = "B", OriginIcao = "EGLL" });
        await WaitForAsync(() => Count("command.run") == 2);
        Assert.Equal(0, Count("menu.open"));
    }

    [Fact]
    public async Task Automatic_ThePlanJustFlown_IsNotANewOfp_AfterACouatlRestart_ANewPlanIdIs()
    {
        // 2026-12-11: plan 196419102 reloaded at EFHK; Couatl restarted in flight at 05:40Z
        // (the plan became pending again); 06:25:40Z at LGTS 'gsx-simbrief-reload' trigger
        // "new OFP" for the same 196419102.
        _options.ReloadSimbriefOnNewOfp = true;
        _api.Mirror.ApplyState("startup", new JsonObject { ["sid"] = 1657762767 });
        _service.Start();
        await WaitForAsync(() => Count("command.run") == 1);

        _airborne = true; // the flight
        _api.Mirror.ApplyState("startup", new JsonObject { ["sid"] = 1671276741 });
        await Task.Delay(300);
        Assert.Equal(1, Count("command.run"));

        _ofp.Set(new OfpData { RequestId = "B", OriginIcao = "LGTS" });
        await WaitForAsync(() => Count("command.run") == 2);
    }

    [Fact]
    public async Task Automatic_ACouatlRestartBeforeTheFlight_ReadsTheSamePlanAgain()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        _api.Mirror.ApplyState("startup", new JsonObject { ["sid"] = 1 });
        _service.Start();
        await WaitForAsync(() => Count("command.run") == 1);

        _api.Mirror.ApplyState("startup", new JsonObject { ["sid"] = 2 }); // a new GSX session at the departure stand

        await WaitForAsync(() => Count("command.run") == 2);
    }

    [Fact]
    public async Task Automatic_AfterTheEndOfDuty_NothingIsReloaded_UntilAnotherPlan()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        _dutyDay.RaiseDayEnded(new DutyDayEnded("day-20261211", "web", DateTimeOffset.UtcNow)); // plan "A" is the plan of the day that ended
        _service.Start();
        await Task.Delay(300);
        Assert.Equal(0, Count("command.run"));

        _ofp.Set(new OfpData { RequestId = "B", OriginIcao = "LGTS" });
        await WaitForAsync(() => Count("command.run") == 1);
    }

    [Theory]
    [InlineData(3, 4, true)]
    [InlineData(null, 1, true)]   // the key appeared with the first completed reload
    [InlineData(3, 3, false)]
    [InlineData(3, 2, false)]
    [InlineData(3, null, false)]
    [InlineData(null, null, false)]
    public void GenIncreased_OnlyWhenTheCounterWentUp(int? before, int? after, bool expected)
        => Assert.Equal(expected, GsxSimbriefReloadService.GenIncreased(before, after));

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }

    private sealed class FakeOptionsMonitor(GsxOptions value) : IOptionsMonitor<GsxOptions>
    {
        public GsxOptions CurrentValue { get; } = value;
        public GsxOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<GsxOptions, string?> listener) => null;
    }
}
