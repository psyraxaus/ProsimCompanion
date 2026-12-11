namespace ProsimCompanion.Core.Weather;

/// <summary>The runway surface state the departure briefing worked with.</summary>
/// <param name="Icao">The departure airport.</param>
/// <param name="Runway">The departure runway, when known.</param>
/// <param name="Surface">What <see cref="MetarConditions.Surface"/> made of the observation.</param>
/// <param name="AtUtc">When the briefing read it.</param>
public sealed record BriefedDepartureSurface(string Icao, string? Runway, RunwaySurfaceState Surface, DateTimeOffset AtUtc);

/// <summary>
/// What the departure briefing classed the runway surface as (EFHK 2026-12-11 on rc.15: 04R
/// "contaminated" from -SN DRSN, and FLEX 65 in the FMS went through the gross error check as
/// "checked"). Written by the briefing service each time it builds the departure facts, read
/// by the gross error check, so the two never disagree about the surface. Cleared with the
/// flight cycle by its reader. Thread-safe.
/// </summary>
public sealed class DepartureSurfaceStore
{
    private readonly object _gate = new();
    private BriefedDepartureSurface? _current;

    /// <summary>The last briefed surface of this departure, or null.</summary>
    public BriefedDepartureSurface? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Notes the surface state of one departure briefing.</summary>
    public void Note(string icao, string? runway, RunwaySurfaceState surface, DateTimeOffset atUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icao);
        lock (_gate)
        {
            _current = new BriefedDepartureSurface(icao.Trim().ToUpperInvariant(), runway, surface, atUtc);
        }
    }

    /// <summary>Forgets the briefed surface (a new flight cycle).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _current = null;
        }
    }
}
