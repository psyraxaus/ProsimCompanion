using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>What the radio looked like at one moment, for <see cref="AtcTalkJudge"/>.</summary>
/// <param name="Readable">Both SayIntentions radio L:vars have a fresh value.</param>
/// <param name="BusyNow"><c>COM1_RECEIVING</c> or <c>RADIO_PTT</c> reads 1.</param>
/// <param name="LastBusyUtc">The last moment either read 1; null = never seen busy.</param>
/// <param name="TextAtUtc">When the comms-history poll last saw a new ATC text; null = none.</param>
/// <param name="TextWords">The number of words in that text.</param>
public readonly record struct AtcRadioSample(
    bool Readable,
    bool BusyNow,
    DateTimeOffset? LastBusyUtc,
    DateTimeOffset? TextAtUtc,
    int TextWords);

/// <summary>
/// "Is ATC talking now?" — the one rule the speech queue and the read-back gate share
/// (2026-12-19, flight of 2026-12-18: the First Officer read back a push clearance, and spoke
/// three cockpit lines, while the controller was still transmitting). Sim-native signals only:
/// the two SayIntentions L:vars and SayIntentions' own text (owner rule — never mixer levels).
/// Pure for tests.
/// </summary>
public static class AtcTalkJudge
{
    /// <summary>Quiet time after the last activity before a line may start (the radio-clear
    /// gate's own figure).</summary>
    public static readonly TimeSpan Settle = RadioClearGate.Settle;

    /// <summary>How long after a new ATC text the L:var may still rise. SayIntentions puts
    /// the text in the comms history before the audio starts: on 2026-12-18 three gates that
    /// started less than 0.5 s after a text read a quiet radio and the controller was heard
    /// over the First Officer.</summary>
    public static readonly TimeSpan RiseWindow = TimeSpan.FromSeconds(3);

    /// <summary>A text that arrives while the radio was busy this short a time ago belongs
    /// to audio that already played (the poll runs on the falling edge): no rise is awaited.</summary>
    public static readonly TimeSpan RecentBusy = TimeSpan.FromSeconds(5);

    /// <summary>Speech rate for the estimate when the L:vars cannot be read.</summary>
    public const double WordsPerSecond = 2.5;

    /// <summary>Margin added to the estimate.</summary>
    public static readonly TimeSpan EstimateMargin = TimeSpan.FromMilliseconds(500);

    /// <summary>How long ATC needs to say <paramref name="words"/> words, by the estimate.</summary>
    public static TimeSpan EstimatedDuration(int words)
        => TimeSpan.FromSeconds(Math.Max(0, words) / WordsPerSecond) + EstimateMargin;

    /// <summary>True when a line must wait, with the reason: <c>lvar</c> (a signal reads 1),
    /// <c>settle</c> (it read 1 a moment ago), <c>rise-window</c> (a new text, the audio has
    /// not started yet), <c>text-estimate</c> (no readable signal: the text's own length).
    /// False with <c>clear</c> or <c>unknown</c>.</summary>
    public static (bool Hold, string Basis) Judge(AtcRadioSample sample, DateTimeOffset now)
    {
        if (!sample.Readable)
        {
            // Unknown, not "clear": the gap after the text stands in for the signal.
            return sample.TextAtUtc is { } seen && now < seen + EstimatedDuration(sample.TextWords)
                ? (true, "text-estimate")
                : (false, "unknown");
        }

        if (sample.BusyNow)
        {
            return (true, "lvar");
        }

        if (sample.LastBusyUtc is { } busy && now - busy < Settle)
        {
            return (true, "settle");
        }

        if (sample.TextAtUtc is { } text
            && now - text < RiseWindow
            && !(sample.LastBusyUtc is { } before && before >= text - RecentBusy))
        {
            return (true, "rise-window");
        }

        return (false, "clear");
    }
}

/// <summary>
/// The shared reader of the two SayIntentions radio L:vars and of the last ATC text
/// (2026-12-19). One instance serves the speech queue's "ATC is transmitting" rule and the
/// read-back gate. Subscriptions open on first use, so a session with the option off never
/// registers them. Degrade, not fail: with no sim link every sample reads "not readable".
/// </summary>
public sealed class AtcRadioWatch : IDisposable
{
    private readonly ISimVars? _simVars;
    private readonly ILogger<AtcRadioWatch> _logger;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _lock = new();
    private IDataRefSubscription<double>? _receiving;
    private IDataRefSubscription<double>? _ptt;
    private bool _subscribeFailed;
    private DateTimeOffset? _lastBusyUtc;
    private bool _wasBusy;
    private DateTimeOffset? _textAtUtc;
    private int _textWords;

    public AtcRadioWatch(ILogger<AtcRadioWatch> logger, ISimVars? simVars = null)
        : this(logger, simVars, () => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>Test seam: the clock is injected.</summary>
    internal AtcRadioWatch(ILogger<AtcRadioWatch> logger, ISimVars? simVars, Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clock);
        _logger = logger;
        _simVars = simVars;
        _clock = clock;
    }

    /// <summary>The comms-history poll saw a new ATC text on COM1.</summary>
    public void NoteAtcText(string text, DateTimeOffset seenUtc)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        lock (_lock)
        {
            _textAtUtc = seenUtc;
            _textWords = words;
        }
    }

    /// <summary>When the comms-history poll last saw a new ATC text for this aircraft; null = none.</summary>
    public DateTimeOffset? LastAtcTextUtc
    {
        get
        {
            lock (_lock)
            {
                return _textAtUtc;
            }
        }
    }

    /// <summary>The radio now.</summary>
    public AtcRadioSample Sample()
    {
        var (receiving, ptt) = Subscriptions();
        var now = _clock();
        var readable = !RadioClearGate.Unreadable(receiving) && !RadioClearGate.Unreadable(ptt);
        var busy = readable && (receiving!.Value >= 0.5 || ptt!.Value >= 0.5);
        lock (_lock)
        {
            // Busy now, or busy at the last sample and clear at this one (the fall): both are
            // "the radio was busy up to now" — the settle counts from the fall.
            if (busy || _wasBusy)
            {
                _lastBusyUtc = now;
            }

            _wasBusy = busy;
            return new AtcRadioSample(readable, busy, _lastBusyUtc, _textAtUtc, _textWords);
        }
    }

    /// <summary>True when a line must wait now, and why (<see cref="AtcTalkJudge.Judge"/>).</summary>
    public (bool Hold, string Basis) Judge() => AtcTalkJudge.Judge(Sample(), _clock());

    private void OnChanged(object? sender, EventArgs e)
    {
        // Each push is sampled, so a short transmission between two polls still leaves its
        // "last busy" time.
        try
        {
            _ = Sample();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ATC radio watch: sample failed");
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
            if (_receiving is null && !_subscribeFailed)
            {
                try
                {
                    _receiving = _simVars.Subscribe(SayIntentionsLvarNames.Com1Receiving);
                    _ptt = _simVars.Subscribe(SayIntentionsLvarNames.RadioPtt);
                    _receiving.ValueChanged += OnChanged;
                    _ptt.ValueChanged += OnChanged;
                }
                catch (Exception ex)
                {
                    _subscribeFailed = true;
                    _logger.LogWarning(ex, "ATC radio watch: SIAI L:var subscription failed — the First Officer cannot tell when ATC is talking");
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
            if (_receiving is not null)
            {
                _receiving.ValueChanged -= OnChanged;
                _receiving.Dispose();
            }

            if (_ptt is not null)
            {
                _ptt.ValueChanged -= OnChanged;
                _ptt.Dispose();
            }

            _receiving = null;
            _ptt = null;
        }
    }
}
