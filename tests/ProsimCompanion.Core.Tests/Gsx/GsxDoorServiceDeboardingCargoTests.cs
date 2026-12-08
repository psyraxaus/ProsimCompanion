using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Gateway;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Diagnostics.Ecam;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// <c>gsx.doorCargoPerHoldOnDeboarding</c> (2026-12-08, GSX feature F16): on arrival each cargo
/// door closes when GSX's own unloading flag for that hold falls
/// (<c>L:FSDT_GSX_DEBOARDING_CARGO_EXIT_0/1</c>, GSX manual 4.1.2 p.106) — once per hold and
/// deboarding. Off (the default) nothing changes: both doors close when deboarding completes.
/// </summary>
public sealed class GsxDoorServiceDeboardingCargoTests : IDisposable
{
    private static readonly string Fwd = ProsimDataRefNames.DoorCargoForward.Name;
    private static readonly string Aft = ProsimDataRefNames.DoorCargoAft.Name;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-door-unload-" + Guid.NewGuid().ToString("N"));
    private readonly GsxOptions _options = new() { CargoDoorCloseDelaySec = 0, CargoDoorOpenDelaySec = 0 };
    private readonly GsxDiagnosticsStore _diagnostics = new();
    private readonly TableSimVars _simVars = new();
    private readonly TableDataRefs _prosim = new();
    private readonly GsxServiceLifecycleTracker _lifecycle = new(NullLogger<GsxServiceLifecycleTracker>.Instance);
    private readonly List<(string Name, object? Value)> _writes = [];

    public GsxDoorServiceDeboardingCargoTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private GsxDoorService Build()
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
            new FixedOptionsMonitor<GsxOptions>(_options),
            _diagnostics,
            new SettingsWriter(new JsonSettingsFile(Path.Combine(_dir, "settings.json"))),
            NullLogger<GsxDoorService>.Instance);

        // Both cargo doors read open in ProSim, as after the deboarding-start opening (pushed
        // after the service subscribed: the table keeps a value only for a subscribed name).
        _prosim.Push(Fwd, true);
        _prosim.Push(Aft, true);
        return service;
    }

    /// <summary>The Remote API mirror reporting a service state — raises the lifecycle edge.</summary>
    private void Service(string id, GsxServiceState state)
        => _lifecycle.Process(new Dictionary<string, GsxServiceInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [id] = new GsxServiceInfo(id, id, state.ToString(), state, false, false, null, null),
        });

    private int Closes(string door)
    {
        lock (_writes)
        {
            return _writes.Count(w => w.Name == door && Equals(w.Value, false));
        }
    }

    private List<string> DoorDecisions()
        => [.. _diagnostics.Snapshot().RecentDecisions.Where(d => d.Action == "doors").Select(d => d.Reason)];

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "the awaited door write did not happen in time");
    }

    private void Unload(SimVarRef<double> flag, double value) => _simVars.Push(flag.Name, value);

    [Fact]
    public async Task OptionOff_UnloadingFlagEdges_CloseNothingEarly_AndCompletionStillCloses()
    {
        using var service = Build();
        Service("Deboarding", GsxServiceState.Active);

        Unload(GsxLvarNames.DeboardingCargoExit0, 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);
        Unload(GsxLvarNames.DeboardingCargoExit1, 1);
        Unload(GsxLvarNames.DeboardingCargoExit1, 0);
        await Task.Delay(250);

        Assert.Equal(0, Closes(Fwd));
        Assert.Equal(0, Closes(Aft));
        Assert.DoesNotContain(DoorDecisions(), d => d.Contains("finished", StringComparison.Ordinal));

        Service("Deboarding", GsxServiceState.Completed);
        await WaitForAsync(() => Closes(Fwd) == 1 && Closes(Aft) == 1);
        Assert.Contains("deboarding complete — closing cargo doors", DoorDecisions());
    }

    [Fact]
    public async Task OptionOn_ForwardFlagFalling_ClosesTheForwardDoor_Once_EvenIfTheBoardingFlagAlsoFalls()
    {
        _options.DoorCargoPerHoldOnDeboarding = true;
        using var service = Build();
        Service("Deboarding", GsxServiceState.Active);

        Unload(GsxLvarNames.DeboardingCargoExit0, 1);
        Unload(GsxLvarNames.BoardingCargoExit0, 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);   // GSX: forward hold unloaded
        await WaitForAsync(() => Closes(Fwd) == 1);

        Unload(GsxLvarNames.BoardingCargoExit0, 0);     // the boarding flag falls too
        Unload(GsxLvarNames.DeboardingCargoExit0, 1);   // and the unloading flag pulses again
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);
        await Task.Delay(250);

        Assert.Equal(1, Closes(Fwd));
        Assert.Equal(0, Closes(Aft)); // the aft hold is still being unloaded
        Assert.Equal(
            ["cargo fwd unloading finished (DEBOARDING_CARGO_EXIT_0) — closing in 0s"],
            DoorDecisions().Where(d => d.Contains("finished", StringComparison.Ordinal)));

        Unload(GsxLvarNames.DeboardingCargoExit1, 1);
        Unload(GsxLvarNames.DeboardingCargoExit1, 0);
        await WaitForAsync(() => Closes(Aft) == 1);
        Assert.Contains("cargo aft unloading finished (DEBOARDING_CARGO_EXIT_1) — closing in 0s", DoorDecisions());
    }

    [Fact]
    public async Task OptionOn_TheBoardingFlagFallingFirst_IsThatHoldsOneClose_AndTheDecisionNamesIt()
    {
        _options.DoorCargoPerHoldOnDeboarding = true;
        using var service = Build();
        Service("Deboarding", GsxServiceState.Active);

        Unload(GsxLvarNames.BoardingCargoExit0, 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 1);
        Unload(GsxLvarNames.BoardingCargoExit0, 0);
        await WaitForAsync(() => Closes(Fwd) == 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);
        await Task.Delay(250);

        Assert.Equal(1, Closes(Fwd));
        Assert.Equal(
            ["cargo fwd loader finished (BOARDING_CARGO_EXIT_0) — closing in 0s"],
            DoorDecisions().Where(d => d.Contains("finished", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OptionOn_ANewDeboarding_MayCloseEachHoldAgain()
    {
        _options.DoorCargoPerHoldOnDeboarding = true;
        using var service = Build();

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            Service("Deboarding", GsxServiceState.Active);
            Unload(GsxLvarNames.DeboardingCargoExit0, 1);
            Unload(GsxLvarNames.DeboardingCargoExit0, 0);
            var expected = cycle;
            await WaitForAsync(() => Closes(Fwd) >= expected);
            Service("Deboarding", GsxServiceState.Completed);
            await WaitForAsync(() => Closes(Aft) >= expected);
            _lifecycle.RearmCycle("Deboarding");
            Service("Deboarding", GsxServiceState.Callable);
        }

        Assert.Equal(2, DoorDecisions().Count(d => d == "cargo fwd unloading finished (DEBOARDING_CARGO_EXIT_0) — closing in 0s"));
    }

    [Fact]
    public async Task KeepCargoDoorsOpenAfterUnload_NothingClosesPerHold_AndItIsSaidOncePerHold()
    {
        _options.DoorCargoPerHoldOnDeboarding = true;
        _options.KeepCargoDoorsOpenAfterUnload = true;
        using var service = Build();
        Service("Deboarding", GsxServiceState.Active);

        Unload(GsxLvarNames.DeboardingCargoExit0, 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);
        Unload(GsxLvarNames.DeboardingCargoExit0, 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);
        Unload(GsxLvarNames.DeboardingCargoExit1, 1);
        Unload(GsxLvarNames.DeboardingCargoExit1, 0);
        Service("Deboarding", GsxServiceState.Completed);
        await Task.Delay(250);

        Assert.Equal(0, Closes(Fwd));
        Assert.Equal(0, Closes(Aft));
        Assert.Equal(
            [
                "cargo fwd unloading finished (DEBOARDING_CARGO_EXIT_0) — door kept open (configured)",
                "cargo aft unloading finished (DEBOARDING_CARGO_EXIT_1) — door kept open (configured)",
            ],
            DoorDecisions().Where(d => d.Contains("finished", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Reverse());
        Assert.Contains("deboarding complete — cargo doors kept open (configured)", DoorDecisions());
    }

    [Theory]
    [InlineData(null)]        // no service active
    [InlineData("Boarding")]  // the wrong direction
    public async Task OptionOn_UnloadingFlagsOutsideDeboarding_AreIgnored(string? activeService)
    {
        _options.DoorCargoPerHoldOnDeboarding = true;
        using var service = Build();
        if (activeService is not null)
        {
            Service(activeService, GsxServiceState.Active);
        }

        Unload(GsxLvarNames.DeboardingCargoExit0, 1);
        Unload(GsxLvarNames.DeboardingCargoExit0, 0);
        Unload(GsxLvarNames.DeboardingCargoExit1, 1);
        Unload(GsxLvarNames.DeboardingCargoExit1, 0);
        await Task.Delay(250);

        Assert.Equal(0, Closes(Fwd));
        Assert.Equal(0, Closes(Aft));
        Assert.DoesNotContain(DoorDecisions(), d => d.Contains("unloading finished", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OptionOn_BoardingKeepsItsOwnPerHoldClose_WithTheOldWording()
    {
        // The boarding direction is not touched by the option: same edge, same decision text.
        _options.DoorCargoPerHoldOnDeboarding = true;
        using var service = Build();
        Service("Boarding", GsxServiceState.Active);

        Unload(GsxLvarNames.BoardingCargoExit0, 1);
        Unload(GsxLvarNames.BoardingCargoExit0, 0);
        await WaitForAsync(() => Closes(Fwd) == 1);

        Assert.Contains("cargo fwd loader finished — closing in 0s", DoorDecisions());
    }

    [Fact]
    public async Task OptionOff_TheBoardingFlagDuringDeboarding_BehavesAsBefore()
    {
        // Today's rule, unchanged with the option off: the boarding flag falling while
        // Deboarding is active closes that door, with the old wording.
        using var service = Build();
        Service("Deboarding", GsxServiceState.Active);

        Unload(GsxLvarNames.BoardingCargoExit1, 1);
        Unload(GsxLvarNames.BoardingCargoExit1, 0);
        await WaitForAsync(() => Closes(Aft) == 1);

        Assert.Contains("cargo aft loader finished — closing in 0s", DoorDecisions());
    }
}
