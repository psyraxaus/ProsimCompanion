using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Playback;

namespace ProsimCompanion.Speech.Cabin;

/// <summary>
/// The Prosim2GSX "cabin ding" cues: an optional chime at application start and one when the
/// final loadsheet is transmitted. Plays through the synthesized cabin chime directly (not the
/// speech arbiter) — a ding is an ambience cue, not an utterance, and must not queue behind or
/// suppress FO speech.
/// <para>rc.20, CI: with ProSim's own chime on, the start ding was always the synthesized
/// one, because the app starts before its ProSim connection is up (2026-12-19: three starts,
/// three warnings with a stack trace). The start ding now waits for ProSim, up to
/// <see cref="StartupProsimWait"/>; when ProSim is still away the synthesized chime plays.
/// The final-loadsheet ding never waits.</para>
/// </summary>
public sealed class CabinDingService : IHostedService, IDisposable
{
    private readonly LoadsheetStore _loadsheets;
    private readonly ISpeechPlayback _playback;
    private readonly IOptionsMonitor<CabinOptions> _options;
    private readonly ILogger<CabinDingService> _logger;
    /// <summary>The longest wait of the start ding for the ProSim connection.</summary>
    public static readonly TimeSpan StartupProsimWait = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ProsimPoll = TimeSpan.FromMilliseconds(500);

    private readonly ICabinChime? _cabinChime;
    private readonly CancellationTokenSource _shutdown = new();
    private LoadsheetSlotStatus _lastFinalStatus = LoadsheetSlotStatus.None;
    private IDisposable? _subscription;

    public CabinDingService(
        LoadsheetStore loadsheets,
        ISpeechPlayback playback,
        IOptionsMonitor<CabinOptions> options,
        ILogger<CabinDingService> logger,
        ICabinChime? cabinChime = null)
    {
        _cabinChime = cabinChime;
        ArgumentNullException.ThrowIfNull(loadsheets);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _loadsheets = loadsheets;
        _playback = playback;
        _options = options;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lastFinalStatus = _loadsheets.Snapshot().Final.Status;
        _subscription = _loadsheets.Observe(OnLoadsheetsChanged);

        if (_options.CurrentValue.DingOnStartup)
        {
            Play("startup", waitForProsim: true);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _shutdown.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose() => _shutdown.Dispose();

    private void OnLoadsheetsChanged(LoadsheetSnapshot snapshot)
    {
        // Edge-detect the final going to Sent — resends re-enter Sent from Generating and
        // ding again, which matches the predecessor (every transmitted final chimed).
        var status = snapshot.Final.Status;
        var wasSent = _lastFinalStatus == LoadsheetSlotStatus.Sent;
        _lastFinalStatus = status;

        if (status == LoadsheetSlotStatus.Sent && !wasSent && _options.CurrentValue.DingOnFinal)
        {
            Play("final loadsheet");
        }
    }

    /// <summary>Test seam: the poll wait of the start ding.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>The start ding task, for the tests to await.</summary>
    internal Task LastPlay { get; private set; } = Task.CompletedTask;

    /// <summary>Waits until ProSim is connected, <see cref="StartupProsimWait"/> at most.
    /// Only with ProSim's chime on: the synthesized chime needs no ProSim.</summary>
    private async Task WaitForProsimAsync(CabinChime chime, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        while (_options.CurrentValue.UseProsimChime && !chime.ProsimConnected && waited < StartupProsimWait)
        {
            await Delay(ProsimPoll, cancellationToken).ConfigureAwait(false);
            waited += ProsimPoll;
        }

        if (waited > TimeSpan.Zero)
        {
            _logger.LogInformation(
                "Start ding: waited {WaitedMs} ms for ProSim (connected: {Connected})", (int)waited.TotalMilliseconds, chime.ProsimConnected);
        }
    }

    private void Play(string reason, bool waitForProsim = false)
        => LastPlay = Task.Run(async () =>
        {
            try
            {
                if (waitForProsim && _cabinChime is CabinChime own)
                {
                    await WaitForProsimAsync(own, _shutdown.Token).ConfigureAwait(false);
                }

                // Through the one cabin-chime seam: the synthesized chime, or ProSim's own.
                if (_cabinChime is not null)
                {
                    await _cabinChime.RingAsync("cabin ding: " + reason, _shutdown.Token).ConfigureAwait(false);
                }
                else
                {
                    await _playback.PlayChimeAsync("cabin", _shutdown.Token, "cabin ding: " + reason).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // shutdown — fine
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Cabin ding ({Reason}) failed", reason);
            }
        });
}
