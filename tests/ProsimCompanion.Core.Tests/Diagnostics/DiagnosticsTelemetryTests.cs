using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Sync;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Diagnostics;

/// <summary>The pure cores of the rc.19 diagnostics telemetry (2026-12-15): doors, frozen sim,
/// microphone input, subsystem edges, view presses, and the name maps of the control check.
/// Telemetry only — none of these changes what the app does.</summary>
public sealed class DiagnosticsTelemetryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 21, 0, 0, TimeSpan.Zero);

    // ---- doors ----

    private static DoorView[] Doors(bool open1L, bool known = true, bool cargoOpen = false) =>
    [
        new("1L", false, open1L, known),
        new("4L", false, false, known),
        new("FWD CGO", true, cargoOpen, known),
    ];

    [Fact]
    public void DoorCompact_ListsOpenDoors_EmptyWhenAllClosed_NullWhenUnknown()
    {
        Assert.Equal("1L FWD-CGO", DoorChangeTracker.Compact(Doors(open1L: true, cargoOpen: true)));
        Assert.Equal("", DoorChangeTracker.Compact(Doors(open1L: false)));
        Assert.Null(DoorChangeTracker.Compact(Doors(open1L: true, known: false)));
    }

    [Fact]
    public void DoorChanges_FirstReadIsTheBaseline_ThenEveryChangeOnce()
    {
        var tracker = new DoorChangeTracker();

        Assert.Empty(tracker.Changes(Doors(open1L: true)));
        Assert.Empty(tracker.Changes(Doors(open1L: true)));
        Assert.Equal([new DoorChange("1L", false)], tracker.Changes(Doors(open1L: false)));
        Assert.Equal([new DoorChange("1L", true)], tracker.Changes(Doors(open1L: true)));
    }

    [Fact]
    public void DoorChanges_AnUnknownDoor_IsNoChange()
    {
        var tracker = new DoorChangeTracker();
        tracker.Changes(Doors(open1L: true));

        // The feed went stale (ProSim reconnect): not a burst of "closed".
        Assert.Empty(tracker.Changes(Doors(open1L: false, known: false)));
        Assert.Empty(tracker.Changes(Doors(open1L: true)));
    }

    [Fact]
    public void DoorWriteLedger_NamesTheAppInsideTheWindow_ElseExternal()
    {
        var ledger = new DoorWriteLedger();
        ledger.Note("1L", open: false, "GsxDoorService", T0);

        Assert.Equal("app:GsxDoorService", ledger.SourceOf("1L", open: false, T0.AddSeconds(2)));
        Assert.Equal("external", ledger.SourceOf("1L", open: true, T0.AddSeconds(2)));  // the other way: not ours
        Assert.Equal("external", ledger.SourceOf("1L", open: false, T0.AddSeconds(5))); // too late
        Assert.Equal("external", ledger.SourceOf("4L", open: false, T0.AddSeconds(1))); // another door
    }

    [Fact]
    public void GsxDoorService_DoorLabels_AreTheReadersLabels()
    {
        Assert.Equal("1L", GsxDoorService.DoorLabel(ProsimDataRefNames.Door1L.Name));
        Assert.Equal("FWD CGO", GsxDoorService.DoorLabel(ProsimDataRefNames.DoorCargoForward.Name));
        Assert.Equal("BULK", GsxDoorService.DoorLabel(ProsimDataRefNames.DoorCargoBulk.Name));
        Assert.Null(GsxDoorService.DoorLabel("doors.wing.left.1"));
    }

    [Fact]
    public void FlightSample_CarriesTheDoorField_AndADoorChangeIsANewSample()
    {
        var core = new FlightSampleRecorderCore();
        var view = new FlightStateView(
            FlightPhase.Preflight,
            new FlightDataSnapshot { IsValid = true, IsReady = true, OnGround = true },
            HasBeenAirborneThisSession: false,
            IsLive: true);

        var first = core.Next(view, T0, FlightStateOptions.Default, "1L");
        Assert.Equal("1L", first!.Doors);
        Assert.Null(core.Next(view, T0.AddSeconds(1), FlightStateOptions.Default, "1L"));
        Assert.Equal("", core.Next(view, T0.AddSeconds(2), FlightStateOptions.Default, "")!.Doors);

        // Omitted when unknown, so older recordings and their readers are unchanged.
        Assert.DoesNotContain("drs", JsonSerializer.Serialize(FlightSample.From(view)), StringComparison.Ordinal);
        Assert.Contains("\"drs\":\"1L\"", JsonSerializer.Serialize(first), StringComparison.Ordinal);
    }

    // ---- frozen sim ----

    private static FlightDataSnapshot Parked(double fob, bool apu = true, double ias = 0) => new()
    {
        IsValid = true,
        IsReady = true,
        OnGround = true,
        AircraftPowered = true,
        ApuRunning = apu,
        FuelOnBoardKg = fob,
        IndicatedAirspeedKt = ias,
    };

    [Fact]
    public void Frozen_ApuRunningFiveMinutes_FuelNeverMoves_RaisesOnce_ThenClears()
    {
        var core = new SimFrozenCore();
        var edges = new List<SimFrozenEdge>();
        for (var s = 0; s <= 400; s += 10)
        {
            // The airspeed value moves, so only the fuel suspicion can trip.
            edges.AddRange(core.Tick(Parked(5100, ias: s), T0.AddSeconds(s)));
        }

        var raised = Assert.Single(edges);
        Assert.True(raised.Raised);
        Assert.Equal(SimFrozenCore.FuelStatic, raised.Reason);

        var cleared = Assert.Single(core.Tick(Parked(5099, ias: 1), T0.AddSeconds(410)));
        Assert.False(cleared.Raised);
        Assert.Equal(SimFrozenCore.FuelStatic, cleared.Reason);
    }

    [Fact]
    public void Frozen_FuelBurning_OrNothingRunning_RaisesNothing()
    {
        var burning = new SimFrozenCore();
        var idle = new SimFrozenCore();
        for (var s = 0; s <= 600; s += 10)
        {
            Assert.Empty(burning.Tick(Parked(5100 - s * 0.03, ias: s), T0.AddSeconds(s)));
            Assert.DoesNotContain(
                idle.Tick(Parked(5100, apu: false, ias: s), T0.AddSeconds(s)),
                e => e.Reason == SimFrozenCore.FuelStatic);
        }
    }

    [Fact]
    public void Frozen_IdenticalSampleTwoMinutesWhilePowered_RaisesStateStatic_ClearsOnAnyChange()
    {
        var core = new SimFrozenCore();
        var edges = new List<SimFrozenEdge>();
        for (var s = 0; s <= 130; s += 5)
        {
            edges.AddRange(core.Tick(Parked(5100, apu: false), T0.AddSeconds(s)));
        }

        var raised = Assert.Single(edges);
        Assert.True(raised.Raised);
        Assert.Equal(SimFrozenCore.StateStatic, raised.Reason);

        var cleared = Assert.Single(core.Tick(Parked(5100, apu: false, ias: 2), T0.AddSeconds(135)));
        Assert.False(cleared.Raised);
    }

    [Fact]
    public void Frozen_NoData_EndsTheEpisode()
    {
        var core = new SimFrozenCore();
        for (var s = 0; s <= 130; s += 5)
        {
            core.Tick(Parked(5100, apu: false), T0.AddSeconds(s));
        }

        Assert.Contains(core.Tick(null, T0.AddSeconds(140)), e => !e.Raised && e.Reason == SimFrozenCore.StateStatic);
        Assert.Empty(core.Tick(null, T0.AddSeconds(150)));
    }

    // ---- microphone ----

    private static byte[] Tone(short amplitude, int samples = 800)
    {
        var buffer = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            BitConverter.TryWriteBytes(buffer.AsSpan(i * 2), i % 2 == 0 ? amplitude : (short)-amplitude);
        }

        return buffer;
    }

    [Fact]
    public void Meter_ReportsTheLevelOnceAMinute_WhileListening()
    {
        var meter = new AsrInputMeter();
        AsrInputLevel? level = null;
        for (var s = 0; s <= 60; s += 5)
        {
            meter.Push(Tone(3277), 1600); // about -20 dBFS
            level = meter.Tick(T0.AddSeconds(s), listening: true).Level ?? level;
        }

        Assert.NotNull(level);
        Assert.Equal(-20, level!.RmsDb, 0);
        Assert.Equal(-20, level.PeakDb, 0);
        Assert.Equal(13, level.Frames);
        Assert.Equal(60, level.Seconds);
    }

    [Fact]
    public void Meter_NoFramesForAMinute_RaisesNoInputOnce_AndClearsWhenSoundReturns()
    {
        var meter = new AsrInputMeter();
        var edges = new List<AsrNoInputEdge>();
        for (var s = 0; s <= 120; s += 5)
        {
            if (meter.Tick(T0.AddSeconds(s), listening: true).NoInput is { } edge)
            {
                edges.Add(edge);
            }
        }

        var raised = Assert.Single(edges);
        Assert.True(raised.Raised);
        Assert.Equal(AsrInputMeter.NoFrames, raised.Reason);

        meter.Push(Tone(1000), 1600);
        var cleared = meter.Tick(T0.AddSeconds(125), listening: true).NoInput;
        Assert.NotNull(cleared);
        Assert.False(cleared!.Raised);
    }

    [Fact]
    public void Meter_FramesOfZeros_AreDigitalSilence()
    {
        var meter = new AsrInputMeter();
        AsrNoInputEdge? edge = null;
        for (var s = 0; s <= 65; s += 5)
        {
            meter.Push(new byte[1600], 1600);
            edge = meter.Tick(T0.AddSeconds(s), listening: true).NoInput ?? edge;
        }

        Assert.NotNull(edge);
        Assert.True(edge!.Raised);
        Assert.Equal(AsrInputMeter.DigitalSilence, edge.Reason);
    }

    [Fact]
    public void Meter_AClosedMicrophone_IsNotASilentOne()
    {
        var meter = new AsrInputMeter();
        for (var s = 0; s <= 300; s += 5)
        {
            var report = meter.Tick(T0.AddSeconds(s), listening: false);
            Assert.Null(report.Level);
            Assert.Null(report.NoInput);
        }

        // Listening again: the minute starts now.
        Assert.Null(meter.Tick(T0.AddSeconds(305), listening: true).NoInput);
        Assert.Null(meter.Tick(T0.AddSeconds(360), listening: true).NoInput);
        Assert.NotNull(meter.Tick(T0.AddSeconds(366), listening: true).NoInput);
    }

    // ---- subsystems ----

    private static KeyValuePair<string, ConnectionState>[] Status(ConnectionState prosim, ConnectionState gsx) =>
    [
        new(Subsystems.Gsx, gsx),
        new(Subsystems.Prosim, prosim),
    ];

    [Fact]
    public void SubsystemChanges_NameTheEdge_AndCountReconnects()
    {
        var tracker = new SubsystemChangeTracker();

        Assert.Equal(2, tracker.Changes(Status(ConnectionState.Connected, ConnectionState.Disconnected)).Count);
        Assert.Empty(tracker.Changes(Status(ConnectionState.Connected, ConnectionState.Disconnected)));

        var lost = Assert.Single(tracker.Changes(Status(ConnectionState.Disconnected, ConnectionState.Disconnected)));
        Assert.Equal(new SubsystemChange(Subsystems.Prosim, "Connected", "Disconnected", 0), lost);

        var back = Assert.Single(tracker.Changes(Status(ConnectionState.Connected, ConnectionState.Disconnected)));
        Assert.Equal(new SubsystemChange(Subsystems.Prosim, "Disconnected", "Connected", 1), back);
        Assert.Equal(1, tracker.ReconnectsOf(Subsystems.Prosim));
        Assert.Equal(0, tracker.ReconnectsOf(Subsystems.Gsx));
    }

    // ---- control check and jetway name maps ----

    [Theory]
    [InlineData("pitch", "aircraft.flightControls.input.pitch.captain", "system.analog.A_FC_CAPT_PITCH")]
    [InlineData("roll", "aircraft.flightControls.input.roll.fo", "system.analog.A_FC_FO_ROLL")]
    [InlineData("rudder", "aircraft.flightControls.input.yaw", "system.analog.A_FC_CAPT_RUDDER")]
    [InlineData("tiller", "aircraft.flightControls.input.tiller.captain", null)]
    public void ControlMonitor_RawAnalog_FollowsTheMonitoredSide(string axis, string dataref, string? expected)
        => Assert.Equal(expected, ControlMonitor.RawAnalogName(new MonitorAxisSpec(axis, axis, dataref, "+", "-", "0")));

    [Theory]
    [InlineData("system.analog.A_FC_FO_PITCH", "aircraft.flightControls.input.pitch.fo")]
    [InlineData("system.analog.A_FC_CAPT_PITCH", "aircraft.flightControls.input.pitch.captain")]
    [InlineData("system.analog.A_FC_FO_ROLL", "aircraft.flightControls.input.roll.fo")]
    [InlineData("system.analog.A_FC_FO_RUDDER", "aircraft.flightControls.input.yaw")]
    [InlineData("system.analog.A_FC_FO_TILLER", null)]
    public void ControlSweep_ReadBack_IsTheInputOfTheWrittenSide(string written, string? expected)
        => Assert.Equal(expected, ControlSweepService.InputFor(written)?.Name);

    [Theory]
    [InlineData(GsxServiceState.Active, GsxServiceState.Callable, "connected")]
    [InlineData(GsxServiceState.Callable, GsxServiceState.Completed, "connected")]
    [InlineData(GsxServiceState.Requested, GsxServiceState.Callable, "moving")]
    [InlineData(GsxServiceState.Callable, GsxServiceState.NotAvailable, "disconnected")]
    [InlineData(null, null, "disconnected")]
    public void JetwayStateWord_FromTheTwoServices(GsxServiceState? jetway, GsxServiceState? stairs, string expected)
        => Assert.Equal(expected, GsxJetwayStairsService.JetwayStateWord(jetway, stairs));

    // ---- view presses ----

    [Theory]
    [InlineData(3, 2, true)]
    [InlineData(3, 3, false)]
    public async Task ViewPressProbe_RecordsBeforeAfterAndChanged(int before, int after, bool changed)
    {
        var dir = Path.Combine(Path.GetTempPath(), "pc-viewprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var eventLog = new JsonlEventLog(dir, NullLogger<JsonlEventLog>.Instance);
        try
        {
            var session = new SimSessionStore();
            session.Publish(SimSessionSnapshot.Empty with { CameraState = before });
            var probe = new ViewPressProbe(
                session,
                eventLog,
                NullLogger<ViewPressProbe>.Instance,
                _ =>
                {
                    session.Publish(SimSessionSnapshot.Empty with { CameraState = after });
                    return Task.CompletedTask;
                });

            await probe.ObserveAsync("Cockpit", probe.Before(), "Success");
            var path = eventLog.Path;
            await eventLog.DisposeAsync();

            var payload = File.ReadAllLines(path)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .Single(e => e.GetProperty("type").GetString() == "view.pressed")
                .GetProperty("payload");
            Assert.Equal("Cockpit", payload.GetProperty("requested").GetString());
            Assert.Equal(before, payload.GetProperty("before").GetInt32());
            Assert.Equal(after, payload.GetProperty("after").GetInt32());
            Assert.Equal(changed, payload.GetProperty("changed").GetBoolean());
        }
        finally
        {
            await eventLog.DisposeAsync();
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // A temp folder left behind is no test failure.
            }
        }
    }
}
