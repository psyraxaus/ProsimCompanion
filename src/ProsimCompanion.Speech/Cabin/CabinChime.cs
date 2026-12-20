using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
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
/// refused) the synthesized chime plays in the same call, with one warning per episode.
/// rc.20, CI: "ProSim is not connected" is an expected state (the app starts before ProSim,
/// ProSim is off), so it is seen before the press and gets one INFO line with no stack
/// trace; a press that fails with ProSim connected keeps the warning.</para>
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
    public const string FallbackNotConnected = "prosim-not-connected";
    public const string FallbackPressFailed = "press-failed";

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
    private readonly SayIntentions.AtcAudibleGate? _atcAudible;
    private readonly IOptionsMonitor<SayIntentionsOptions>? _sayIntentions;
    private readonly object _gate = new();
    private IDataRefSubscription<int>[]? _sounds;
    private IDataRefSubscription<int>[]? _lamps;
    private IDataRefSubscription<int>? _switchFwd;
    private IDataRefSubscription<int>? _switchAft;
    private readonly ConnectionStatusStore? _connections;
    private bool _fallbackLogged;
    private bool _notConnectedLogged;

    public CabinChime(
        IOptionsMonitor<CabinOptions> options,
        ISpeechPlayback playback,
        IProsimDataRefs dataRefs,
        JsonlEventLog eventLog,
        ILogger<CabinChime> logger,
        SayIntentions.AtcRadioWatch? atcRadio = null,
        IOptionsMonitor<SayIntentionsOptions>? sayIntentions = null,
        ConnectionStatusStore? connections = null,
        SayIntentions.AtcAudibleGate? atcAudible = null)
    {
        _atcAudible = atcAudible;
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
        _connections = connections;
    }

    /// <summary>True when ProSim is connected, or when this chime was built with no
    /// connection store (then the press itself gives the answer).</summary>
    public bool ProsimConnected
        => _connections is null
            || _connections.Snapshot().Any(pair => pair.Key == Subsystems.Prosim && pair.Value == ConnectionState.Connected);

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
        if (!ProsimConnected)
        {
            if (!_notConnectedLogged)
            {
                _notConnectedLogged = true;
                _logger.LogInformation("ProSim is not connected — the synthesized cabin chime plays in place of ProSim's ({Reason})", why);
            }

            await SynthAsync(why, button, fallback: true, cancellationToken, FallbackNotConnected).ConfigureAwait(false);
            return;
        }

        _notConnectedLogged = false;
        var atcWaitedMs = waitForAtc ? await WaitForAtcAsync(cancellationToken).ConfigureAwait(false) : 0;
        var watch = StartWatch(button);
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

            await SynthAsync(why, button, fallback: true, cancellationToken, FallbackPressFailed).ConfigureAwait(false);
            return;
        }

        _fallbackLogged = false;
        _logger.LogInformation("Cabin chime by ProSim: CALLS {Button} pressed ({Reason})", button, why);
        // The event waits for the sample; the caller does not.
        LastSample = ReportAfterSampleAsync(watch, button, why, atcWaitedMs);
        await Delay(ProsimChimeSettle, cancellationToken).ConfigureAwait(false);
    }

    private async Task SynthAsync(string reason, string? button, bool fallback, CancellationToken cancellationToken, string? fallbackReason = null)
    {
        _eventLog.Record(EventName, new { source = "synth", button, reason, fallback, fallbackReason });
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
        // Not while the pilot cannot hear ATC (rc.21, DB): asked only while ATC talks.
        while (talking() && _atcAudible?.Read().Audible != false && waited < AtcTransmittingRule.MaxDefer)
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
            var updated = watch.Updated;
            _eventLog.Record(EventName, new
            {
                source = "prosim",
                button,
                reason,
                fallback = false,
                prosimSoundSeen = sound,
                acpCallLampSeen = lamp,
                // rc.20, CH: did ProSim take the press (the switch read back as pushed), and
                // which of the watched datarefs sent an update in the window at all.
                callsSwitchSeen = watch.SwitchSeen,
                updatedRefs = updated,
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
    private Watch StartWatch(string button)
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

            _switchFwd ??= _dataRefs.Subscribe(new DataRef<int>(ProsimDataRefNames.OhCallsFwd, DataRefTier.Frequent, 0));
            _switchAft ??= _dataRefs.Subscribe(new DataRef<int>(ProsimDataRefNames.OhCallsAft, DataRefTier.Frequent, 0));
        }

        return new Watch(_sounds, _lamps, button == ButtonAft ? _switchAft : _switchFwd, Delay, SamplePoll);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var subscription in (_sounds ?? []).Concat(_lamps ?? []))
            {
                subscription?.Dispose();
            }

            _switchFwd?.Dispose();
            _switchAft?.Dispose();
            _switchFwd = null;
            _switchAft = null;

            _sounds = null;
            _lamps = null;
        }
    }

    /// <summary>One press's watch: from before the press until the window after it has passed.
    /// <para>rc.20, CH (ESSA 2026-12-18: four presses, the owner heard ProSim's chime each
    /// time, and all four samples read "no sound state, no lamp"). The first watch read the
    /// cached values every 50 ms only: a value that goes to 1 and back between two reads was
    /// never seen. Now every push is looked at as it comes (<c>ValueChanged</c>), the switch
    /// itself is watched (it reads 1 while ProSim holds the press), and the names of the
    /// datarefs that sent any update in the window are kept. Not confirmed live: ProSim was
    /// off when this was written. The ACP CAB CALL lamps are for the cabin calling the flight
    /// deck; a call from the flight deck may never light them.</para></summary>
    private sealed class Watch
    {
        private readonly IDataRefSubscription<int>[] _sounds;
        private readonly IDataRefSubscription<int>[] _lamps;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly TimeSpan _poll;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly IDataRefSubscription<int>? _switch;
        private readonly List<IDataRefSubscription<int>> _all;
        private readonly Dictionary<string, DateTimeOffset?> _stampAtStart;
        private readonly Dictionary<string, HashSet<DateTimeOffset>> _stamps = new(StringComparer.Ordinal);
        private volatile bool _sound;
        private volatile bool _lamp;
        private volatile bool _switchSeen;

        public Watch(
            IDataRefSubscription<int>[] sounds, IDataRefSubscription<int>[] lamps, IDataRefSubscription<int>? callsSwitch,
            Func<TimeSpan, CancellationToken, Task> delay, TimeSpan poll)
        {
            _sounds = sounds;
            _lamps = lamps;
            _switch = callsSwitch;
            _delay = delay;
            _poll = poll;
            _all = [.. sounds.Concat(lamps).Append(callsSwitch!).Where(s => s is { Name.Length: > 0 })];

            // A dataref with no value yet gets its first value right after the subscribe: that
            // one push is not an answer to the press, so such a name needs two pushes.
            _stampAtStart = _all.GroupBy(s => s.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().LastUpdatedUtc, StringComparer.Ordinal);
            foreach (var subscription in _all)
            {
                subscription.ValueChanged += OnPush;
            }

            _loop = Task.Run(LoopAsync);
        }

        /// <summary>The switch read 1 (pushed) in the window: ProSim took the press.</summary>
        public bool SwitchSeen => _switchSeen;

        /// <summary>The watched datarefs that sent an update in the window, by name.</summary>
        public IReadOnlyList<string> Updated
        {
            get
            {
                lock (_stamps)
                {
                    return [.. _stamps
                        .Where(pair => pair.Value.Count > (_stampAtStart.GetValueOrDefault(pair.Key) is null ? 1 : 0))
                        .Select(pair => pair.Key)
                        .Order(StringComparer.Ordinal)];
                }
            }
        }

        private void OnPush(object? sender, EventArgs e) => Look();

        private void NoteUpdates()
        {
            foreach (var subscription in _all)
            {
                if (subscription.LastUpdatedUtc is not { } now || now == _stampAtStart.GetValueOrDefault(subscription.Name))
                {
                    continue;
                }

                lock (_stamps)
                {
                    if (!_stamps.TryGetValue(subscription.Name, out var seen))
                    {
                        _stamps[subscription.Name] = seen = [];
                    }

                    if (seen.Count < 8)
                    {
                        seen.Add(now);
                    }
                }
            }
        }

        private static bool Lit(IDataRefSubscription<int>? subscription)
            => subscription is { RawValue: not null } s && s.Value != 0;

        private void Look()
        {
            _sound |= _sounds.Any(Lit);
            _lamp |= _lamps.Any(Lit);
            _switchSeen |= Lit(_switch);
            NoteUpdates();
        }

        private void Unhook()
        {
            foreach (var subscription in _all)
            {
                subscription.ValueChanged -= OnPush;
            }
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
            Unhook();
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
            Unhook();
            _stop.Dispose();
            return (_sound, _lamp);
        }
    }
}
