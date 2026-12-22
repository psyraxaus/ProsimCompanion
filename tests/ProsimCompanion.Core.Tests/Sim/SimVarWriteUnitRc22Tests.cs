using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Steering;
using ProsimCompanion.Sim;
using Xunit;

namespace ProsimCompanion.Core.Tests.Sim;

/// <summary>
/// rc.22, EA: a SimVar write is always in a declared unit. Before, a write went through the
/// definition the name had (the unit of the first subscriber) and a name with no definition
/// was registered as "number" - for any SimVar. The flight of 2026-12-22: the steering cap
/// wrote 3.14159 "radians" and MSFS had 3.14159 degrees.
/// </summary>
public sealed class SimVarWriteUnitRc22Tests
{
    private const string Angle = "NOSEWHEEL MAX STEERING ANGLE";

    /// <summary>The SimConnect side of <see cref="SimVarService"/>, recorded.</summary>
    private sealed class RecordingBackend : ISimVarBackend
    {
        public List<string> Calls { get; } = [];

        public void EnsureRegistered(string simVarName, string unit, int intervalMs) => Calls.Add($"register {simVarName} [{unit}]");

        public void Unregister(string simVarName) => Calls.Add($"unregister {simVarName}");

        public Task WriteValueAsync(string simVarName, string unit, double value, CancellationToken cancellationToken)
        {
            Calls.Add(FormattableString.Invariant($"write {simVarName} [{unit}] {value:0.#####}"));
            return Task.CompletedTask;
        }
    }

    private static (SimVarService Service, RecordingBackend Backend) Connected()
    {
        var service = new SimVarService(NullLogger<SimVarService>.Instance);
        var backend = new RecordingBackend();
        service.AttachBackend(backend);
        return (service, backend);
    }

    // ---- the unit of a write ----

    [Fact]
    public async Task ALvarWrite_IsNumber_WithAndWithoutASubscription()
    {
        var (service, backend) = Connected();

        await service.WriteAsync("L:FSDT_GSX_MENU_OPEN", 1);
        using var read = service.SubscribeDynamic("L:FSDT_GSX_NUMPASSENGERS", "number", DataRefTier.Normal);
        await service.WriteAsync("L:FSDT_GSX_NUMPASSENGERS", 150);

        Assert.Contains("write L:FSDT_GSX_MENU_OPEN [number] 1", backend.Calls);
        Assert.Contains("write L:FSDT_GSX_NUMPASSENGERS [number] 150", backend.Calls);
    }

    [Fact]
    public async Task ASimVarWithNoKnownUnit_Throws_AndNothingIsWritten()
    {
        var (service, backend) = Connected();

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => service.WriteAsync("COCKPIT CAMERA ZOOM", 50));

        Assert.Contains("no known unit", fault.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(backend.Calls, call => call.StartsWith("write", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASimVarWrite_WithNoUnitGiven_HasTheUnitOfItsSubscription_AlsoAfterTheSubscriberHasGone()
    {
        var (service, backend) = Connected();
        var read = service.Subscribe(ProsimDataRefNames.SimVars.CockpitCameraZoom);

        await service.WriteAsync(ProsimDataRefNames.SimVars.CockpitCameraZoom.Name, 50);
        read.Dispose();
        await service.WriteAsync(ProsimDataRefNames.SimVars.CockpitCameraZoom.Name, 60);

        var unit = ProsimDataRefNames.SimVars.CockpitCameraZoom.Unit;
        Assert.Contains($"write COCKPIT CAMERA ZOOM [{unit}] 50", backend.Calls);
        Assert.Contains($"write COCKPIT CAMERA ZOOM [{unit}] 60", backend.Calls);
    }

    [Fact]
    public async Task ATypedWrite_HasTheUnitOfItsSimVarRef_WithNoSubscription()
    {
        var (service, backend) = Connected();

        await service.WriteAsync(ProsimDataRefNames.SimVars.CockpitCameraZoom, 50);

        Assert.Equal([$"write COCKPIT CAMERA ZOOM [{ProsimDataRefNames.SimVars.CockpitCameraZoom.Unit}] 50"], backend.Calls);
    }

    [Fact]
    public async Task AWriteThatIsNotOnTheAllowList_IsRefused_WithAndWithoutAUnit()
    {
        var (service, backend) = Connected();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WriteAsync("RUDDER POSITION", 0.5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WriteAsync("RUDDER POSITION", "position", 0.5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WriteAsync("STEER INPUT CONTROL", "percent over 100", 0.5));

        Assert.Empty(backend.Calls);
    }

    // ---- the probe and the cap share one SimVar ----

    [Fact]
    public async Task ProbeOn_ProbeOff_ThenTheCapWrites_TheRegistrationStays_AndTheWriteIsInTheUnitOfTheCap()
    {
        var (service, backend) = Connected();
        var cap = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
        var probe = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);

        probe.Dispose(); // the steering recording goes off; the cap still reads

        await service.WriteAsync(Angle, SteeringCapCore.WriteUnit, SteeringCapCore.WriteNumber(Math.PI));

        Assert.Equal(
            [$"register {Angle} [radians]", $"write {Angle} [radians] 180"],
            backend.Calls);

        cap.Dispose();
        Assert.Equal($"unregister {Angle}", backend.Calls[^1]);
    }

    [Fact]
    public void TwoSubscribers_AreOneRegistration_ReleasedWithTheLastOne()
    {
        var (service, backend) = Connected();
        var first = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
        var second = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
        var third = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);

        second.Dispose();
        first.Dispose();
        Assert.Equal([$"register {Angle} [radians]"], backend.Calls);

        third.Dispose();
        Assert.Equal([$"register {Angle} [radians]", $"unregister {Angle}"], backend.Calls);
    }

    [Fact]
    public void ANewSubscriberAfterTheLastOneWent_IsRegisteredAgain_WithItsUnit()
    {
        var (service, backend) = Connected();
        service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle).Dispose();

        using var again = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);

        Assert.Equal(
            [$"register {Angle} [radians]", $"unregister {Angle}", $"register {Angle} [radians]"],
            backend.Calls);
    }

