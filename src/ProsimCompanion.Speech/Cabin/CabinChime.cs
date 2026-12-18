using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Playback;

namespace ProsimCompanion.Speech.Cabin;

/// <summary>The cabin's chime before a call, a report or a ding — the one place the app's
/// three cabin-chime callers go through (the purser's call, the start-up and final-loadsheet
/// dings, and a spoken line that carries the "cabin" chime).</summary>
public interface ICabinChime
{
    /// <summary>Rings the cabin chime. Returns when the chime has had its time, so a voice
    /// that follows does not start over it.</summary>
    /// <param name="reason">Why it rings, for the log and the <c>cabin.chime</c> event.</param>
    /// <param name="waitForAtc">False when the caller already waited for ATC (the arbiter's
    /// own rule): then the chime rings at once.</param>
    Task RingAsync(string reason, CancellationToken cancellationToken, bool waitForAtc = true);
}

/// <summary>
/// Synthesized chime, or ProSim's own (2026-12-19, option <c>cabin.useProsimChime</c>, off by
/// default). ProSim has no writable "the cabin calls the flight deck" input; the owner pressed
/// the overhead CALLS button on the hardware and heard ProSim's cabin chime (ProSim 1.76b8).
/// So with the option on the app presses CALLS FWD or AFT for a moment and ProSim's own
/// pipeline plays the sound through ProSim audio — the same way the ground crew's MECH call is
/// rung (<see cref="Crew.InterphoneRing"/>). On the real aircraft that button calls the cabin.
/// <para>A chime is never lost: when the press fails (ProSim is not connected, the write is
/// refused) the synthesized chime plays in the same call, with one warning per episode.</para>
/// <para>ProSim plays its chime asynchronously, so after the press the call waits
/// <see cref="ProsimChimeSettle"/> before it returns. With
/// <c>sayIntentions.waitForAtcBeforeSpeaking</c> on, the press waits while ATC transmits
/// (<see cref="AtcTransmittingRule.MaxDefer"/> at most): a chime followed by a voice that is
/// then held for 20 s is worse than a late chime.</para>
/// </summary>
public sealed class CabinChime : ICabinChime, IDisposable
{
    public const string EventName = "cabin.chime";
    public const string ButtonFwd = "FWD";
    public const string ButtonAft = "AFT";

    /// <summary>The wait after the press before a voice may follow: the length of the
    /// synthesized cabin chime (190 + 45 + 240 ms), rounded up.</summary>
    public static readonly TimeSpan ProsimChimeSettle = TimeSpan.FromMilliseconds(500);

    /// <summary>How long ProSim's sound state and the ACP CALL lamps are watched after the press.</summary>
    public static readonly TimeSpan SampleWindow = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan SamplePoll = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan AtcPoll = TimeSpan.FromMilliseconds(250);

    private readonly IOptionsMonitor<CabinOptions> _options;
    private readonly ISpeechPlayback _playback;
    private readonly IProsimDataRefs _dataRefs;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<CabinChime> _logger;
    private readonly SayIntentions.AtcRadioWatch? _atcRadio;
    private readonly IOptionsMonitor<SayIntentionsOptions>? _sayIntentions;
    private readonly object _gate = new();
    private IDataRefSubscription<int>[]? _sounds;
    private IDataRefSubscription<int>[]? _lamps;
    private bool _fallbackLogged;

    public CabinChime(
        IOptionsMonitor<CabinOptions> options,
        ISpeechPlayback playback,
        IProsimDataRefs dataRefs,
        JsonlEventLog eventLog,
        ILogger<CabinChime> logger,
        SayIntentions.AtcRadioWatch? atcRadio = null,
        IOptionsMonitor<SayIntentionsOptions>? sayIntentions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _playback = playback;
        _dataRefs = dataRefs;
        _eventLog = eventLog;
        _logger = logger;
        _atcRadio = atcRadio;
        _sayIntentions = sayIntentions;
    }

    /// <summary>Test seam: the waits (settle, ATC poll, sample poll).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>Test seam: "ATC is talking now"; null = the radio watch with the option.</summary>
    internal Func<bool>? AtcTalking { get; set; }

    /// <summary>The sampling task of the last ProSim chime, for the tests to await.</summary>
    internal Task LastSample { get; private set; } = Task.CompletedTask;

    /// <summary>"FWD" or "AFT" from the option; anything else is FWD.</summary>
    public static string Button(CabinOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return string.Equals(options.ProsimChimeButton?.Trim(), ButtonAft, StringComparison.OrdinalIgnoreCase) ? ButtonAft : ButtonFwd;
    }

