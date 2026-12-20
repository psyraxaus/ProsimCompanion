using ProsimCompanion.Core.EventLog;

namespace ProsimCompanion.Core.State;

/// <summary>One departure service that GSX has shown as requested ("on its way") for longer
/// than the configured time (rc.20, CD).</summary>
/// <param name="ServiceId">The GSX service id ("Catering").</param>
/// <param name="Minutes">Whole minutes in the requested state when the notice was made.</param>
/// <param name="RequestedSinceUtc">When GSX took the request — one notice per request.</param>
public sealed record GsxStuckServiceView(string ServiceId, int Minutes, DateTimeOffset RequestedSinceUtc);

/// <summary>
/// The rules of the "stuck on its way" notice and of the pilot's skip (rc.20, CD; ESSA
/// 2026-12-18: catering stayed requested for 19 minutes and refuelling for 11, the vehicles
/// never came, and nothing told the pilot). Pure.
/// </summary>
public static class GsxStuckServiceRule
{
    /// <summary>Whole minutes the service has been requested, when that is at least
    /// <paramref name="thresholdMinutes"/>; else null.</summary>
    public static int? StuckMinutes(DateTimeOffset? requestedSinceUtc, DateTimeOffset now, int thresholdMinutes)
    {
        if (requestedSinceUtc is not { } since || thresholdMinutes < 1)
        {
            return null;
        }

        var minutes = (int)Math.Floor((now - since).TotalMinutes);
        return minutes >= thresholdMinutes ? minutes : null;
    }

    /// <summary>The board text of a stuck service. Probed by <c>gsx-service-stuck-rc20</c> —
    /// keep the start of the wording.</summary>
    public static string BoardDetail(int minutes)
        => $"on its way for {minutes} minutes — GSX may be stuck (Skip lets the next services continue)";

    /// <summary>The notices of <paramref name="current"/> that <paramref name="previous"/> does
    /// not hold: a service is announced once per request, not once per minute.</summary>
    public static IReadOnlyList<GsxStuckServiceView> NewNotices(
        IReadOnlyList<GsxStuckServiceView> previous, IReadOnlyList<GsxStuckServiceView> current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        return [.. current.Where(now => !previous.Any(before => Same(before, now)))];
    }

    /// <summary>True when the two lists name the same requests (the minutes may differ).</summary>
    public static bool SameRequests(IReadOnlyList<GsxStuckServiceView> a, IReadOnlyList<GsxStuckServiceView> b)
        => a.Count == b.Count && a.All(one => b.Any(other => Same(one, other)));

    private static bool Same(GsxStuckServiceView a, GsxStuckServiceView b)
        => a.RequestedSinceUtc == b.RequestedSinceUtc
            && string.Equals(a.ServiceId, b.ServiceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>How the board detail of a step the pilot aborted in GSX starts (the departure
    /// sequencer's hold reason, rc.20 CC).</summary>
    public const string AbortedDetailStart = "aborted in GSX";

    /// <summary>True when the board offers "Skip" on this row: a service that is stuck on its
    /// way, one the pilot aborted in GSX, or a boarding GSX shows complete with nobody on
    /// board (rc.21, DH). Other rows have "Call next service now".</summary>
    public static bool OffersSkip(GsxServiceBoardRow row, IReadOnlyList<GsxStuckServiceView> stuck)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(stuck);
        return CanSkip(row.Stage)
            && (stuck.Any(s => string.Equals(s.ServiceId, row.ServiceId, StringComparison.OrdinalIgnoreCase))
                || (row.Stage == GsxServiceStage.Held
                    && (row.Detail?.StartsWith(AbortedDetailStart, StringComparison.Ordinal) == true
                        || row.Detail?.StartsWith(BoardingPaxRule.DetailStart, StringComparison.Ordinal) == true)));
    }

    /// <summary>A step the pilot may skip: not running and not finished. An active service is
    /// really being done; its end is waited for.</summary>
    public static bool CanSkip(GsxServiceStage stage)
        => stage is GsxServiceStage.Waiting or GsxServiceStage.Held or GsxServiceStage.Called or GsxServiceStage.Requested;
}

/// <summary>
/// The departure services the pilot skipped for this departure (rc.20, CD). A skip is the
/// app's own note: the sequencer counts the step as settled so the next services can
/// continue. GSX is not touched — a request that stands in GSX still stands, and when its
/// vehicles do arrive (the service goes Active) the skip is lifted. Cleared on the
/// flight-cycle reset. Thread-safe.
/// </summary>
public sealed class GsxServiceSkipStore : IDisposable
{
    private readonly object _gate = new();
    private readonly HashSet<string> _skipped = new(StringComparer.OrdinalIgnoreCase);
    private readonly GroundOpsSignals _signals;

