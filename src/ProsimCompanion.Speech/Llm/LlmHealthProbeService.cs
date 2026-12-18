using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Llm;

/// <summary>
/// Background LLM health probe (issue #66). The diagnostics page only ever tested the LLM
/// on demand, so a 401 discovered at startup stayed invisible for the whole flight AND a
/// later recovery (key fixed, host woken) went unnoticed. This service probes once shortly
/// after startup to seed <see cref="LlmHealthStore"/>, then re-probes every five minutes
/// while the state is unhealthy so recovery is detected. While Healthy it stays quiet —
/// real calls keep the store current. Degrade-not-fail: an unconfigured LLM never probes
/// and the loop never throws out of the host.
/// </summary>
public sealed class LlmHealthProbeService : IHostedService, IDisposable
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReprobeInterval = TimeSpan.FromMinutes(5);

    private readonly OpenAiChatClient _llm;
    private readonly LlmHealthStore _health;
    private readonly ILogger<LlmHealthProbeService> _logger;
    private readonly CancellationTokenSource _stop = new();

    private readonly Core.EventLog.JsonlEventLog? _eventLog;
    private IDisposable? _healthWatch;
    private LlmHealthState _lastState = LlmHealthState.Unknown;
    private int _modelChecks;
    private int _modelCheckRunning;
    private string? _warnedFor;
    private volatile LlmModelCheck? _lastModelCheck;

    private Task? _loop;
    private int _probes;
    private int _consecutiveFailures;

    /// <summary>The last comparison of the configured model with the server's list; null
    /// before the first one (the Diagnostics VOICE page reads it).</summary>
    public LlmModelCheck? LastModelCheck => _lastModelCheck;

    /// <summary>Probes attempted this session (the diagnostics STATUS page's RETRY line).</summary>
    public int ProbeCount => Volatile.Read(ref _probes);

    /// <summary>Probes failed in a row since the last success; 0 while healthy.</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    /// <param name="eventLog">Session log for <c>llm.model-check</c>; null (tests) records
    /// nothing.</param>
    public LlmHealthProbeService(
        OpenAiChatClient llm,
        LlmHealthStore health,
        ILogger<LlmHealthProbeService> logger,
        Core.EventLog.JsonlEventLog? eventLog = null)
    {
        _eventLog = eventLog;
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(logger);

        _llm = llm;
        _health = health;
        _logger = logger;
    }

    /// <summary>The probe decision, extracted pure for tests: probe when configured AND the
    /// state is not yet known (startup seed) or known-unhealthy (recovery watch). Healthy
    /// needs no probing — live calls report their own outcomes.</summary>
    public static bool ShouldProbe(bool configured, LlmHealthState state)
        => configured && state is LlmHealthState.Unknown
            or LlmHealthState.AuthFailed
            or LlmHealthState.Unreachable;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The model check runs each time the endpoint becomes healthy: the first time is the
        // start-up check, each later time is a recovery (2026-12-19).
        _healthWatch = _health.Observe(OnHealthChanged);
        OnHealthChanged(_health.Snapshot()); // a call can have reported "healthy" before the host started
        _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A probe mid-flight at shutdown — abandoned, nothing to clean up.
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void Dispose()
    {
        _healthWatch?.Dispose();
        _stop.Dispose();
    }

    private void OnHealthChanged(LlmHealthSnapshot snapshot)
    {
        var before = _lastState;
        _lastState = snapshot.State;
        if (snapshot.State != LlmHealthState.Healthy || before == LlmHealthState.Healthy || _stop.IsCancellationRequested)
        {
            return;
        }

        if (Interlocked.Exchange(ref _modelCheckRunning, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var trigger = Interlocked.Increment(ref _modelChecks) == 1 ? "startup" : "recovery";
                await CheckModelAsync(trigger, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "LLM model check failed");
            }
            finally
            {
                Volatile.Write(ref _modelCheckRunning, 0);
            }
        });
    }

    /// <summary>Asks the server for its model list, compares it with the configured name and
    /// records <c>llm.model-check</c>. One warning for each (configured name, served list)
    /// that does not match — a server that ignores the name answers with another model and
    /// nothing else says so (owner's server, 2026-12-18). Never throws.</summary>
    internal async Task<LlmModelCheck> CheckModelAsync(string trigger, CancellationToken ct)
    {
        var configured = _llm.ConfiguredModel;
        IReadOnlyList<string> served = [];
        string? error = null;
        try
        {
            served = await _llm.ListModelsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            error = ex.Message;
        }

        // No list (an error, or a server without the list address) is "not known", not "wrong".
        bool? isServed = error is null && served.Count > 0 ? OpenAiChatClient.IsModelServed(configured, served) : null;
        var check = new LlmModelCheck(configured, served, isServed, error, DateTimeOffset.UtcNow);
        _lastModelCheck = check;
        _eventLog?.Record("llm.model-check", new
        {
            trigger,
            api = _llm.Api.ToString(),
            configured,
            served,
            isServed,
            error,
        });

        if (isServed == false)
        {
            var seen = configured + "|" + string.Join(",", served);
            if (!string.Equals(_warnedFor, seen, StringComparison.Ordinal))
            {
                _warnedFor = seen;
                _logger.LogWarning(
                    "LLM model \"{Configured}\" is not in the server's list ({Served}) — the server can answer with another model; set the model name in the settings",
                    configured, string.Join(", ", served));
            }
        }
        else
        {
            _logger.LogInformation(
                "LLM model check ({Trigger}): configured \"{Configured}\", served {Count} model(s), match {IsServed}",
                trigger, configured, served.Count, isServed);
        }

        return check;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(InitialDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (ShouldProbe(_llm.IsConfigured, _health.Snapshot().State))
                {
                    await ProbeAsync(ct).ConfigureAwait(false);
                }

                await Task.Delay(ReprobeInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Host shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LLM health probe loop stopped unexpectedly");
        }
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        var before = _health.Snapshot().State;
        Interlocked.Increment(ref _probes);
        try
        {
            // CompleteAsync reports the outcome to the health store itself — the probe only
            // has to make the call and log the transition.
            _ = await _llm.CompleteAsync(
                "You are a connectivity test. Reply with the single word OK.", "ping", ct)
                .ConfigureAwait(false);
            Volatile.Write(ref _consecutiveFailures, 0);
            if (before is not LlmHealthState.Healthy)
            {
                _logger.LogInformation("LLM endpoint recovered — free-form styling is back online");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _consecutiveFailures);
            var state = _health.Snapshot();
            if (before != state.State)
            {
                // First detection of this failure mode gets a Warning; repeats stay at Debug
                // so the five-minute cadence never floods the log.
                _logger.LogWarning(
                    "LLM endpoint unhealthy ({State}): {Summary}",
                    state.State, state.LastError ?? ex.Message);
            }
            else
            {
                _logger.LogDebug(ex, "LLM health re-probe still failing ({State})", state.State);
            }
        }
    }
}

/// <summary>One comparison of the configured LLM model with the server's own list.</summary>
/// <param name="Configured">The model name in the settings.</param>
/// <param name="Served">The names the server listed; empty when it gave none.</param>
/// <param name="IsServed">True/false when the list was read; null when it was not.</param>
/// <param name="Error">Why the list was not read; null when it was.</param>
public sealed record LlmModelCheck(
    string Configured,
    IReadOnlyList<string> Served,
    bool? IsServed,
    string? Error,
    DateTimeOffset CheckedUtc);