    public async Task RingAsync(string reason, CancellationToken cancellationToken, bool waitForAtc = true)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? "unnamed" : reason.Trim();
        var options = _options.CurrentValue;
        if (!options.UseProsimChime)
        {
            await SynthAsync(why, button: null, fallback: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        var button = Button(options);
        var atcWaitedMs = waitForAtc ? await WaitForAtcAsync(cancellationToken).ConfigureAwait(false) : 0;
        var watch = StartWatch();
        try
        {
            await _dataRefs.PressMomentaryAsync(
                button == ButtonAft ? ProsimDataRefNames.OhCallsAft : ProsimDataRefNames.OhCallsFwd, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            watch.Stop();
            throw;
        }
        catch (Exception ex)
        {
            watch.Stop();
            // One warning per episode: the next good press ends the episode.
            if (!_fallbackLogged)
            {
                _fallbackLogged = true;
                _logger.LogWarning(ex, "CALLS {Button} press for the cabin chime failed — the synthesized chime plays in its place", button);
            }
            else
            {
                _logger.LogDebug(ex, "CALLS {Button} press failed again — synthesized chime", button);
            }

            await SynthAsync(why, button, fallback: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        _fallbackLogged = false;
        _logger.LogInformation("Cabin chime by ProSim: CALLS {Button} pressed ({Reason})", button, why);
        // The event waits for the sample; the caller does not.
        LastSample = ReportAfterSampleAsync(watch, button, why, atcWaitedMs);
        await Delay(ProsimChimeSettle, cancellationToken).ConfigureAwait(false);
    }

    private async Task SynthAsync(string reason, string? button, bool fallback, CancellationToken cancellationToken)
    {
        _eventLog.Record(EventName, new { source = "synth", button, reason, fallback });
        await _playback.PlayChimeAsync("cabin", cancellationToken, reason).ConfigureAwait(false);
    }

    /// <summary>Waits while ATC transmits, when that rule is on. Returns the time waited, ms.</summary>
    private async Task<int> WaitForAtcAsync(CancellationToken cancellationToken)
    {
        var talking = AtcTalking
            ?? (() => _atcRadio is not null
                && _sayIntentions?.CurrentValue is { Enabled: true, WaitForAtcBeforeSpeaking: true }
                && _atcRadio.Judge().Hold);
        var waited = TimeSpan.Zero;
        while (talking() && waited < AtcTransmittingRule.MaxDefer)
        {
            await Delay(AtcPoll, cancellationToken).ConfigureAwait(false);
            waited += AtcPoll;
        }

        return (int)waited.TotalMilliseconds;
    }

    private async Task ReportAfterSampleAsync(Watch watch, string button, string reason, int atcWaitedMs)
    {
        try
        {
            var (sound, lamp) = await watch.FinishAsync(SampleWindow).ConfigureAwait(false);
            _eventLog.Record(EventName, new
            {
                source = "prosim",
                button,
                reason,
                fallback = false,
                prosimSoundSeen = sound,
                acpCallLampSeen = lamp,
                atcWaitedMs = atcWaitedMs > 0 ? (int?)atcWaitedMs : null,
            });
            if (!sound)
            {
                _logger.LogDebug("No ProSim cabin-call sound state seen in {Seconds} s after the CALLS {Button} press", SampleWindow.TotalSeconds, button);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cabin chime sample failed");
        }
    }

    /// <summary>Starts to watch ProSim's cabin-call sound state and the three ACP CALL lamps
    /// (read-only, subscribed once, the cached value is read — never a round trip).</summary>
    private Watch StartWatch()
    {
        lock (_gate)
        {
            _sounds ??=
            [
                _dataRefs.Subscribe(ProsimDataRefNames.AudioCabinCallFwd),
                _dataRefs.Subscribe(ProsimDataRefNames.AudioCabinCallAft),
            ];
            _lamps ??=
            [
                _dataRefs.Subscribe(ProsimDataRefNames.AspCabCall),
                _dataRefs.Subscribe(ProsimDataRefNames.Asp2CabCall),
                _dataRefs.Subscribe(ProsimDataRefNames.Asp3CabCall),
            ];
        }

        return new Watch(_sounds, _lamps, Delay, SamplePoll);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var subscription in (_sounds ?? []).Concat(_lamps ?? []))
            {
                subscription?.Dispose();
            }

            _sounds = null;
            _lamps = null;
        }
    }

    /// <summary>One press's watch: polls the cached values from before the press until the
    /// window after it has passed.</summary>
    private sealed class Watch
    {
        private readonly IDataRefSubscription<int>[] _sounds;
        private readonly IDataRefSubscription<int>[] _lamps;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly TimeSpan _poll;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private volatile bool _sound;
        private volatile bool _lamp;

        public Watch(IDataRefSubscription<int>[] sounds, IDataRefSubscription<int>[] lamps, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan poll)
        {
            _sounds = sounds;
            _lamps = lamps;
            _delay = delay;
            _poll = poll;
            _loop = Task.Run(LoopAsync);
        }

        private static bool Lit(IDataRefSubscription<int>? subscription)
            => subscription is { RawValue: not null } s && s.Value != 0;

        private void Look()
        {
            _sound |= _sounds.Any(Lit);
            _lamp |= _lamps.Any(Lit);
        }

        private async Task LoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    Look();
                    await Task.Delay(_poll, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // the window ended
            }
        }

        public void Stop()
        {
            _stop.Cancel();
        }

        public async Task<(bool Sound, bool Lamp)> FinishAsync(TimeSpan window)
        {
            try
            {
                await _delay(window, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _stop.Cancel();
            }

            await _loop.ConfigureAwait(false);
            Look();
            _stop.Dispose();
            return (_sound, _lamp);
        }
    }
}
