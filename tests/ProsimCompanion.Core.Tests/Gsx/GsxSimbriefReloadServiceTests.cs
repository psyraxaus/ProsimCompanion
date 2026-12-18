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
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>The GSX SimBrief reload (2026-10-09): a keyword pick on the gate menu, verified by
/// the handlerData patch, once per OFP, at the gate only.</summary>
public sealed class GsxSimbriefReloadServiceTests : IAsyncDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pc-reload-").FullName;
    private readonly JsonlEventLog _eventLog;
    private readonly FakeGsxRemoteApi _api = new();
    private readonly Mock<ISimVars> _simVars = new();
    private readonly Mock<IFlightPhaseSource> _flight = new();
    private readonly OfpStore _ofp = new();
    private readonly GsxOptions _options = new() { MenuOpenTimeoutMs = 300, IntentVerifyTimeoutMs = 300 };
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly ProsimCompanion.Gsx.Automation.DepartureCycleLatches _latches = new();
    private readonly GsxSimbriefReloadService _service;

    public GsxSimbriefReloadServiceTests()
    {
        _eventLog = new JsonlEventLog(_dir, NullLogger<JsonlEventLog>.Instance);
        AtGate(FlightPhase.Preflight);
        var options = new FakeOptionsMonitor(_options);
        _service = new GsxSimbriefReloadService(
            _api,
            new GsxMenuIntentExecutor(_api, new GsxMenuOpener(_api, _simVars.Object, NullLogger<GsxMenuOpener>.Instance), options, NullLogger<GsxMenuIntentExecutor>.Instance),
            _ofp,
            _flight.Object,
            options,
            _diagnostics,
            _eventLog,
            NullLogger<GsxSimbriefReloadService>.Instance,
            _latches);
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

    private void AtGate(FlightPhase phase, bool engineRunning = false, double groundSpeed = 0)
    {
        _flight.SetupGet(f => f.CurrentPhase).Returns(phase);
        _flight.Setup(f => f.Snapshot()).Returns(new FlightStateView(
            phase,
            new FlightDataSnapshot { IsValid = true, OnGround = true, ParkBrakeSet = true, AnyEngineRunning = engineRunning, GroundSpeedKt = groundSpeed },
            false,
            true));
    }

    private void ShowMenu(string title, params string[] entries)
    {
        _api.Mirror.ApplyState("menu", new JsonObject
        {
            ["title"] = title,
            ["entries"] = new JsonArray([.. entries.Select(e => JsonValue.Create(e))]),
        });
        _api.Mirror.ApplyState("menuShown", JsonValue.Create(true));
    }

    /// <summary>GSX opens the gate menu on menu.open and, on the SimBrief pick, patches
    /// handlerData (integration guide §8.13) while re-showing the same menu.</summary>
    private void GsxWithSimbriefLine(bool patchHandlerData = true)
        => _api.OnCommand = (verb, args) =>
        {
            if (verb == "menu.open")
            {
                ShowMenu("Activate Services at Gate D57", "Reposition Aircraft", "Operate Jetway", "SimBrief", "Customize airplane");
            }

            if (verb == "menu.pick")
            {
                Assert.Equal(2, (int?)args?["index"]);
                if (patchHandlerData)
                {
                    _api.Mirror.ApplyState("handlerData", new JsonObject { ["airport"] = new JsonObject { ["icao"] = "EGLL" } });
                }
            }

            if (verb == "menu.close")
            {
                _api.Mirror.ApplyState("menuShown", JsonValue.Create(false));
            }

            return new GsxCommandResult(true, "ok", null, null);
        };

    [Fact]
    public async Task Manual_AtTheGate_PicksTheSimbriefLine_AndReportsReloaded()
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        GsxWithSimbriefLine();

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Contains("handler data patched", outcome.Detail);
        Assert.Contains(_api.Commands, c => c.Verb == "menu.pick");
        Assert.Contains(_api.Commands, c => c.Verb == "menu.close"); // we opened it, we close it
        Assert.Contains(_diagnostics.Snapshot().RecentDecisions, d => d.Action == "SimBrief reload" && d.Reason.StartsWith("web: Reloaded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Manual_PickAcknowledgedWithoutAnySignal_IsSentUnconfirmed()
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        GsxWithSimbriefLine(patchHandlerData: false);

        var outcome = await _service.ReloadAsync("command");

        Assert.Equal(GsxSimbriefReloadStatus.SentUnconfirmed, outcome.Status);
        Assert.Contains(_api.Commands, c => c.Verb == "menu.pick");
    }

    [Fact]
    public async Task NoSimbriefLine_AndNoAdditionalServices_IsNotPerformed_RowMissing()
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        _api.OnCommand = (verb, _) =>
        {
            if (verb == "menu.open")
            {
                ShowMenu("Activate Services at Gate D57", "Reposition Aircraft", "Operate Jetway");
            }
            if (verb == "menu.close")
            {
                _api.Mirror.ApplyState("menuShown", JsonValue.Create(false));
            }
            return new GsxCommandResult(true, "ok", null, null);
        };

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, outcome.Status);
        Assert.Contains("no SimBrief row", outcome.Detail);
        Assert.DoesNotContain(_api.Commands, c => c.Verb == "menu.pick");
        Assert.Contains(_api.Commands, c => c.Verb == "menu.close"); // we opened it, we close it (issue #174)
        Assert.True(_diagnostics.Snapshot().SimbriefReload?.RowMissing);
    }

    private const string NextPage = "Next Page ▶";

    /// <summary>GSX as recorded on 2026-10-11 (EGCC): the gate menu with "Additional Services ▶",
    /// its page 1 without a SimBrief row and a "Next Page ▶"; page 2 as the test decides.</summary>
    private void GsxWithAdditionalServices(bool rowOnPageTwo)
        => _api.OnCommand = (verb, args) =>
        {
            switch (verb)
            {
                case "menu.open":
                    ShowMenu("Activate Services at EGCC/Manchester", "Request Deboarding", "Request Catering service", "Request Refueling", "Request Boarding",
                        "Prepare for Push-back and Departure", "No Jetways here", "Operate Stairs", "Additional Services ▶", "Customize this Parking position", "Reposition Aircraft");
                    break;
                case "menu.pick":
                    var entry = _api.Mirror.Menu!.Entries[args!["index"]!.GetValue<int>()];
                    if (entry.StartsWith("Additional Services", StringComparison.Ordinal))
                    {
                        ShowMenu("Additional Services", "Request GPU", "Request DeIce", "Request Lavatory service", "Request Water service", "Request Cleaning service",
                            "Cameras ▶", "Show EGCC airport diagram", "Spawn vehicle (debug) ▶", NextPage, "↑ Back");
                    }
                    else if (entry == NextPage)
                    {
                        ShowMenu("Additional Services", rowOnPageTwo ? "Reload Simbrief" : "Handler Script Editor", "↑ Back");
                    }
                    else if (entry == "Reload Simbrief")
                    {
                        _api.Mirror.ApplyState("handlerData", new JsonObject { ["airport"] = new JsonObject { ["icao"] = "EGCC" } });
                    }
                    break;
                case "menu.close":
                    _api.Mirror.ApplyState("menuShown", JsonValue.Create(false));
                    break;
            }

            return new GsxCommandResult(true, "ok", null, null);
        };

    private List<int> Picks() => _api.Commands.Where(c => c.Verb == "menu.pick").Select(c => c.Args!["index"]!.GetValue<int>()).ToList();

    [Fact]
    public async Task RowOnAdditionalServicesPageTwo_IsWalkedTo_AndReloaded()
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGCC" });
        GsxWithAdditionalServices(rowOnPageTwo: true);

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Equal([7, 8, 0], Picks());                                 // Additional Services, Next Page, Reload Simbrief
        Assert.Contains("'Additional Services'", outcome.Detail);
        Assert.Contains(_api.Commands, c => c.Verb == "menu.close");
        Assert.False(_diagnostics.Snapshot().SimbriefReload?.RowMissing);
    }

    [Fact]
    public async Task RowOnNoPage_IsRowMissing_SaidOnce_AndNotRetriedForThatOfp()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        GsxWithAdditionalServices(rowOnPageTwo: false);
        _service.Start();

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGCC" });
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && _diagnostics.Snapshot().SimbriefReload is null)
        {
            await Task.Delay(25);
        }

        var view = _diagnostics.Snapshot().SimbriefReload;
        Assert.NotNull(view);
        Assert.True(view.RowMissing);
        Assert.Equal([7, 8], Picks());                                    // both hops, no row pick
        Assert.Contains(_api.Commands, c => c.Verb == "menu.close");
        Assert.Single(_api.Commands, c => c.Verb == "menu.open");

        _flight.Raise(f => f.PhaseChanged += null, _flight.Object, new FlightPhaseChangedEventArgs(FlightPhase.ColdAndDark, FlightPhase.Preflight));
        await Task.Delay(200);
        Assert.Single(_api.Commands, c => c.Verb == "menu.open");         // same OFP: no second walk
    }

    [Fact]
    public async Task PageBound_LimitsTheWalk()
    {
        _options.SimbriefReloadMenuPages = 0;
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGCC" });
        GsxWithAdditionalServices(rowOnPageTwo: true);

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, outcome.Status);
        Assert.Equal([7], Picks());                                       // Additional Services page 1 read, no page turn
    }

    [Theory]
    [InlineData(FlightPhase.Cruise, false, 0)]
    [InlineData(FlightPhase.TaxiOut, false, 12)]
    [InlineData(FlightPhase.Preflight, true, 0)]
    public async Task NotParkedAtTheGate_IsRefused_WithoutTouchingTheMenu(FlightPhase phase, bool engine, double gs)
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        AtGate(phase, engine, gs);
        GsxWithSimbriefLine();

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, outcome.Status);
        Assert.Empty(_api.Commands);
    }

    [Fact]
    public async Task NoOfp_OrGsxNotReady_IsRefused()
    {
        GsxWithSimbriefLine();
        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, (await _service.ReloadAsync("web")).Status);

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        _api.Readiness = GsxReadiness.ConnectedGsxNotRunning;
        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, (await _service.ReloadAsync("web")).Status);
        Assert.Empty(_api.Commands);
    }

    [Fact]
    public async Task Automatic_RunsOncePerOfpRequestId_OnlyWhenTheOptionIsOn()
    {
        GsxWithSimbriefLine();
        _service.Start();

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        await Task.Delay(200);
        Assert.Empty(_api.Commands); // option off by default

        _options.ReloadSimbriefOnNewOfp = true;
        _ofp.Set(new OfpData { RequestId = "B", OriginIcao = "EGLL" });
        await WaitForPicksAsync(1);
        Assert.Single(_api.Commands, c => c.Verb == "menu.pick");

        _ofp.Set(new OfpData { RequestId = "B", OriginIcao = "EGLL" }); // same plan again
        await Task.Delay(200);
        Assert.Single(_api.Commands, c => c.Verb == "menu.pick");

        _ofp.Set(new OfpData { RequestId = "C", OriginIcao = "EGLL" });
        await WaitForPicksAsync(2);
        Assert.Equal(2, _api.Commands.Count(c => c.Verb == "menu.pick"));
    }

    [Fact]
    public async Task Automatic_PlanFetchedAirborne_WaitsForTheGate()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        GsxWithSimbriefLine();
        AtGate(FlightPhase.Cruise);
        _service.Start();

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EGLL" });
        await Task.Delay(200);
        Assert.Empty(_api.Commands);

        AtGate(FlightPhase.Preflight);
        _flight.Raise(f => f.PhaseChanged += null, _flight.Object, new FlightPhaseChangedEventArgs(FlightPhase.Cruise, FlightPhase.Preflight));
        await WaitForPicksAsync(1);
        Assert.Single(_api.Commands, c => c.Verb == "menu.pick");
    }

    private async Task WaitForPicksAsync(int count)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && _api.Commands.Count(c => c.Verb == "menu.pick") < count)
        {
            await Task.Delay(25);
        }
    }

    private sealed class FakeOptionsMonitor(GsxOptions value) : IOptionsMonitor<GsxOptions>
    {
        public GsxOptions CurrentValue { get; } = value;
        public GsxOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<GsxOptions, string?> listener) => null;
    }

    [Fact]
    public async Task Automatic_ThePlanTheAircraftArrivedWith_IsNotReloaded_TheNextLegsIs()
    {
        // Issue #223 (ADR-0019 §2), EGLL 2026-11-01 05:24Z: the reload re-ran at the destination
        // for the plan just flown. After an arrival only a plan other than the arrival's counts.
        _options.ReloadSimbriefOnNewOfp = true;
        GsxWithSimbriefLine();
        var flown = new OfpData { RequestId = "A", OriginIcao = "EGLL", DestinationIcao = "EHAM" };
        _latches.ResetForArrival(flown);
        _service.Start();

        _ofp.Set(flown);
        await Task.Delay(200);
        Assert.Empty(_api.Commands);

        _ofp.Set(new OfpData { RequestId = "B", OriginIcao = "EHAM", DestinationIcao = "EGLL" });
        await WaitForPicksAsync(1);
        Assert.Single(_api.Commands, c => c.Verb == "menu.pick");
    }

    // ---- rc.19 (commit BG): another GSX action moves the menu during the walk ----

    private const string GateTitle = "Activate Services at EFRO/Rovaniemi";

    /// <summary>GSX as the wire trace of EFRO 2026-12-14 20:29:38Z shows it: a
    /// <c>service.trigger</c> sent just before the "Next Page ▶" pick makes GSX show the gate
    /// menu and not page 2. The first <paramref name="movedTurns"/> page turns end that way;
    /// after them page 2 has the "SimBrief" row.</summary>
    private void GsxThatMovesTheMenu(int movedTurns)
    {
        var turns = 0;
        void Gate() => ShowMenu(GateTitle, "Request Deboarding", "Request Catering service", "Request Refueling", "Request Boarding",
            "Prepare for Push-back and Departure", "Operate Jetway", "Stairs disabled", "Additional Services ▶", "Customize this Parking position", "Reposition Aircraft");
        _api.OnCommand = (verb, args) =>
        {
            switch (verb)
            {
                case "menu.open":
                    Gate();
                    break;
                case "menu.pick":
                    var entry = _api.Mirror.Menu!.Entries[args!["index"]!.GetValue<int>()];
                    if (entry.StartsWith("Additional Services", StringComparison.Ordinal))
                    {
                        ShowMenu("Additional Services", "Request GPU", "Request DeIce", "Lavatory service is arriving", "Request Water service", "Cleaning crew on the way...",
                            "Cameras ▶", "Show EFRO airport diagram", "Show EFHK airport diagram [PLANNED]", NextPage, "↑ Back");
                    }
                    else if (entry == NextPage)
                    {
                        if (++turns <= movedTurns)
                        {
                            Gate();
                        }
                        else
                        {
                            ShowMenu("Additional Services", "◀Previous Page", "Spawn vehicle (debug) ▶", "Free this parking from AI", "SimBrief", "Administration ▶", "↑ Back");
                        }
                    }
                    else if (entry == "SimBrief")
                    {
                        _api.Mirror.ApplyState("handlerData", new JsonObject { ["airport"] = new JsonObject { ["icao"] = "EFRO" } });
                    }
                    break;
                case "menu.close":
                    _api.Mirror.ApplyState("menuShown", JsonValue.Create(false));
                    break;
            }

            return new GsxCommandResult(true, "ok", null, null);
        };
    }

    private async Task<System.Text.Json.JsonElement> ReloadEventAsync()
    {
        await _eventLog.DisposeAsync();
        var file = Assert.Single(Directory.GetFiles(_dir, "*.jsonl"));
        return (await File.ReadAllLinesAsync(file))
            .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "gsx-simbrief-reload")
            .Select(e => e.GetProperty("payload"))
            .Single();
    }

    [Fact]
    public async Task MenuMovedDuringTheWalk_TheWalkStartsAgain_AndFindsTheRow()
    {
        _service.WalkRetryDelay = TimeSpan.FromMilliseconds(10);
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        GsxThatMovesTheMenu(movedTurns: 1);

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Equal([7, 8, 7, 8, 3], Picks());                           // try 1 moved; try 2: Additional Services, Next Page, SimBrief
        Assert.False(_diagnostics.Snapshot().SimbriefReload?.RowMissing);

        var reload = await ReloadEventAsync();
        Assert.Equal(2, reload.GetProperty("attempts").GetInt32());
        Assert.False(reload.GetProperty("displaced").GetBoolean());
        Assert.False(reload.GetProperty("rowMissing").GetBoolean());
        Assert.Equal(3, reload.GetProperty("displacedPages").GetArrayLength());
        Assert.StartsWith("try 1: '" + GateTitle + "' p0", reload.GetProperty("displacedPages")[0].GetString(), StringComparison.Ordinal);
        Assert.StartsWith("try 1: '" + GateTitle + "' p2", reload.GetProperty("displacedPages")[2].GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MenuMovedOnEveryTry_IsNotRowMissing_AndTheMenuIsClosed()
    {
        _service.WalkRetryDelay = TimeSpan.FromMilliseconds(10);
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        GsxThatMovesTheMenu(movedTurns: 99);

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.NotPerformed, outcome.Status);
        Assert.Contains("another GSX action moved the menu", outcome.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("no SimBrief row", outcome.Detail, StringComparison.Ordinal);
        Assert.Equal([7, 8, 7, 8, 7, 8], Picks());                        // three tries, no row pick
        Assert.False(_diagnostics.Snapshot().SimbriefReload?.RowMissing);
        Assert.Contains(_api.Commands, c => c.Verb == "menu.close");      // we opened it, we close it

        var reload = await ReloadEventAsync();
        Assert.Equal(GsxSimbriefReloadService.WalkAttempts, reload.GetProperty("attempts").GetInt32());
        Assert.True(reload.GetProperty("displaced").GetBoolean());
        Assert.False(reload.GetProperty("rowMissing").GetBoolean());
    }

    [Fact]
    public async Task MenuMovedOnEveryTry_TheOfpStaysPending_AndTheNextPhaseChangeTriesAgain()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        _service.WalkRetryDelay = TimeSpan.FromMilliseconds(10);
        GsxThatMovesTheMenu(movedTurns: WalkTurnsOfOneRun);
        _service.Start();

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && _diagnostics.Snapshot().SimbriefReload is null)
        {
            await Task.Delay(25);
        }

        Assert.False(_diagnostics.Snapshot().SimbriefReload?.RowMissing);
        Assert.DoesNotContain(3, Picks());                                // no row pick in the first run

        // Before rc.19 the "no SimBrief row" verdict switched the reload off for this OFP.
        _flight.Raise(f => f.PhaseChanged += null, _flight.Object, new FlightPhaseChangedEventArgs(FlightPhase.ColdAndDark, FlightPhase.Preflight));
        deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && !Picks().Contains(3))
        {
            await Task.Delay(25);
        }

        Assert.Contains(3, Picks());                                      // the SimBrief row, on the second run
    }

    private const int WalkTurnsOfOneRun = GsxSimbriefReloadService.WalkAttempts;

    // ---- rc.19 (commit BI): one more try when the GSX menu is idle after a moved end ----

    private List<System.Text.Json.JsonElement> ReloadEvents()
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var file = Assert.Single(Directory.GetFiles(_dir, "*.jsonl"));
        return [.. File.ReadAllLines(file)
            .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "gsx-simbrief-reload")
            .Select(e => e.GetProperty("payload"))];
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && !condition())
        {
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task MovedEnd_ThePlanGetsOneMoreTry_WhenTheMenuIsIdle_WithoutAPhaseChange()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        _service.WalkRetryDelay = TimeSpan.FromMilliseconds(10);
        _service.IdleRetryQuiet = TimeSpan.FromMilliseconds(60);
        GsxThatMovesTheMenu(movedTurns: WalkTurnsOfOneRun);                // the whole first run is moved
        _service.Start();

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        await WaitForAsync(() => Picks().Contains(3));

        Assert.Contains(3, Picks());                                      // the SimBrief row, with no readiness / phase / OFP edge
        await WaitForAsync(() => _diagnostics.Snapshot().SimbriefReload?.Status == GsxSimbriefReloadStatus.Reloaded.ToString());
        var events = ReloadEvents();
        Assert.Equal(2, events.Count);
        Assert.Equal("new OFP", events[0].GetProperty("trigger").GetString());
        Assert.True(events[0].GetProperty("displaced").GetBoolean());
        Assert.True(events[0].GetProperty("idleRetryArmed").GetBoolean());
        Assert.Equal(GsxSimbriefReloadService.IdleRetryTrigger, events[1].GetProperty("trigger").GetString());
        Assert.Equal("Reloaded", events[1].GetProperty("outcome").GetString());
        Assert.False(events[1].GetProperty("idleRetryArmed").GetBoolean());
    }

    [Fact]
    public async Task MovedEnd_TheIdleTryIsOnlyOne_AMovedIdleTryArmsNoOther()
    {
        _options.ReloadSimbriefOnNewOfp = true;
        _service.WalkRetryDelay = TimeSpan.FromMilliseconds(10);
        _service.IdleRetryQuiet = TimeSpan.FromMilliseconds(60);
        GsxThatMovesTheMenu(movedTurns: 99);
        _service.Start();

        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        var picksOfTwoRuns = 2 * 2 * GsxSimbriefReloadService.WalkAttempts; // per try: Additional Services + Next Page
        await WaitForAsync(() => Picks().Count >= picksOfTwoRuns);
        await Task.Delay(400);                                            // several quiet periods: no third run

        Assert.Equal(picksOfTwoRuns, Picks().Count);
        Assert.DoesNotContain(3, Picks());
        var events = ReloadEvents();
        Assert.Equal(2, events.Count);
        Assert.True(events[0].GetProperty("idleRetryArmed").GetBoolean());
        Assert.Equal(GsxSimbriefReloadService.IdleRetryTrigger, events[1].GetProperty("trigger").GetString());
        Assert.True(events[1].GetProperty("displaced").GetBoolean());
        Assert.False(events[1].GetProperty("idleRetryArmed").GetBoolean());
    }

    [Fact]
    public async Task MovedEnd_AManualReload_ArmsNoIdleTry()
    {
        // The automatic reload is off: the button's moved end is reported and nothing follows.
        _service.WalkRetryDelay = TimeSpan.FromMilliseconds(10);
        _service.IdleRetryQuiet = TimeSpan.FromMilliseconds(60);
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        GsxThatMovesTheMenu(movedTurns: 99);

        await _service.ReloadAsync("web");
        await Task.Delay(300);

        Assert.Equal(2 * GsxSimbriefReloadService.WalkAttempts, Picks().Count);
        Assert.False(Assert.Single(ReloadEvents()).GetProperty("idleRetryArmed").GetBoolean());
    }

    [Fact]
    public async Task NoMove_OneTry_AndTheEventSaysSo()
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFRO" });
        GsxThatMovesTheMenu(movedTurns: 0);

        var outcome = await _service.ReloadAsync("web");

        Assert.Equal(GsxSimbriefReloadStatus.Reloaded, outcome.Status);
        Assert.Equal([7, 8, 3], Picks());
        var reload = await ReloadEventAsync();
        Assert.Equal(1, reload.GetProperty("attempts").GetInt32());
        Assert.False(reload.GetProperty("displaced").GetBoolean());
        Assert.Equal(0, reload.GetProperty("displacedPages").GetArrayLength());
    }
}
