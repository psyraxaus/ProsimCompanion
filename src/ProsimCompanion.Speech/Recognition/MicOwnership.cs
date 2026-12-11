using Microsoft.Extensions.Logging;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// <see cref="IMicOwnership"/> over the shared <see cref="IRecognitionWindow"/>. Chosen seam:
/// suppression happens at the router's event handlers (they check <see cref="IsBorrowed"/>
/// before doing anything), NOT by detaching them — so the checklist engine's pending answer
/// survives a borrow untouched, and the window replay on release drops it straight back into
/// its item. Restoration lives in the scope's Dispose and is therefore unconditional; a
/// throwing dialogue still gives the mic back.
/// <para>It is also the gate for the standing window (<see cref="IStandingWindow"/>,
/// 2026-12-12): what the release restores is not the state captured at borrow time but the
/// standing owner's LAST request - the captured state until somebody asks for another one
/// during the borrow.</para>
/// </summary>
public sealed class MicOwnership : IMicOwnership, IStandingWindow
{
    /// <summary>How often the listen deadline is re-checked against the FO's own speech.</summary>
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(250);

    /// <summary>Longest the FO's own speech may hold a listen past its timeout. NowPlaying is
    /// cleared by the arbiter when a line ends; a line that never ends (a cancelled run, a
    /// provider that hangs) must not hold the microphone for the rest of the flight.</summary>
    internal static readonly TimeSpan MaxSpeechFreeze = TimeSpan.FromSeconds(60);

    private int _listening;

    private readonly IRecognitionWindow _window;
    private readonly ILogger<MicOwnership> _logger;
    private readonly Core.State.SpeechStatusStore? _speech;
    private readonly object _gate = new();

    private BorrowScope? _active;

    // The standing window while a borrow is active: seeded from the window at the borrow,
    // then moved by OpenStandingWindow / CloseStandingWindow. Guarded by _gate.
    private bool _standingOpen;
    private IReadOnlyList<string> _standingGrammar = [];
    private volatile IReadOnlyList<string>? _listenGrammar;

    /// <param name="expectedReplies">Where the self-echo guard reads what the pilot is expected
    /// to say (issue #172): while <see cref="ListenAsync"/> runs, its grammar is the expected
    /// reply — the minima confirm's "confirm, two seven niner feet" (EGLL 2026-10-31) echoes the
    /// FO's own read-back by design. Null (tests) registers nothing.</param>
    /// <param name="speech">The arbiter's status (what is playing now): the listen window does
    /// not count time while the FO is talking (issue #201 — a radio read-back and a cabin
    /// question ate the minima confirm's fifteen seconds). Null (tests) counts wall time.</param>
    /// <summary>The clock the listening window counts with — replaceable by tests (review
    /// 2026-11-05: the #201 rule was tested against the wall clock with a 900 ms sleep).</summary>
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>The slice wait — replaceable by tests alongside <see cref="Now"/>.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public MicOwnership(IRecognitionWindow window, ILogger<MicOwnership> logger, ExpectedReplyStore? expectedReplies = null, Core.State.SpeechStatusStore? speech = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(logger);

        _window = window;
        _logger = logger;
        _speech = speech;
        expectedReplies?.RegisterListenSource(() => _listenGrammar ?? []);
    }

    public event Action? Released;

    public bool IsBorrowed
    {
        get
        {
            lock (_gate)
            {
                return _active is not null;
            }
        }
    }

    /// <inheritdoc />
    public bool IsListening => Volatile.Read(ref _listening) == 1;

    public IDisposable Borrow(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        lock (_gate)
        {
            if (_active is not null)
            {
                throw new InvalidOperationException(
                    $"Microphone is already borrowed by '{_active.Owner}' — dialogue runners must serialize.");
            }

            var scope = new BorrowScope(this, owner);
            _standingOpen = _window.WindowOpen;
            _standingGrammar = _window.CurrentGrammar;
            _active = scope;
            _logger.LogDebug("Mic borrowed by {Owner}", owner);
            return scope;
        }
    }

    public async Task<string?> ListenAsync(
        IReadOnlyList<string> grammar, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grammar);

