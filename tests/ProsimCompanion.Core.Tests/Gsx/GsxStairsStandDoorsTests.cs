using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Gateway;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Diagnostics.Ecam;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// LGTS Gate 10B, 2026-12-11 (rc.15, FIN1897), a stand whose GSX menu reads "No Jetways here":
/// 06:15:35Z "connecting OperateJetways at Terminal/Main Apron|Gate 10B (GSX lists
/// OperateJetways as available; jetway LVAR=2 ignored)"; GSX brought stairs (06:16:10Z Active,
/// docked 06:17:51Z); "stairs docked — opening L4" - the front door stayed closed, the jetway
/// LVAR no longer read 2 after the app's own trigger. No recording file exists: the sequence
/// is built from the session notes. EGLL 546R (2026-12-08: LVAR 2 at a jetway stand) must
/// stay a jetway stand.
/// </summary>
public sealed class GsxStairsStandDoorsTests : IDisposable
{
    private const string Jetway = GsxServiceIds.OperateJetways;
    private const string Stairs = GsxServiceIds.OperateStairs;
    private const string LgtsGate = "Terminal/Main Apron|Gate 10B";
    private const string EgllStand = "Terminal 5B (531-548)|Stand 546R";
    private static readonly string Door1L = ProsimDataRefNames.Door1L.Name;
    private static readonly string Door4L = ProsimDataRefNames.Door4L.Name;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-stairs-stand-" + Guid.NewGuid().ToString("N"));
    private readonly FakeGsxRemoteApi _api = new();
    private readonly TableSimVars _simVars = new();
    private readonly TableDataRefs _prosim = new();
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly GsxServiceLifecycleTracker _lifecycle = new(NullLogger<GsxServiceLifecycleTracker>.Instance);
    private readonly List<GsxTriggerRequest> _requests = [];
    private readonly List<(string Name, object? Value)> _writes = [];
    private readonly List<IDisposable> _disposables = [];

    public GsxStairsStandDoorsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- The scenery as the catalogue gives it ----

    private static AirportParking Scenery(ParkingName name, int number, string suffix, bool? jetway)
        => AirportParking.Bare(new ParkingIdentity(name, number, suffix), ParkingDataSources.Facility) with { HasJetway = jetway };

    /// <summary>LGTS: 55 parkings in the sim, named PARKING 10 / 10L / 10M, and no JETWAY record.</summary>
    private static AirportParkings Lgts() => new(
        "LGTS",
        [Scenery(ParkingName.Parking, 10, "", null), Scenery(ParkingName.Parking, 10, "L", null), Scenery(ParkingName.Parking, 10, "M", null)],
        ParkingDataSources.Facility, [], DateTimeOffset.UnixEpoch);

    /// <summary>EGLL: 142 JETWAY records; 546R has one, the remote stand 595 has none.</summary>
    private static AirportParkings Egll() => new(
        "EGLL",
        [Scenery(ParkingName.Gate, 546, "R", true), Scenery(ParkingName.Gate, 544, "L", true), Scenery(ParkingName.Parking, 595, "", false)],
        ParkingDataSources.Facility, [], DateTimeOffset.UnixEpoch);

