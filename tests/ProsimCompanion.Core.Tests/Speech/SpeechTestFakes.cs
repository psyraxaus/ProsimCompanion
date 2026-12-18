using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Settable phase source so engine tests can drive phases without the state engine.</summary>
internal sealed class FakePhaseSource : IFlightPhaseSource
{
    public FlightPhase CurrentPhase { get; private set; } = FlightPhase.Unknown;

    /// <summary>Settable data sample + airborne latch for <see cref="Snapshot"/>.</summary>
    public FlightDataSnapshot? Data { get; set; }

    public bool HasBeenAirborneThisSession { get; set; }

    /// <summary>Defaults live so existing module tests exercise their logic; the gate tests
    /// flip it with <see cref="SetLive"/>.</summary>
    public bool IsLive { get; private set; } = true;

    public event EventHandler<FlightPhaseChangedEventArgs>? PhaseChanged;

    public event Action<bool>? LiveChanged;

    public bool IsPaused => false;

    public event Action<FlightPauseChange>? PauseChanged
    {
        add { }
        remove { }
    }

    public event Action? SessionReset;

    public FlightStateView Snapshot() => new(CurrentPhase, Data, HasBeenAirborneThisSession, IsLive);

    /// <summary>A genuine session end as the engine would report it (issue #168).</summary>
    public void RaiseSessionReset() => SessionReset?.Invoke();

    public void SetLive(bool live)
    {
        if (IsLive == live)
        {
            return;
        }

        IsLive = live;
        LiveChanged?.Invoke(live);
    }

    public void SetPhase(FlightPhase phase)
    {
        var previous = CurrentPhase;
        CurrentPhase = phase;
        PhaseChanged?.Invoke(this, new FlightPhaseChangedEventArgs(previous, phase));
    }
}

/// <summary>Captures enqueued requests; every submission resolves Spoken.</summary>
internal sealed class FakeArbiter : ISpeechArbiter
{
    public List<SpeechRequest> Requests { get; } = [];

    public event Action<SpeechArbiterEvent>? Observed
    {
        add { }
        remove { }
    }

    public Task<SpeechOutcome> EnqueueAsync(SpeechRequest request, CancellationToken cancellationToken = default)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        return Task.FromResult(Outcome?.Invoke(request) ?? SpeechOutcome.Spoken);
    }

    /// <summary>The outcome of a submission; null (the default) = every one is Spoken.</summary>
    public Func<SpeechRequest, SpeechOutcome>? Outcome { get; set; }

    public Task<SpeechOutcome> SpeakAsync(
        string text, SpeechPriority priority = SpeechPriority.Normal, CancellationToken cancellationToken = default)
        => EnqueueAsync(new SpeechRequest(text, priority), cancellationToken);

    public IReadOnlyList<string> Tags
    {
        get
        {
            lock (Requests)
            {
                return [.. Requests.Select(r => r.Tag ?? "")];
            }
        }
    }
}

/// <summary>Settable flight-data source (also serves placard validity re-sampling).</summary>
internal sealed class FakeFlightSource : IFlightDataSource
{
    public FlightDataSnapshot Snapshot { get; set; } = new() { IsValid = false };

    public FlightDataSnapshot Sample() => Snapshot;
}

internal static class SpeechTestSupport
{
    public static IOptionsMonitor<SopOptions> SopMonitor(SopOptions options)
    {
        var monitor = new Mock<IOptionsMonitor<SopOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
        return monitor.Object;
    }

    public static IOptionsMonitor<WebUiOptions> WebUiMonitor(WebUiOptions options)
    {
        var monitor = new Mock<IOptionsMonitor<WebUiOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
        return monitor.Object;
    }

    public static IOptionsMonitor<SpeechOptions> SpeechMonitor(SpeechOptions options)
    {
        var monitor = new Mock<IOptionsMonitor<SpeechOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
        return monitor.Object;
    }

    public static IOptionsMonitor<ChecklistOptions> ChecklistMonitor(ChecklistOptions options)
    {
        var monitor = new Mock<IOptionsMonitor<ChecklistOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
        return monitor.Object;
    }

    public static IOptionsMonitor<BriefingOptions> BriefingMonitor(BriefingOptions options)
    {
        var monitor = new Mock<IOptionsMonitor<BriefingOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => options);
        return monitor.Object;
    }

    /// <summary>A real event log writing to a throwaway temp directory.</summary>
    public static JsonlEventLog TempEventLog()
        => new(Directory.CreateTempSubdirectory("pc-tests-").FullName, NullLogger<JsonlEventLog>.Instance);

    /// <summary>A phrase bank over a throwaway directory — no phrases.json, so the shipped
    /// default pools apply.</summary>
    public static ProsimCompanion.Speech.Persona.PhraseBank PhraseBank()
        => new(
            Directory.CreateTempSubdirectory("pc-tests-phrases-").FullName,
            NullLogger<ProsimCompanion.Speech.Persona.PhraseBank>.Instance);

    /// <summary>A persona service over the given options (defaults = persona off).</summary>
    public static ProsimCompanion.Speech.Persona.PersonaService Persona(PersonaOptions? options = null)
    {
        var monitor = new Mock<IOptionsMonitor<PersonaOptions>>();
        var value = options ?? new PersonaOptions();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => value);
        return new ProsimCompanion.Speech.Persona.PersonaService(
            monitor.Object,
            PhraseBank(),
            new ProsimCompanion.Speech.Persona.QuietState());
    }
}