    public GsxServiceSkipStore(GroundOpsSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals;
        _signals.FlightCycleReset += OnFlightCycleReset;
    }

    /// <summary>Raised after the set changed (the caller's thread).</summary>
    public event Action? Changed;

    public bool IsSkipped(string serviceId)
    {
        lock (_gate)
        {
            return _skipped.Contains(serviceId);
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
        {
            return [.. _skipped];
        }
    }

    /// <summary>True when the service was not skipped before.</summary>
    public bool Skip(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        bool added;
        lock (_gate)
        {
            added = _skipped.Add(serviceId);
        }

        if (added)
        {
            Changed?.Invoke();
        }

        return added;
    }

    /// <summary>True when a skip was lifted.</summary>
    public bool Unskip(string serviceId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _skipped.Remove(serviceId);
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    public void Dispose() => _signals.FlightCycleReset -= OnFlightCycleReset;

    private void OnFlightCycleReset(FlightCycleResetKind _)
    {
        bool any;
        lock (_gate)
        {
            any = _skipped.Count > 0;
            _skipped.Clear();
        }

        if (any)
        {
            Changed?.Invoke();
        }
    }
}

/// <summary>Why a skip was or was not made.</summary>
public enum GsxServiceSkipStatus
{
    Skipped,
    AlreadySkipped,
    NotOnTheBoard,
    NotSkippable,
}

/// <summary>The outcome of one skip, with the text for the caller.</summary>
public sealed record GsxServiceSkipOutcome(GsxServiceSkipStatus Status, string ServiceId, string Message);

/// <summary>
/// "Skip &lt;service&gt;" (rc.20, CD): the one entry for the web button and the
/// <c>gsx.skipService</c> command. It checks the departure board, notes the skip and writes
/// the session event; the sequencer writes the decision line. It sends nothing to GSX.
/// </summary>
public sealed class GsxServiceSkipControl
{
    private readonly GsxServiceSkipStore _store;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly JsonlEventLog? _eventLog;

    public GsxServiceSkipControl(GsxServiceSkipStore store, GsxDiagnosticsStore diagnostics, JsonlEventLog? eventLog = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(diagnostics);
        _store = store;
        _diagnostics = diagnostics;
        _eventLog = eventLog;
    }

    /// <summary>Skips one departure service for the sequencer.</summary>
    /// <param name="service">The service id as the board shows it ("Catering"; case is free).</param>
    /// <param name="source">Who asked: "web", "api", "streamdeck", ….</param>
    public GsxServiceSkipOutcome Skip(string service, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        var row = _diagnostics.Snapshot().ServiceBoard
            .FirstOrDefault(r => string.Equals(r.ServiceId, service.Trim(), StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return new(GsxServiceSkipStatus.NotOnTheBoard, service.Trim(), $"{service.Trim()} is not on the departure board.");
        }

        var id = row.ServiceId;
        if (_store.IsSkipped(id))
        {
            return new(GsxServiceSkipStatus.AlreadySkipped, id, $"{id} is already skipped.");
        }

        if (!GsxStuckServiceRule.CanSkip(row.Stage))
        {
            return new(GsxServiceSkipStatus.NotSkippable, id, $"{id} is {row.Stage} — only a service that is not running and not finished can be skipped.");
        }

        var stuck = _diagnostics.Snapshot().StuckServices
            .FirstOrDefault(s => string.Equals(s.ServiceId, id, StringComparison.OrdinalIgnoreCase));
        // Recorded before the store changes: the store's observers pump the sequencer (its
        // decision line is "skip <service>: skipped by the pilot — GSX not touched"), and
        // the session must show the skip before what follows from it.
        _eventLog?.Record("gsx.service-skipped", new
        {
            service = id,
            source,
            stage = row.Stage.ToString(),
            stuckMinutes = stuck?.Minutes,
        });
        _store.Skip(id);
        return new(GsxServiceSkipStatus.Skipped, id, $"{id} skipped — the next services continue. GSX was not touched.");
    }
}
