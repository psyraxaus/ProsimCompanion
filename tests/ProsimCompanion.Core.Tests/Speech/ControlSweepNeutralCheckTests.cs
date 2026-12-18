using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Speech.Checklists;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The return to neutral of the First Officer's control sweep (2026-12-19). On 2026-12-15
/// 01:12:54Z and 2026-12-18 03:24:56Z the input read 0.172 / 0.086 (pitch) and 0.057 (roll,
/// rudder) right after the centre (raw 512) was written. The last step now waits for
/// |input| ≤ 0.05, writes the centre once more when it does not come, and records the result.
/// </summary>
public sealed class ControlSweepNeutralCheckTests
{
    private const string Analog = "system.analog.A_FC_FO_PITCH";
    private const string Input = "aircraft.flightControls.input.pitch.fo";

    private readonly FakeDataRefs _dataRefs = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly ControlSweepService _sweep;
    private readonly List<int> _waits = [];

    public ControlSweepNeutralCheckTests()
    {
        _sweep = new ControlSweepService(_dataRefs, NullLogger<ControlSweepService>.Instance, eventLog: _eventLog);
        _sweep.Delay = (ms, _) =>
        {
            _waits.Add(ms);
            OnWait?.Invoke(_waits.Count);
            return Task.CompletedTask;
        };
    }

    private Action<int>? OnWait { get; set; }

    private static ControlActionDefinition ToNeutral()
        => new() { Steps = [new ControlSweepStep { Dataref = Analog, To = 0, RampMs = 0 }] };

    private int CentreWrites() => _dataRefs.Writes.Count(w => w.Name == Analog && Equals(w.Value, 512));

    private async Task<System.Text.Json.JsonElement> CheckEventAsync()
    {
        await _eventLog.DisposeAsync();
        return File.ReadAllLines(_eventLog.Path)
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Single(e => e.GetProperty("type").GetString() == "controlcheck.neutral-check")
            .GetProperty("payload");
    }

    [Fact]
    public async Task InputAlreadyNeutral_NoWait_NoRewrite()
    {
        _dataRefs.Values[Input] = 0.0;

        await _sweep.ExecuteAsync(ToNeutral(), CancellationToken.None);

        Assert.Empty(_waits);
        Assert.Equal(1, CentreWrites());
        Assert.Equal("neutral", (await CheckEventAsync()).GetProperty("result").GetString());
    }

    [Fact]
    public async Task ProsimSettlesAMomentLater_WaitsAndWritesNothingMore_AsOn20261215()
    {
        _dataRefs.Values[Input] = 0.172;
        OnWait = count =>
        {
            if (count == 3)
            {
                _dataRefs.Values[Input] = 0.01;
            }
        };

        await _sweep.ExecuteAsync(ToNeutral(), CancellationToken.None);

        Assert.Equal(1, CentreWrites());
        var check = await CheckEventAsync();
        Assert.Equal("neutral-after-wait", check.GetProperty("result").GetString());
        Assert.Equal(300, check.GetProperty("waitedMs").GetInt32());
        Assert.Equal(0.172, check.GetProperty("inputAtWrite").GetDouble());
        Assert.Equal(0.01, check.GetProperty("inputFinal").GetDouble());
        Assert.False(check.GetProperty("rewritten").GetBoolean());
    }

    [Fact]
    public async Task InsideTheTolerance_IsNeutral()
    {
        _dataRefs.Values[Input] = -0.05;

        await _sweep.ExecuteAsync(ToNeutral(), CancellationToken.None);

        Assert.Empty(_waits);
        Assert.Equal("neutral", (await CheckEventAsync()).GetProperty("result").GetString());
    }

    [Fact]
    public async Task CentreDidNotLand_WritesItOnceMore_ThenItIsNeutral()
    {
        _dataRefs.Values[Input] = 0.172;
        OnWait = _ =>
        {
            // ProSim follows only the second write of the centre.
            if (CentreWrites() == 2)
            {
                _dataRefs.Values[Input] = 0.0;
            }
        };

        await _sweep.ExecuteAsync(ToNeutral(), CancellationToken.None);

        Assert.Equal(2, CentreWrites());
        var check = await CheckEventAsync();
        Assert.Equal("neutral-after-rewrite", check.GetProperty("result").GetString());
        Assert.True(check.GetProperty("rewritten").GetBoolean());
        Assert.Equal(1100, check.GetProperty("waitedMs").GetInt32());
    }

    [Fact]
    public async Task NeverNeutral_WritesTheCentreOnceMoreOnly_AndSaysSo()
    {
        _dataRefs.Values[Input] = 0.172;

        await _sweep.ExecuteAsync(ToNeutral(), CancellationToken.None);

        Assert.Equal(2, CentreWrites());
        Assert.Equal(20, _waits.Count);
        var check = await CheckEventAsync();
        Assert.Equal("not-neutral", check.GetProperty("result").GetString());
        Assert.Equal(0.172, check.GetProperty("inputFinal").GetDouble());
        Assert.Equal(2000, check.GetProperty("waitedMs").GetInt32());
    }

    [Fact]
    public async Task AStepToFullDeflection_HasNoNeutralCheck()
    {
        _dataRefs.Values[Input] = -1.0;

        await _sweep.ExecuteAsync(
            new ControlActionDefinition { Steps = [new ControlSweepStep { Dataref = Analog, To = 1, RampMs = 0 }] },
            CancellationToken.None);

        Assert.Empty(_waits);
        await _eventLog.DisposeAsync();
        Assert.DoesNotContain("controlcheck.neutral-check", File.ReadAllText(_eventLog.Path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelInTheWait_ForcesNeutral_AndThrows()
    {
        _dataRefs.Values[Input] = 0.172;
        using var cts = new CancellationTokenSource();
        _sweep.Delay = (_, token) =>
        {
            cts.Cancel();
            return Task.FromCanceled(token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sweep.ExecuteAsync(ToNeutral(), cts.Token));

        // The step's own write, then the three axes of ForceNeutral.
        Assert.Equal(2, CentreWrites());
    }
}