        var heard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAccepted(object? sender, RecognizedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(e.Text))
            {
                heard.TrySetResult(e.Text.Trim());
            }
        }

        _window.Accepted += OnAccepted;
        _listenGrammar = grammar;
        try
        {
            _window.OpenListeningWindow(grammar);
            Volatile.Write(ref _listening, 1);
            // The deadline moves on while the FO is speaking: the pilot cannot answer over
            // the FO's own voice, so that time is not the pilot's — up to a hard cap.
            var remaining = timeout;
            var last = Now();
            var hardDeadline = last + timeout + MaxSpeechFreeze;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wait = remaining < Slice ? remaining : Slice;
                if (wait <= TimeSpan.Zero)
                {
                    return null; // timeout — the dialogue speaks its fallback line
                }

                if (Now() >= hardDeadline)
                {
                    _logger.LogWarning("Listening window closed by the hard cap — the FO's speech status never cleared ({Timeout} s timeout + {Cap} s)", (int)timeout.TotalSeconds, (int)MaxSpeechFreeze.TotalSeconds);
                    return null;
                }

                var done = await Task.WhenAny(heard.Task, Delay(wait, cancellationToken)).ConfigureAwait(false);
                if (done == heard.Task)
                {
                    return await heard.Task.ConfigureAwait(false);
                }

                var now = Now();
                if (_speech?.Snapshot().NowPlaying is null)
                {
                    remaining -= now - last;
                }

                last = now;
            }
        }
        finally
        {
            Volatile.Write(ref _listening, 0);
            _listenGrammar = null;
            _window.Accepted -= OnAccepted;
            _window.CloseListeningWindow();
        }
    }

    /// <inheritdoc />
    public void OpenStandingWindow(IReadOnlyList<string> grammar)
    {
        ArgumentNullException.ThrowIfNull(grammar);
        lock (_gate)
        {
            _standingOpen = true;
            _standingGrammar = grammar;
            if (_active is not null)
            {
                _logger.LogDebug(
                    "Standing window ({PhraseCount} phrases) remembered - the mic is borrowed by {Owner}", grammar.Count, _active.Owner);
                return;
            }

            // Under the gate, so a borrow cannot capture the window half-way through.
            _window.OpenListeningWindow(grammar);
        }
    }

    /// <inheritdoc />
    public void CloseStandingWindow()
    {
        lock (_gate)
        {
            _standingOpen = false;
            if (_active is not null)
            {
                return;
            }

            _window.CloseListeningWindow();
        }
    }

    /// <summary>The window of the listen in progress, opened again (the watchdog's repair when
    /// something closed it underneath a dialogue). False when no listen is running.</summary>
    public bool ReassertListenWindow()
    {
        if (!IsListening || _listenGrammar is not { } grammar)
        {
            return false;
        }

        _window.OpenListeningWindow(grammar);
        return true;
    }

    /// <summary>The pilot's "Reset voice": drops a borrow that never came back and puts the
    /// standing window in place. The dropped dialogue's own Dispose is then a stale no-op.
    /// Returns the owner that was dropped; null when the mic was free.</summary>
    public string? ResetBorrow()
    {
        BorrowScope? dropped;
        lock (_gate)
        {
            dropped = _active;
            _active = null;
            if (dropped is null)
            {
                return null;
            }

            ApplyStandingLocked(dropped.Owner);
        }

        _logger.LogWarning("Mic borrow by {Owner} dropped by a voice reset", dropped.Owner);
        return dropped.Owner;
    }

    // Caller holds _gate and has cleared _active. Never throws - a failed restore must not
    // undo the release itself.
    private void ApplyStandingLocked(string owner)
    {
        try
        {
            if (_standingOpen)
            {
                _window.OpenListeningWindow(_standingGrammar);
            }
            else
            {
                _window.CloseListeningWindow();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restoring the listening window after {Owner}'s borrow failed", owner);
        }
    }

    private void Release(BorrowScope scope)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, scope))
            {
                return; // stale double-dispose — the mic already moved on
            }

            _active = null;

            // The standing owner's window AFTER routing is re-enabled, so its recognitions
            // route normally again: the state captured at the borrow, or the last request made
            // during it (2026-12-12 - a checklist item that opened its window behind a question).
            ApplyStandingLocked(scope.Owner);
        }

        // AFTER the replay, so a subscriber re-asserting its current window (idle grammar)
        // wins over the possibly-stale captured state. Never allowed to undo the release.
        try
        {
            Released?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A mic-release subscriber threw after {Owner}'s borrow", scope.Owner);
        }

        _logger.LogDebug("Mic returned by {Owner}", scope.Owner);
    }

    private sealed class BorrowScope : IDisposable
    {
        private readonly MicOwnership _parent;
        private int _disposed;

        public BorrowScope(MicOwnership parent, string owner)
        {
            _parent = parent;
            Owner = owner;
        }

        public string Owner { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _parent.Release(this);
            }
        }
    }
}
