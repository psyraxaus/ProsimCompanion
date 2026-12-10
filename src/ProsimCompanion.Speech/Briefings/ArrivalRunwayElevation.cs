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
/// <c>minima.set</c> command. Null when the check is off, when no arrival airport is known,
/// or when the lookup fails: the caller then runs as before.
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
    {
        if (!_options.CurrentValue.MinimaHeightCheckEnabled)
        {
            return null;
        }

        try
        {
            var ids = _procedures.Resolve(departure: false);
            return ids.Airport is null
                ? null
                : _navData.Lookup(ids.Airport, ids.Runway, ids.Sid, ids.Star, ids.Approach).RunwayElevationFt;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Runway elevation for the minima height check not available");
            return null;
        }
    }
}
