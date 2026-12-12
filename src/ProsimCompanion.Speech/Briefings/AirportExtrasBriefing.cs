using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Airports.Extras;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Gate;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Briefings;

/// <summary>
/// The airport-extras hook in the briefings (2026-12-13; <c>briefing.airportExtrasEnabled</c>,
/// off by default): asks the user's own service for notes about the airport and says at most
/// two of them after the briefing, as written, behind "From your airport notes:". Never the
/// language model. The departure briefing only before taxi; the arrival briefing always. Any
/// failure is silence: one log line and the event <c>briefing.extras</c>. With the option off
/// no request is made.
/// </summary>
public sealed class AirportExtrasBriefing : IBriefingEpilogue
{
    public const string Event = "briefing.extras";
    public const string Prefix = "From your airport notes:";

    private readonly IOptionsMonitor<BriefingOptions> _options;
    private readonly AirportExtrasClient _client;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<AirportExtrasBriefing> _logger;
    private readonly IFlightPhaseSource? _phase;
    private readonly GsxDiagnosticsStore? _gsx;
    private readonly PushbackChoiceStore? _pushback;
    private readonly ArrivalGateCoordinator? _arrivalGate;

    public AirportExtrasBriefing(
        IOptionsMonitor<BriefingOptions> options,
        AirportExtrasClient client,
        JsonlEventLog eventLog,
        ILogger<AirportExtrasBriefing> logger,
        IFlightPhaseSource? phase = null,
        GsxDiagnosticsStore? gsx = null,
        PushbackChoiceStore? pushback = null,
        ArrivalGateCoordinator? arrivalGate = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _client = client;
        _eventLog = eventLog;
        _logger = logger;
        _phase = phase;
        _gsx = gsx;
        _pushback = pushback;
        _arrivalGate = arrivalGate;
    }

    public async Task<IReadOnlyList<string>> LinesAsync(BriefingFacts facts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        try
        {
            var options = _options.CurrentValue;
            if (!options.AirportExtrasEnabled || string.IsNullOrWhiteSpace(facts.Airport))
            {
                return [];
            }

            // The departure briefing before taxi only: a briefing asked for on the taxiway
            // gets no route notes read into it.
            var phase = _phase?.CurrentPhase ?? FlightPhase.Unknown;
            if (facts.IsDeparture && !(phase == FlightPhase.Unknown || phase.IsBeforeTaxiOut()))
            {
                return [];
            }

            var request = new AirportExtrasRequest(facts.Airport.Trim().ToUpperInvariant(), facts.IsDeparture, facts.Runway, Stand(facts.IsDeparture));
            var result = await _client
                .FetchAsync(request, options.AirportExtrasBaseUrl, options.AirportExtrasToken, options.AirportExtrasTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            _eventLog.Record(Event, new
            {
                direction = request.Direction,
                icao = request.Icao,
                status = result.Status,
                items = result.Items.Count,
                ms = result.Ms,
            });
            return Lines(result.Items);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Airport extras failed ({Error}) - briefing without them", ex.GetType().Name);
            return [];
        }
    }

    /// <summary>The one closing line: the prefix, then each note as a sentence. Empty for no
    /// items. Pure.</summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<AirportExtrasItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return [];
        }

        var notes = items.Take(AirportExtrasClient.MaxItems)
            .Select(item => item.Spoken[^1] is '.' or '!' or '?' ? item.Spoken : item.Spoken + ".");
        return [$"{Prefix} {string.Join(" ", notes)}"];
    }

    /// <summary>The stand the app has: at the origin GSX's stand, else the pushback advisor's;
    /// at the destination the confirmed arrival gate.</summary>
    private string? Stand(bool departure)
    {
        if (!departure)
        {
            return _arrivalGate?.Snapshot().PendingGate;
        }

        var gsx = _gsx?.Snapshot().GateContextKey?
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        return string.IsNullOrWhiteSpace(gsx) ? _pushback?.Snapshot().Stand : gsx;
    }
}
