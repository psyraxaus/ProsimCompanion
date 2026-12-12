using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Briefings;

/// <summary>
/// The arrival runway's elevation for the minima height check, from the FMS procedure
/// selection and the DFD nav data. One lookup for every place that takes a minimum: the
/// arrival briefing, the Approach checklist's "Minimum" line (which passed none until
/// 2026-12-10, so the DA/MDA check was silent there), the web entry and the
/// <c>minima.set</c> command. Two answers since 2026-12-12: <see cref="ElevationFt"/> whenever
/// the nav data has it (the below-runway rule has no switch), and
/// <see cref="ForMinimaCheckFt"/> for the plausibility band - null when that check is off.
/// Both are null when no arrival airport is known or the lookup fails: the caller then runs
/// as before.
/// </summary>
public sealed class ArrivalRunwayElevation : IArrivalRunwayElevation
{
    private readonly IOptionsMonitor<BriefingOptions> _options;
    private readonly ProcedureSource _procedures;
    private readonly DfdNavDataProvider _navData;
    private readonly ILogger _logger;

    public ArrivalRunwayElevation(
        IOptionsMonitor<BriefingOptions> options,
        ProcedureSource procedures,
        DfdNavDataProvider navData,
        ILogger<ArrivalRunwayElevation> logger)
        : this(options, procedures, navData, (ILogger)logger)
    {
    }

    /// <summary>For an owner that has the same collaborators and no container (the briefing
    /// service in tests).</summary>
    internal ArrivalRunwayElevation(
        IOptionsMonitor<BriefingOptions> options,
        ProcedureSource procedures,
        DfdNavDataProvider navData,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(procedures);
        ArgumentNullException.ThrowIfNull(navData);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _procedures = procedures;
        _navData = navData;
        _logger = logger;
    }

    public double? ForMinimaCheckFt()
        => _options.CurrentValue.MinimaHeightCheckEnabled ? ElevationFt() : null;

    // The last answer per airport and runway (2026-12-12): the lookup opens the nav database,
    // and since the below-runway rule the web panel and the callouts ask with the option off
    // too. A found elevation is kept for its runway; "not found" is asked again after a while.
    private static readonly long RetryMissAfterMs = 10_000;
    private readonly object _cacheGate = new();
    private string? _cachedFor;
    private double? _cached;
    private long _cachedAtMs;

    public double? ElevationFt()
    {
        try
        {
            var ids = _procedures.Resolve(departure: false);
            if (ids.Airport is null)
            {
                return null;
            }

            var runway = $"{ids.Airport}|{ids.Runway}";
            lock (_cacheGate)
            {
                if (_cachedFor == runway && (_cached is not null || Environment.TickCount64 - _cachedAtMs < RetryMissAfterMs))
                {
                    return _cached;
                }
            }

            var elevation = _navData.Lookup(ids.Airport, ids.Runway, ids.Sid, ids.Star, ids.Approach).RunwayElevationFt;
            lock (_cacheGate)
            {
                _cachedFor = runway;
                _cached = elevation;
                _cachedAtMs = Environment.TickCount64;
            }

            return elevation;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Runway elevation for the minima height check not available");
            return null;
        }
    }
}
