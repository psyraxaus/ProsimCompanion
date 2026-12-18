using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// Waits for a quiet COM1 before the FO transmits to SayIntentions (Prosim2FO's radio-clear
/// gate, here over <see cref="ISimVars"/> instead of MobiFlight client data — 2026-10-08).
/// "Clear" = <c>L:SIAI_COM1_RECEIVING</c> and <c>L:SIAI_RADIO_PTT</c> both 0, held for a
/// short settle so the tail of ATC's sentence is not stepped on. Bounded: after
/// <see cref="MaxWait"/> the transmission goes anyway (a busy frequency must not swallow a
/// request; 20 s since 2026-11-01 — the 8 s cap stepped on two long approach clearances,
/// SayIntentions' COM1_RECEIVING is "1 while the COM1 radio is playing audio" and is trusted).
/// Without a sim connection (null <c>ISimVars</c>, or MSFS down) the gate is the
/// predecessor's fixed 400 ms settle. Subscriptions are opened on first use, so a session
/// with SayIntentions off never registers them.
/// </summary>
public sealed class RadioClearGate : IDisposable
{
    /// <summary>The no-SimVars fallback — the predecessor's own figure.</summary>
    public static readonly TimeSpan FallbackSettle = TimeSpan.FromMilliseconds(400);

    /// <summary>Quiet time required after the last activity before the FO keys up.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(400);

    /// <summary>Longest the FO waits for a clear frequency before transmitting anyway.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    private readonly ISimVars? _simVars;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Func<DateTimeOffset?>? _lastAtcText;
    private readonly AtcRadioWatch? _watch;
    private IDataRefSubscription<double>? _receiving;
    private IDataRefSubscription<double>? _ptt;

    /// <param name="lastAtcText">When SayIntentions' last ATC text was seen (the comms-history
    /// poll), for the telemetry of a transmission (2026-12-19); null = not known here.</param>
    /// <param name="watch">The shared radio reader, for a read-back that waits for ATC's audio
    /// to start (<c>sayIntentions.waitForAtcBeforeSpeaking</c>); null = that wait never runs.</param>
    public RadioClearGate(ISimVars? simVars, ILogger logger, Func<DateTimeOffset?>? lastAtcText = null, AtcRadioWatch? watch = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _simVars = simVars;
        _logger = logger;
        _lastAtcText = lastAtcText;
        _watch = watch;
    }

    /// <summary>True when the gate has no reading it can trust: no sim link, a subscription
    /// that failed, an L:var that never arrived, or a value from before MSFS dropped. In that
    /// state <see cref="IsBusy"/> answers false, so the gate holds nothing (2026-12-19: that
    /// was silent; the transmission events now say it).</summary>
    public bool IsUnreadable
    {
        get
        {
            var (receiving, ptt) = Subscriptions();
            return Unreadable(receiving) || Unreadable(ptt);
        }
    }

    internal static bool Unreadable(IDataRefSubscription<double>? subscription)
        => subscription is null || subscription.IsStale || subscription.LastUpdatedUtc is null;

    /// <summary>True while someone is on COM1 (or our own PTT is keyed) according to the
    /// L:vars; false when clear or unreadable. Exposed for the status line and tests.</summary>
    public bool IsBusy
    {
        get
        {
            var (receiving, ptt) = Subscriptions();
            if (receiving is null || ptt is null)
            {
                return false;
            }

            // A stale value (MSFS dropped) must never hold a transmission.
            if (receiving.IsStale || ptt.IsStale)
            {
                return false;
            }

            return receiving.Value >= 0.5 || ptt.Value >= 0.5;
        }
    }

    /// <summary>Returns how long the gate held, whether it timed out (transmitted into a
    /// still-busy frequency) and what it read on the way — for the
    /// <c>sayintentions.request</c>, <c>readback</c> and <c>checkin</c> events.</summary>
    public Task<RadioGateResult> WaitForClearAsync(CancellationToken cancellationToken = default)
        => WaitForClearAsync(answersAtcText: false, cancellationToken);

