using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Skalarki;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Menu;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// EGLL 545L on rc.13 (2026-12-10 00:32:16Z): the removal trigger opened GSX's submenu
/// "Operate Jetways" ["Undock Door Front Left", "Back"], the app picked nothing, GSX closed the
/// menu after 30 s and the jetway stayed until the pushback request (00:36:11Z).
/// </summary>
public sealed class GsxJetwayMenuPickerTests
{
    private const string Title = "Operate Jetways";

    private readonly FakeGsxRemoteApi _api = new();
    private readonly GsxJetwayMenuExpectation _expectation = new();
    private readonly List<(string Name, string Reason)> _records = [];
    private readonly GsxJetwayMenuPicker _picker;

    public GsxJetwayMenuPickerTests()
    {
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions { MenuOpenTimeoutMs = 300, IntentVerifyTimeoutMs = 300 });
        var executor = new GsxMenuIntentExecutor(
            _api,
            new GsxMenuOpener(_api, new Mock<ISimVars>().Object, NullLogger<GsxMenuOpener>.Instance),
            options.Object,
            NullLogger<GsxMenuIntentExecutor>.Instance);
        _picker = new GsxJetwayMenuPicker(
            _api, executor, _expectation, (name, reason) => _records.Add((name, reason)), settle: TimeSpan.FromMilliseconds(20));
    }

    /// <summary>Each pick is answered by the next menu of the script; null hides the menu.</summary>
    private void AfterEachPick(params string[]?[] menus)
    {
        var next = 0;
        _api.OnVerb("menu.pick", _ =>
        {
            var menu = next < menus.Length ? menus[next] : null;
            next++;
            if (menu is null)
            {
                _api.Mirror.ApplyState("menuShown", JsonValue.Create(false));
            }
            else
            {
                _api.ShowMenu(Title, menu);
            }
        });
        _api.OnVerb("menu.close", _ => _api.Mirror.ApplyState("menuShown", JsonValue.Create(false)));
    }

    private int[] PickedIndexes()
    {
        lock (_api.Commands)
        {
            return [.. _api.Commands.Where(c => c.Verb == "menu.pick").Select(c => (int)c.Args!["index"]!)];
        }
    }

    [Fact]
    public async Task RemovalSubmenu_WithOneDockedDoor_PicksUndockOnce()
    {
        _expectation.Expect(JetwayMenuAction.Undock);
        _api.ShowMenu(Title, "Undock Door Front Left", "Back");
        AfterEachPick([null]);

        var picks = await _picker.HandleAsync(CancellationToken.None);

        Assert.Equal(1, picks);
        Assert.Equal([0], PickedIndexes());
        Assert.Contains((GsxJetwayMenuPicker.DecisionName, "picked 'Undock Door Front Left'"), _records);
        Assert.Equal(0, _api.CountOf("menu.close"));     // GSX closed it itself
        Assert.Null(_expectation.Current);                // answered: a later submenu is the pilot's
    }

    [Fact]
    public async Task RemovalSubmenu_WithTwoDockedDoors_PicksBoth_ThenClosesTheMenu()
    {
        _expectation.Expect(JetwayMenuAction.Undock);
        _api.ShowMenu(Title, "Undock Door Front Left", "Undock Door Rear Left", "Back");
        AfterEachPick(["Dock Door Front Left", "Undock Door Rear Left", "Back"], ["Dock Door Front Left", "Dock Door Rear Left", "Back"]);

        var picks = await _picker.HandleAsync(CancellationToken.None);

        Assert.Equal(2, picks);
        Assert.Equal([0, 1], PickedIndexes());
        Assert.Equal(
            ["picked 'Undock Door Front Left'", "picked 'Undock Door Rear Left'"],
            _records.Select(r => r.Reason).ToArray());
        Assert.Equal(1, _api.CountOf("menu.close"));     // nothing left to undock: do not leave the menu up
    }

    [Fact]
    public async Task RemovalSubmenu_WithoutAnUndockEntry_PicksNothing_AndSaysSo()
    {
        _expectation.Expect(JetwayMenuAction.Undock);
        _api.ShowMenu(Title, "Dock Door Front Left", "Back");

        var picks = await _picker.HandleAsync(CancellationToken.None);

        Assert.Equal(0, picks);
        Assert.Empty(PickedIndexes());
        Assert.Equal(0, _api.CountOf("menu.close"));
        var record = Assert.Single(_records);
        Assert.Equal("left as it is — no 'Undock' entry in [Dock Door Front Left, Back]", record.Reason);
    }

    [Fact]
    public async Task ConnectSubmenu_PicksTheDockEntry_NeverTheUndockOne()
    {
        _expectation.Expect(JetwayMenuAction.Dock);
        _api.ShowMenu(Title, "Undock Door Front Left", "Dock Door Rear Left", "Back");
        AfterEachPick([null]);

        var picks = await _picker.HandleAsync(CancellationToken.None);

        Assert.Equal(1, picks);
        Assert.Equal([1], PickedIndexes());
        Assert.Contains((GsxJetwayMenuPicker.DecisionName, "picked 'Dock Door Rear Left'"), _records);
    }

    [Fact]
    public async Task SubmenuTheAppDidNotOpen_IsLeftForTheUser()
    {
        _api.ShowMenu(Title, "Undock Door Front Left", "Back");

        var picks = await _picker.HandleAsync(CancellationToken.None);

        Assert.Equal(0, picks);
        Assert.Empty(_api.Commands);
        Assert.Equal("left for the user (not opened by an app jetway trigger)", Assert.Single(_records).Reason);
    }

    [Fact]
    public async Task MenuThatKeepsOfferingUndock_StopsAfterTheFirstUnansweredPick()
    {
        _expectation.Expect(JetwayMenuAction.Undock);
        _api.ShowMenu(Title, "Undock Door Front Left", "Back");   // no hook: the pick changes nothing

        var picks = await _picker.HandleAsync(CancellationToken.None);

        Assert.Equal(0, picks);
        Assert.Single(PickedIndexes());
        Assert.StartsWith("GsxNoResponse", Assert.Single(_records).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Expectation_EndsAfterItsWindow()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 10, 0, 32, 16, TimeSpan.Zero));
        var expectation = new GsxJetwayMenuExpectation(clock);

        expectation.Expect(JetwayMenuAction.Undock);
        clock.Advance(TimeSpan.FromSeconds(19));
        Assert.Equal(JetwayMenuAction.Undock, expectation.Current);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(expectation.Current);
    }

    [Fact]
    public void HandlerSeen_GivesTheTimeAfterThePick_Once()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 10, 0, 32, 17, TimeSpan.Zero));
        var expectation = new GsxJetwayMenuExpectation(clock);
        Assert.Null(expectation.HandlerSeen("jetwayDisconnected"));      // no pick yet

        expectation.NotePick(JetwayMenuAction.Undock);
        clock.Advance(TimeSpan.FromSeconds(9));

        Assert.Null(expectation.HandlerSeen("jetwayConnected"));         // not the answer to an undock
        Assert.Equal("jetwayDisconnected 9 s after the 'Undock' pick", expectation.HandlerSeen("jetwayDisconnected"));
        Assert.Null(expectation.HandlerSeen("jetwayDisconnected"));      // once
    }

    /// <summary>Issue #225 still holds with the menu expectation wired: the toggle goes out
    /// once, NoConfirm, and the submenu it opens is expected as an undock.</summary>
    [Fact]
    public async Task RemovalTrigger_ExpectsTheUndockSubmenu_AndTheLatchStillSendsOnce()
    {
        var api = new Mock<IGsxRemoteApi>();
        var mirror = new GsxStateMirror();
        api.SetupGet(a => a.Mirror).Returns(mirror);
        var requests = new List<GsxTriggerRequest>();
        var slot = new Mock<IGsxTriggerSlot>();
        slot.Setup(s => s.TryDispatchAsync(It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()))
            .Callback((GsxTriggerRequest request, CancellationToken _) => requests.Add(request))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Dispatched));
        var lvar = new Mock<IDataRefSubscription>();
        lvar.Setup(s => s.GetValue(It.IsAny<double>())).Returns(0.0);
        var simVars = new Mock<ISimVars>();
        simVars.Setup(s => s.SubscribeDynamic(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DataRefTier>())).Returns(lvar.Object);
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions());
        var expectation = new GsxJetwayMenuExpectation();
        using var service = new GsxJetwayStairsService(
            api.Object, slot.Object, simVars.Object, new GroundOpsSignals(), options.Object, new GsxDiagnosticsStore(),
            NullLogger<GsxJetwayStairsService>.Instance, expectation);
        mirror.ApplyState("services", new JsonArray(new JsonObject
        {
            ["id"] = GsxServiceIds.OperateJetways,
            ["state"] = "completed",
            ["canTrigger"] = true,
        }));

        await service.RequestRemovalAsync();
        await service.RequestRemovalAsync();

        var request = Assert.Single(requests);
        Assert.True(request.NoConfirm);
        Assert.Equal(JetwayMenuAction.Undock, expectation.Current);
    }
}
