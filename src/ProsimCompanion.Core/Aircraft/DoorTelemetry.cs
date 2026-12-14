namespace ProsimCompanion.Core.Aircraft;

/// <summary>
/// Remembers, for a few seconds, the door writes the app itself made, so a door change seen in
/// ProSim can be named <c>app:&lt;service&gt;</c> or <c>external</c> (2026-12-14, EFRO: door 1L
/// reopened after the pushback sequence closed it, and nothing in the session said who opened
/// it). Labels are the ones <see cref="DoorStateReader"/> uses ("1L", "FWD CGO", …).
/// </summary>
public sealed class DoorWriteLedger
{
    /// <summary>How long after a write a matching change still counts as the app's own.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2.5);

    private readonly object _gate = new();
    private readonly Dictionary<string, (bool Open, string Service, DateTimeOffset AtUtc)> _writes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The app is writing this door now.</summary>
    public void Note(string door, bool open, string service, DateTimeOffset nowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(door);
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        lock (_gate)
        {
            _writes[door] = (open, service, nowUtc);
        }
    }

    /// <summary><c>app:&lt;service&gt;</c> when the app wrote this door to this state inside
    /// the window, else <c>external</c> (the pilot, ProSim's own pages, GSX, another add-on).</summary>
    public string SourceOf(string door, bool open, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            return _writes.TryGetValue(door, out var write)
                && write.Open == open
                && nowUtc - write.AtUtc <= Window
                && nowUtc >= write.AtUtc
                ? "app:" + write.Service
                : "external";
        }
    }
}

/// <summary>One door that changed between two reads.</summary>
public sealed record DoorChange(string Door, bool Open);

/// <summary>
/// Pure core of the door telemetry: the compact <c>flight-sample</c> field and the changes
/// between two reads. A door that is not known (the feed has not pushed it, or it is stale) is
/// left out of both, so a ProSim reconnect is not a burst of door changes.
/// </summary>
public sealed class DoorChangeTracker
{
    private readonly Dictionary<string, bool> _last = new(StringComparer.Ordinal);

    /// <summary>The open doors as one short string ("1L 4L FWD-CGO"), empty when every known
    /// door is closed, null when no door is known.</summary>
    public static string? Compact(IReadOnlyList<DoorView> doors)
    {
        ArgumentNullException.ThrowIfNull(doors);
        if (!doors.Any(d => d.Known))
        {
            return null;
        }

        return string.Join(' ', doors.Where(d => d.Known && d.Open).Select(d => d.Label.Replace(' ', '-')));
    }

    /// <summary>The doors whose state differs from the last read. The first read of a door
    /// sets its baseline and is not a change.</summary>
    public IReadOnlyList<DoorChange> Changes(IReadOnlyList<DoorView> doors)
    {
        ArgumentNullException.ThrowIfNull(doors);
        List<DoorChange>? changes = null;
        foreach (var door in doors)
        {
            if (!door.Known)
            {
                continue;
            }

            if (_last.TryGetValue(door.Label, out var previous) && previous != door.Open)
            {
                (changes ??= []).Add(new DoorChange(door.Label, door.Open));
            }

            _last[door.Label] = door.Open;
        }

        return changes ?? (IReadOnlyList<DoorChange>)[];
    }
}