    /// <summary>As <see cref="WaitForClearAsync(CancellationToken)"/>, for a line that answers an ATC text.</summary>
    /// <param name="answersAtcText">True for a read-back with the option
    /// <c>sayIntentions.waitForAtcBeforeSpeaking</c> on: SayIntentions puts ATC's text in the
    /// comms history before the audio starts, so the gate first waits (3 s at most after the
    /// text) for the L:var to rise, or — with no readable L:var — for the time the text takes
    /// to say. The 20 s cap covers both waits.</param>
    public async Task<RadioGateResult> WaitForClearAsync(bool answersAtcText, CancellationToken cancellationToken)
    {
        var msSinceAtcText = MsSince(_lastAtcText);
        var started = DateTimeOffset.UtcNow;
        string? preWait = null;
        if (answersAtcText && _watch is not null)
        {
            while (DateTimeOffset.UtcNow - started < MaxWait)
            {
                var (hold, basis) = _watch.Judge();
                if (!hold || basis is "lvar" or "settle")
                {
                    break; // clear, or ATC is talking: the loop below takes it from here
                }

                preWait = basis;
                await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
            }
        }

        if (_simVars is null)
        {
            await Task.Delay(FallbackSettle, cancellationToken).ConfigureAwait(false);
            var waited = preWait is null ? FallbackSettle : DateTimeOffset.UtcNow - started;
            return new RadioGateResult(waited, false, ReceivingAtStart: false, Unreadable: true, WaitedForEdge: false, msSinceAtcText) { PreWait = preWait };
        }

        var (receiving, _) = Subscriptions();
        var unreadable = IsUnreadable;
        var receivingAtStart = !unreadable && receiving is not null && receiving.Value >= 0.5;
        var sawBusy = IsBusy;
        var quietSince = sawBusy ? (DateTimeOffset?)null : DateTimeOffset.UtcNow;
        while (true)
        {
            var now = DateTimeOffset.UtcNow;
            if (quietSince is not null && now - quietSince.Value >= Settle)
            {
                // "Waited for the edge": the frequency was busy and the gate held until it cleared.
                return new RadioGateResult(now - started, false, receivingAtStart, unreadable, sawBusy, msSinceAtcText) { PreWait = preWait };
            }

            if (now - started >= MaxWait)
            {
                _logger.LogWarning("Radio-clear gate: COM1 still busy after {Seconds:0.0} s — transmitting anyway (stepping on ATC; a longer sentence than the cap allows for)", MaxWait.TotalSeconds);
                return new RadioGateResult(now - started, true, receivingAtStart, unreadable, WaitedForEdge: false, msSinceAtcText) { PreWait = preWait };
            }

            await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
            if (IsBusy)
            {
                sawBusy = true;
                quietSince = null;
            }
            else
            {
                quietSince ??= DateTimeOffset.UtcNow;
            }
        }
    }

    internal static int? MsSince(Func<DateTimeOffset?>? source)
    {
        try
        {
            return source?.Invoke() is { } at ? (int)Math.Max(0, (DateTimeOffset.UtcNow - at).TotalMilliseconds) : null;
        }
        catch
        {
            return null; // Telemetry never stops a transmission.
        }
    }

    private (IDataRefSubscription<double>? Receiving, IDataRefSubscription<double>? Ptt) Subscriptions()
    {
        if (_simVars is null)
        {
            return (null, null);
        }

        lock (_lock)
        {
            if (_receiving is null)
            {
                try
                {
                    _receiving = _simVars.Subscribe(SayIntentionsLvarNames.Com1Receiving);
                    _ptt = _simVars.Subscribe(SayIntentionsLvarNames.RadioPtt);
                }
                catch (Exception ex)
                {
                    // Degrade, not fail: no gate, the fixed settle still applies upstream.
                    _logger.LogWarning(ex, "Radio-clear gate: SIAI L:var subscription failed — transmitting without the gate");
                    _receiving?.Dispose();
                    _receiving = null;
                    _ptt = null;
                }
            }

            return (_receiving, _ptt);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _receiving?.Dispose();
            _ptt?.Dispose();
            _receiving = null;
            _ptt = null;
        }
    }
}

/// <summary>What one pass of the radio-clear gate saw (telemetry, 2026-12-19).</summary>
/// <param name="Waited">How long the gate held the transmission.</param>
/// <param name="TimedOut">True: the frequency was still busy at the cap and the FO transmitted anyway.</param>
/// <param name="ReceivingAtStart"><c>L:SIAI_COM1_RECEIVING</c> read 1 when the gate started.</param>
/// <param name="Unreadable">The gate had no trusted reading at its start (no sim link, a value
/// that never arrived, or a stale one) and so held nothing.</param>
/// <param name="WaitedForEdge">The frequency was busy during the gate and the gate held until
/// it went clear.</param>
/// <param name="MsSinceAtcText">Milliseconds since SayIntentions' last ATC text at the gate's
/// start; null when not known.</param>
public sealed record RadioGateResult(
    TimeSpan Waited,
    bool TimedOut,
    bool ReceivingAtStart,
    bool Unreadable,
    bool WaitedForEdge,
    int? MsSinceAtcText)
{
    /// <summary>What the gate waited for before its normal wait, for a read-back with
    /// <c>sayIntentions.waitForAtcBeforeSpeaking</c> on: <c>rise-window</c> (ATC's audio had
    /// not started yet) or <c>text-estimate</c> (no readable L:var); null = no such wait.</summary>
    public string? PreWait { get; init; }

    /// <summary>The two values the gate returned before 2026-12-19.</summary>
    public void Deconstruct(out TimeSpan waited, out bool timedOut)
    {
        waited = Waited;
        timedOut = TimedOut;
    }
}