    private GsxJetwayEvidence EvidenceAt(string icao, string gateKey, AirportParkings? catalogue)
    {
        var parkings = new Mock<IAirportParkingCatalog>();
        parkings.Setup(p => p.GetAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(catalogue);
        _api.Mirror.ApplyState("airport", new JsonObject { ["icao"] = icao });
        _api.Mirror.ApplyState("parking", JsonValue.Create(gateKey));
        var evidence = new GsxJetwayEvidence(_api, NullLogger<GsxJetwayEvidence>.Instance, parkings.Object);
        _disposables.Add(evidence);
        Assert.True(evidence.Settled);
        return evidence;
    }

    private void Services(params (string Id, string State)[] services)
        => _api.Mirror.ApplyState("services", new JsonArray(
            [.. services.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = s.State, ["canTrigger"] = true })]));

    private void ShowMenu(params string[] entries)
    {
        _api.Mirror.ApplyState("menu", new JsonObject
        {
            ["title"] = "Activate Services at LGTS/Makedonia",
            ["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)JsonValue.Create(e)!)]),
        });
        _api.Mirror.ApplyState("menuShown", JsonValue.Create(true));
    }

    private GsxJetwayStairsService ConnectService(GsxJetwayEvidence evidence)
    {
        var slot = new Mock<IGsxTriggerSlot>();
        slot.Setup(s => s.TryDispatchAsync(It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()))
            .Callback((GsxTriggerRequest request, CancellationToken _) => _requests.Add(request))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Dispatched));
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions { AutoConnectJetwayOrStairs = true, CallJetwayStairsOnArrival = true });
        var service = new GsxJetwayStairsService(
            _api, slot.Object, _simVars, new GroundOpsSignals(), options.Object, _diagnostics,
            NullLogger<GsxJetwayStairsService>.Instance, jetwayMenu: null, jetwayEvidence: evidence);
        _disposables.Add(service);
        return service;
    }

    private GsxDoorService DoorService(GsxJetwayEvidence? evidence)
    {
        var gateway = new Mock<IProsimGateway>();
        gateway
            .Setup(g => g.WriteDataRefAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<string, object, CancellationToken>((name, value, _) =>
            {
                lock (_writes)
                {
                    _writes.Add((name, value));
                }
            })
            .ReturnsAsync(true);
        var service = new GsxDoorService(
            _prosim,
            _simVars,
            new GsxProsimWriter(gateway.Object, _diagnostics, NullLogger<GsxProsimWriter>.Instance),
            _lifecycle,
            new FixedOptionsMonitor<GsxOptions>(new GsxOptions { DoorStairHandling = true }),
            _diagnostics,
            new SettingsWriter(new JsonSettingsFile(Path.Combine(_dir, "settings.json"))),
            NullLogger<GsxDoorService>.Instance,
            evidence);
        _disposables.Add(service);
        return service;
    }

    private bool Opened(string door)
    {
        lock (_writes)
        {
            return _writes.Any(w => w.Name == door && Equals(w.Value, true));
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "the awaited door write did not happen in time");
    }

    private void JetwayLvar(double value) => _simVars.Push(GsxLvarNames.Jetway.Name, value);

    private void StairsLvar(double value) => _simVars.Push(GsxLvarNames.Stairs.Name, value);

    private List<string> Decisions()
        => [.. _diagnostics.Snapshot().RecentDecisions.Select(d => d.Reason)];

    // ---- The 06:15-06:18 sequence ----

    [Fact]
    public async Task Lgts_NoJetwayIsRequested_TheStairsAreCalled_AndBothDoorsOpenWhenTheyDock()
    {
        var evidence = EvidenceAt("LGTS", LgtsGate, Lgts());
        var connect = ConnectService(evidence);
        var doors = DoorService(evidence);

        // 06:15:35Z: GSX lists OperateJetways as available, the LVAR reads 2.
        Services((Jetway, "available"), (Stairs, "available"));
        JetwayLvar(2);
        Assert.Equal(GsxPrepStatus.Pending, connect.RunArrivalStep());

        Assert.Equal(Stairs, Assert.Single(_requests).ServiceId);
        Assert.Contains(Decisions(), d => d.Contains("no jetway at this stand", StringComparison.Ordinal) && d.Contains("rule: scenery+lvar", StringComparison.Ordinal));

        // 06:16:10Z stairs under way; the LVAR is no longer 2 when they dock at 06:17:51Z.
        Services((Jetway, "available"), (Stairs, "performing"));
        JetwayLvar(1);
        StairsLvar(5);

        await WaitForAsync(() => Opened(Door1L) && Opened(Door4L));
        Assert.Contains(Decisions(), d => d.StartsWith("stairs docked — opening L4 + L1 (no jetway at stand", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lgts_TheDoorsAlone_WithTheAutoConnectOff_OpenBothDoors()
    {
        var evidence = EvidenceAt("LGTS", LgtsGate, Lgts());
        var doors = DoorService(evidence);
        Services((Jetway, "available"), (Stairs, "performing"));
        JetwayLvar(2);

        StairsLvar(5);

        await WaitForAsync(() => Opened(Door1L) && Opened(Door4L));
    }

    [Fact]
    public async Task AJetwayStand_WithTheJetwayConnected_L1IsLeftToProSim()
    {
        var evidence = EvidenceAt("EGLL", EgllStand, Egll());
        var doors = DoorService(evidence);
        Services((Jetway, "performing"), (Stairs, "performing"));
        JetwayLvar(2); // the stale LVAR of 2026-12-08

        StairsLvar(5);

        await WaitForAsync(() => Opened(Door4L));
        await Task.Delay(150);
        Assert.False(Opened(Door1L));
        Assert.Contains(Decisions(), d => d.Contains("L1 is left to ProSim", StringComparison.Ordinal) && d.Contains("rule: connected", StringComparison.Ordinal));
    }

    [Fact]
    public void Egll546R_TheSceneryListsAJetway_AStaleLvarOf2IsIgnored_TheJetwayIsCalled()
    {
        var connect = ConnectService(EvidenceAt("EGLL", EgllStand, Egll()));
        Services((Jetway, "available"), (Stairs, "available"));
        JetwayLvar(2);

        connect.RunArrivalStep();

        Assert.Equal(Jetway, Assert.Single(_requests).ServiceId);
        Assert.Contains(Decisions(), d => d.Contains("rule: scenery", StringComparison.Ordinal) && d.Contains("jetway LVAR=2 ignored", StringComparison.Ordinal));
    }

    [Fact]
    public void TheMenuReadsNoJetwaysHere_NoJetway_WhateverTheListAndTheLvarSay()
    {
        var evidence = EvidenceAt("LGTS", LgtsGate, catalogue: null);
        Services((Jetway, "available"), (Stairs, "available"));

        // 06:25:40Z, page 'Activate Services at LGTS/Makedonia'.
        ShowMenu("Request Deboarding", "Request Catering service", "No Jetways here", "Operate Stairs");

        var presence = evidence.Read(jetwayLvar: 1);
        Assert.False(presence.Exists);
        Assert.Equal("menu", presence.Rule);
    }

    [Fact]
    public void TheMenuOffersTheJetway_AJetway_AndAKeptNoIsDropped()
    {
        var evidence = EvidenceAt("LGTS", LgtsGate, Lgts());
        Services((Jetway, "available"), (Stairs, "available"));
        Assert.False(evidence.Read(jetwayLvar: 2).Exists);

        ShowMenu("Request Deboarding", "Operate Jetways", "Operate Stairs");

        var presence = evidence.Read(jetwayLvar: 2);
        Assert.True(presence.Exists);
        Assert.Equal("menu", presence.Rule);
    }

    [Fact]
    public void ANewStand_DropsTheEvidenceOfTheLastOne()
    {
        var evidence = EvidenceAt("LGTS", LgtsGate, catalogue: null);
        Services((Jetway, "available"), (Stairs, "available"));
        ShowMenu("No Jetways here", "Operate Stairs");
        Assert.False(evidence.Read(jetwayLvar: 1).Exists);

        _api.Mirror.ApplyState("parking", JsonValue.Create("Terminal/Main Apron|Gate 2"));

        Assert.True(evidence.Read(jetwayLvar: 1).Exists);
    }

    // ---- The pure rule ----

    private static Dictionary<string, GsxServiceInfo> Listed(GsxServiceState state)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            [Jetway] = new GsxServiceInfo(Jetway, Jetway, state.ToString(), state, true, false, null, null),
        };

    [Fact]
    public void Rule_SceneryWithoutAJetway_NeedsTheLvarToo()
    {
        var scenery = GsxJetwayPresence.SceneryVerdict(Lgts(), LgtsGate);
        Assert.False(scenery.HasJetway);

        // A scenery can draw its jetways without a JETWAY record: one witness is not enough.
        Assert.True(GsxJetwayPresence.Read(Listed(GsxServiceState.Callable), 1, null, scenery).Exists);
        var both = GsxJetwayPresence.Read(Listed(GsxServiceState.Callable), 2, null, scenery);
        Assert.False(both.Exists);
        Assert.Equal("scenery+lvar", both.Rule);
    }

    [Fact]
    public void Rule_WithoutMenuAndScenery_TheListAndTheLvarDecideAsBefore()
    {
        Assert.True(GsxJetwayPresence.Read(Listed(GsxServiceState.Callable), 2, null, default).Exists); // 546R
        Assert.False(GsxJetwayPresence.Read(Listed(GsxServiceState.NotAvailable), 1, null, default).Exists);
        Assert.False(GsxJetwayPresence.Read(new Dictionary<string, GsxServiceInfo>(), 2, null, default).Exists);
    }

    [Fact]
    public void Rule_GsxSaysNotAvailable_WinsOverTheMenuAndTheScenery()
        => Assert.False(GsxJetwayPresence.Read(Listed(GsxServiceState.NotAvailable), 1, true, new GsxJetwaySceneryVerdict(true, "x")).Exists);

    [Fact]
    public void Scenery_TheStandsOwnFlagDecides_AtAnAirportWithJetways()
    {
        Assert.True(GsxJetwayPresence.SceneryVerdict(Egll(), EgllStand).HasJetway);
        Assert.False(GsxJetwayPresence.SceneryVerdict(Egll(), "Remote|Stand 595").HasJetway);
        Assert.Null(GsxJetwayPresence.SceneryVerdict(Egll(), "Terminal 3|Stand 301").HasJetway); // not in the catalogue
        Assert.Null(GsxJetwayPresence.SceneryVerdict(null, EgllStand).HasJetway);
    }

    [Theory]
    [InlineData(new[] { "Request Deboarding", "No Jetways here", "Operate Stairs" }, false)]
    [InlineData(new[] { "Request Deboarding", "Operate Jetways", "Operate Stairs" }, true)]
    [InlineData(new[] { "Yes", "No" }, null)]
    public void Menu_ReadsTheJetwayEntry(string[] entries, bool? expected)
        => Assert.Equal(expected, GsxJetwayPresence.MenuVerdict(entries));
}
