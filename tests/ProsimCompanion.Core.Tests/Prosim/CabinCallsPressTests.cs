using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics.Metrics;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Prosim.DataRefs;
using Xunit;

namespace ProsimCompanion.Core.Tests.Prosim;

/// <summary>The CALLS FWD / AFT press for ProSim's own cabin chime (2026-12-19): the write
/// gate, and the rule that a momentary press always ends at 0.</summary>
[Collection("ProsimWriteGateHook")]
public sealed class CabinCallsPressTests : IAsyncDisposable
{
    private readonly ProsimDataRefService _service = new(
        OptionsSupport.Monitor(new ProsimOptions { MomentaryPressHoldMs = 1, MomentaryPressGapMs = 1 }),
        NullLogger<ProsimDataRefService>.Instance, new RateRegistry());

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private sealed class Backend : IDataRefBackend
    {
        public List<(string Name, object? Value)> Writes { get; } = [];

        /// <summary>The 0-based write that throws; -1 = none.</summary>
        public int FailAt { get; set; } = -1;

        public void EnsureRegistered(string name, int intervalMs)
        {
        }

        public void Unregister(string name)
        {
        }

        public Task WriteValueAsync(string name, object? value, CancellationToken cancellationToken)
        {
            lock (Writes)
            {
                var index = Writes.Count;
                Writes.Add((name, value));
                if (index == FailAt)
                {
                    throw new InvalidOperationException("the link dropped");
                }
            }

            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(ProsimDataRefNames.OhCallsFwd)]
    [InlineData(ProsimDataRefNames.OhCallsAft)]
    [InlineData(ProsimDataRefNames.OhCallsMech)]
    public void TheWriteGate_AllowsTheThreeCallsButtons(string name)
        => Assert.True(ProsimWriteGate.IsAllowed(name));

    [Theory]
    [InlineData("system.switches.S_OH_CALLS_EMER")]
    [InlineData("system.switches.S_OH_CALLS_ALL")]
    [InlineData("system.switches.S_OH_FIRE_ENG1_BUTTON")]
    [InlineData("system.switches.S_OH_ELEC_BAT1")]
    [InlineData("system.audio.Cabin_call_fwd")]                       // read-only: never written
    [InlineData("system.indicators.I_ASP_CAB_CALL")]
    public void TheWriteGate_StillRefusesOtherOverheadWrites(string name)
    {
        Assert.False(ProsimWriteGate.IsAllowed(name));
        Assert.Throws<InvalidOperationException>(() => ProsimWriteGate.EnsureAllowed(name));
    }

    [Theory]
    [InlineData(ProsimDataRefNames.OhCallsFwd)]
    [InlineData(ProsimDataRefNames.OhCallsAft)]
    public async Task AMomentaryPress_Writes1_ThenAlways0(string name)
    {
        var backend = new Backend();
        _service.AttachBackend(backend);

        await _service.PressMomentaryAsync(name);

        Assert.Equal([(name, (object?)1), (name, (object?)0)], backend.Writes);
    }

    [Fact]
    public async Task WhenTheReleaseWriteFails_ThePressFails_AndTheButtonIsWrittenBackTo0OnceMore()
    {
        var backend = new Backend { FailAt = 1 };                     // the write of 0 throws
        _service.AttachBackend(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PressMomentaryAsync(ProsimDataRefNames.OhCallsFwd));

        Assert.Equal(
            [(ProsimDataRefNames.OhCallsFwd, (object?)1), (ProsimDataRefNames.OhCallsFwd, (object?)0), (ProsimDataRefNames.OhCallsFwd, (object?)0)],
            backend.Writes);
    }

    [Fact]
    public async Task WhenThePressWriteItselfFails_NothingIsWrittenBack()
    {
        var backend = new Backend { FailAt = 0 };                     // the write of 1 throws: the button was never pushed
        _service.AttachBackend(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PressMomentaryAsync(ProsimDataRefNames.OhCallsFwd));

        Assert.Single(backend.Writes);
    }

    [Fact]
    public async Task WithNoProSim_ThePressThrows_SoTheChimeFallsBack()
        => await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PressMomentaryAsync(ProsimDataRefNames.OhCallsFwd));
}
