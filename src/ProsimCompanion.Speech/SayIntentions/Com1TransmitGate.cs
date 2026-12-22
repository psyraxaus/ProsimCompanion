using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// The one lock for a transmission on COM1 (rc.21, DO; architecture review 2026-12-20). Two
/// services transmit to SayIntentions: <see cref="SayIntentionsService"/> (the requests of the
/// pilot and of the automation) and <see cref="FoRadiosService"/> (the read-backs and the
/// check-ins). Each one made its transmission (wait for a quiet frequency, the First Officer's
/// voice, then sayAs) with no knowledge of the other, so a request could start in the middle of
/// a read-back: two voices of the same First Officer, and two sayAs texts that SayIntentions got
/// in an order that was not the spoken order. One instance, registered as a singleton, is given
/// to the two services; the one that comes second waits.
/// <para>
/// Hold it for one transmission only (the review of 2026-11-05: a lock held through the waits of
/// a hand-off made each later read-back wait for up to ~64 s). It does not permit a second entry
/// from the same caller: dispose the lease before you enter again.
/// </para>
/// <para>
/// Safety net: a wait is never longer than <see cref="MaxWait"/>. After that the holder is
/// taken as stuck: one WARN line names it, the caller that waited takes the gate and transmits
/// (a read-back that is late is better than an ATC call with no answer - the rule of the
/// radio-clear gate too). The lease of the stuck holder is void from then on: when it is
/// disposed later, it releases nothing.
/// </para>
/// </summary>
public sealed class Com1TransmitGate : IDisposable
{
    /// <summary>A wait shorter than this is not written to the log.</summary>
    internal static readonly TimeSpan LoggedWait = TimeSpan.FromMilliseconds(250);

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _sync = new();
    private readonly ILogger? _logger;
    private long _generation;
    private string _holder = "";

    public Com1TransmitGate(ILogger<Com1TransmitGate>? logger = null) => _logger = logger;

    /// <summary>The longest wait for the gate. A transmission ends by itself well before it
    /// (radio-clear wait 20 s, a spoken line 30 s, each HTTP call 10 s), so a longer wait is a
    /// holder that will not come back.</summary>
    internal TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The wait for the gate with its time limit: true = entered, false = the time
    /// ran out. The app waits on the real clock. A test gives its own, so that "the time ran
    /// out" is a signal of the test and not real time (rc.22, EG: a test with 300 ms and
    /// 150 ms of real time failed 1 time in about 25 runs of the whole project).</summary>
    internal Func<SemaphoreSlim, TimeSpan, CancellationToken, Task<bool>> TimedWait { get; init; }
        = static (one, longest, cancellationToken) => one.WaitAsync(longest, cancellationToken);

    /// <summary>What holds the gate now ("" = free). For the log line and the tests.</summary>
    internal string Holder
    {
        get
        {
            lock (_sync)
            {
                return _holder;
            }
        }
    }

    /// <summary>Waits for the gate, at most <see cref="MaxWait"/>, and gives the lease of one
    /// transmission: dispose it when the transmission ends. <paramref name="owner"/> is a fixed
    /// word of the code for the log ("request", "read-back"), never a text of the pilot or of
    /// ATC.</summary>
    public async Task<Lease> EnterAsync(string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        var before = Holder;
        var watch = Stopwatch.StartNew();
        bool entered;
        long generation;
        string stuck;
        while (true)
        {
            long seen;
            lock (_sync)
            {
                seen = _generation;
            }

            entered = await TimedWait(_one, MaxWait, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                // Not entered, and the holder changed while this caller waited (another one
                // that waited took the gate from the stuck holder): that one is not stuck,
                // wait for it.
                if (!entered && _generation != seen)
                {
                    continue;
                }

                // Not entered, the same holder for the whole wait: the semaphore stays taken
                // and this caller is its owner from now on. The new generation makes the
                // lease of the stuck holder void.
                stuck = _holder;
                generation = ++_generation;
                _holder = owner;
                break;
            }
        }

        if (!entered)
        {
            _logger?.LogWarning(
                "COM1 transmit: '{Owner}' waited {WaitMs} ms, '{Stuck}' did not end - the gate is taken from it and '{Owner}' transmits",
                owner, (int)watch.Elapsed.TotalMilliseconds, stuck, owner);
        }
        else if (watch.Elapsed >= LoggedWait)
        {
            _logger?.LogInformation("COM1 transmit: '{Owner}' waited {WaitMs} ms for '{Before}' to end",
                owner, (int)watch.Elapsed.TotalMilliseconds, before);
        }

        return new Lease(this, generation);
    }

    /// <summary>Runs one transmission with the gate held; the gate is released when
    /// <paramref name="transmission"/> ends, also when it throws.</summary>
    public async Task RunAsync(string owner, Func<Task> transmission, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transmission);
        using var lease = await EnterAsync(owner, cancellationToken).ConfigureAwait(false);
        await transmission().ConfigureAwait(false);
    }

    public void Dispose() => _one.Dispose();

    private void Release(long generation)
    {
        lock (_sync)
        {
            if (generation != _generation)
            {
                return; // void: a later caller took the gate from this lease (MaxWait)
            }

            _generation++; // a second Dispose of the same lease releases nothing
            _holder = "";
            try
            {
                _one.Release();
            }
            catch (ObjectDisposedException)
            {
                // The app stops: the container removed the gate before a transmission ended.
            }
        }
    }

    /// <summary>The hold of one transmission. Dispose gives the gate back; a second Dispose,
    /// and the Dispose of a lease that lost the gate to <see cref="MaxWait"/>, do nothing.</summary>
    public sealed class Lease : IDisposable
    {
        private readonly Com1TransmitGate _gate;
        private readonly long _generation;

        internal Lease(Com1TransmitGate gate, long generation)
        {
            _gate = gate;
            _generation = generation;
        }

        public void Dispose() => _gate.Release(_generation);
    }
}
