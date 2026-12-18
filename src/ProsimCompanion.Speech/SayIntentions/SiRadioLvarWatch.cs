namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// Telemetry for the two SayIntentions radio L:vars (2026-12-19, flight 2: the First Officer
/// talked over ATC and the session did not say what <c>L:SIAI_COM1_RECEIVING</c> read at that
/// time). Says when a value changed side (clear ↔ busy) or changed between fresh and stale,
/// and when an "unreadable" episode starts. Pure for tests; it changes no behaviour.
/// </summary>
internal sealed class SiRadioLvarWatch
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (bool Busy, bool Stale)> _last = new(StringComparer.Ordinal);
    private bool _unreadable;

    /// <summary>Feeds one sample; true when it is an edge to record. An L:var starts as
    /// "clear and fresh", so a first sample of 0 is not an edge and a first sample of 1 is.</summary>
    public bool Step(string lvar, double value, bool stale)
    {
        ArgumentNullException.ThrowIfNull(lvar);
        var now = (Busy: value >= 0.5, Stale: stale);
        lock (_lock)
        {
            _last.TryGetValue(lvar, out var before);
            _last[lvar] = now;
            return before != now;
        }
    }

    /// <summary>Feeds the "no trusted reading" state; true exactly once at the start of each
    /// episode (the caller logs one warning for it).</summary>
    public bool UnreadableStep(bool unreadable)
    {
        lock (_lock)
        {
            var due = unreadable && !_unreadable;
            _unreadable = unreadable;
            return due;
        }
    }
}