    [Fact]
    public async Task ManySubscribersThatComeAndGoAtTheSameTime_LeaveTheLastOneRegistered()
    {
        // The release of the last subscriber ran outside the lock of the subscribe: a
        // subscriber that came between the two lost its registration and its unit.
        for (var round = 0; round < 50; round++)
        {
            var (service, backend) = Connected();
            var held = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
            var go = new ManualResetEventSlim();
            IDataRefSubscription<double>? kept = null;
            var leave = Task.Run(() =>
            {
                go.Wait();
                held.Dispose();
            });
            var come = Task.Run(() =>
            {
                go.Wait();
                kept = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
            });
            go.Set();
            await Task.WhenAll(leave, come);

            // Whatever the order: the calls end with the SimVar registered, in radians.
            var last = backend.Calls.FindLastIndex(call => call.StartsWith("unregister", StringComparison.Ordinal));
            var registeredAfter = backend.Calls.FindLastIndex(call => call == $"register {Angle} [radians]");
            Assert.True(registeredAfter > last, string.Join(" | ", backend.Calls));
            kept!.Dispose();
        }
    }

    [Fact]
    public void AfterAnMsfsDisconnect_TheRegistrationComesBack_WithTheSameUnit()
    {
        var (service, backend) = Connected();
        using var cap = service.Subscribe(ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle);
        using var zoom = service.Subscribe(ProsimDataRefNames.SimVars.CockpitCameraZoom);

        service.DetachBackend();
        var next = new RecordingBackend();
        service.AttachBackend(next);

        Assert.Contains($"register {Angle} [radians]", next.Calls);
        Assert.Contains($"register COCKPIT CAMERA ZOOM [{ProsimDataRefNames.SimVars.CockpitCameraZoom.Unit}]", next.Calls);
        Assert.Equal(2, next.Calls.Count);
    }

    // ---- the route of a write in SimConnect ----

    [Theory]
    [InlineData(Angle, "radians", "radians", "Registered")]   // the unit of the read definition
    [InlineData(Angle, "Radians", "radians", "Registered")]
    [InlineData(Angle, "degrees", "radians", "WriteOnly")]    // the cap: another unit than it reads in
    [InlineData(Angle, "degrees", null, "WriteOnly")]         // nobody reads it: never "number"
    [InlineData(Angle, "number", null, "WriteOnly")]
    [InlineData("L:FSDT_GSX_MENU_OPEN", "number", null, "RegisterLvar")] // as before rc.22
    [InlineData("L:FSDT_GSX_MENU_OPEN", "number", "number", "Registered")]
    [InlineData("l:some_lvar", "number", null, "RegisterLvar")]
    public void TheRouteOfAWrite(string name, string unit, string? registeredUnit, string expected)
    {
        Assert.Equal(expected, SimConnectService.RouteOf(name, unit, registeredUnit).ToString());
    }

    [Fact]
    public void SimConnectService_HasNoNumberFallbackForASimVar()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Sim", "SimConnectService.cs"));

        // The one place that makes a registration for a write is the LVAR route.
        Assert.DoesNotContain("simVarName, \"number\", 2000", source, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(source, @"SimVarService\.LvarUnit, 2000"));
    }

    // ---- the unit of the cap ----

    /// <summary>EA2: the rig test of 2026-12-22. MSFS 2024 stores the raw number as degrees,
    /// so the cap sends degrees through the radians definition.</summary>
    [Fact]
    public void TheCapWrite_IsTheDegreeNumber_ThroughTheRadiansDefinition_OneNamedQuirk()
    {
        Assert.True(SteeringCapCore.WriteRawDegrees);
        Assert.Equal("radians", SteeringCapCore.WriteUnit);
        Assert.Equal(180.0, SteeringCapCore.WriteNumber(Math.PI));
        Assert.Equal(0.0, SteeringCapCore.WriteNumber(0));
        Assert.Equal(0.6, SteeringCapCore.WriteNumber(0.6 * Math.PI / 180.0), 12);
        Assert.Equal(1.5, SteeringCapCore.WriteNumber(1.5 * Math.PI / 180.0), 12);

        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Core", "Steering", "SteeringCap.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(source, @"\.WriteAsync\("));
        Assert.Contains("SteeringCapCore.WriteNumber(valueRad)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"degrees\"", source, StringComparison.Ordinal);
    }

    /// <summary>The read definition of the cap is radians, so the write has the same unit
    /// and goes through that definition: no second definition for this SimVar.</summary>
    [Fact]
    public void TheCapWrite_GoesThroughTheReadDefinition()
        => Assert.Equal(
            SimConnectService.WriteRoute.Registered,
            SimConnectService.RouteOf(Angle, SteeringCapCore.WriteUnit, ProsimDataRefNames.SimVars.NosewheelMaxSteeringAngle.Unit));
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ProsimCompanion.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
