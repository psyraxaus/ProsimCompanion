using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;

namespace ProsimCompanion.Core.Airports.Taxi;

/// <summary>One source's answer: the network, and the names of the facility lists the
/// simulator refused or did not deliver ("taxiNames", "runways" ...).</summary>
public sealed record TaxiNetworkLoad(AirportTaxiNetwork Network, IReadOnlyList<string> RefusedLists);

/// <summary>Where a taxi network can come from (the Sim pillar reads the simulator's facility
/// data). Same contract as <see cref="Parking.IAirportParkingSource"/>: never throw, "unknown"
/// is null, only cancellation may throw.</summary>
public interface ITaxiNetworkSource
{
    Task<TaxiNetworkLoad?> LoadAsync(string icao, CancellationToken cancellationToken = default);
}

/// <summary>A feature that needs the taxi network says so here. The loader asks the simulator
/// for nothing while no registered need is true: with every such option off the app sends no
/// taxi facility request at all.</summary>
public interface ITaxiNetworkNeed
{
    bool IsNeeded { get; }
}

/// <summary>The cached view the features read.</summary>
public interface ITaxiNetworkCatalog
{
    /// <summary>The network of the airport, loaded on the first call and cached per ICAO;
    /// null when no source knows it (simulator not connected, every list refused).</summary>
    Task<AirportTaxiNetwork?> GetAsync(string icao, CancellationToken cancellationToken = default);

    /// <summary>The network when it is already loaded; never asks the simulator.</summary>
    AirportTaxiNetwork? Cached(string? icao);
}

/// <summary>
/// The taxi networks, one per airport, cached like the parking catalogue (2026-12-13). A miss
/// is not kept: the next call asks again and succeeds once the simulator is connected. Each
/// load is one <c>taxi.network-loaded</c> session event.
/// </summary>
public sealed class TaxiNetworkCatalog : ITaxiNetworkCatalog
{
    private readonly IReadOnlyList<ITaxiNetworkSource> _sources;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<TaxiNetworkCatalog> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<AirportTaxiNetwork?>>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public TaxiNetworkCatalog(IEnumerable<ITaxiNetworkSource> sources, JsonlEventLog eventLog, ILogger<TaxiNetworkCatalog> logger)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _sources = [.. sources];
        _eventLog = eventLog;
        _logger = logger;
    }

    public AirportTaxiNetwork? Cached(string? icao)
    {
        if (string.IsNullOrWhiteSpace(icao)
            || !_cache.TryGetValue(icao.Trim(), out var lazy)
            || !lazy.IsValueCreated
            || !lazy.Value.IsCompletedSuccessfully)
        {
            return null;
        }

        return lazy.Value.Result;
    }

    public async Task<AirportTaxiNetwork?> GetAsync(string icao, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(icao))
        {
            return null;
        }

        var id = icao.Trim().ToUpperInvariant();
        var lazy = _cache.GetOrAdd(id, k => new Lazy<Task<AirportTaxiNetwork?>>(() => LoadAsync(k)));
        var network = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (network is null)
        {
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<AirportTaxiNetwork?>>>(id, lazy));
        }

        return network;
    }

    private async Task<AirportTaxiNetwork?> LoadAsync(string icao)
    {
        var started = Stopwatch.GetTimestamp();
        foreach (var source in _sources)
        {
            TaxiNetworkLoad? load;
            try
            {
                load = await source.LoadAsync(icao).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Taxi network source {Source} failed for {Icao}", source.GetType().Name, icao);
                continue;
            }

            if (load is null)
            {
                continue;
            }

            var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var network = load.Network;
            _logger.LogInformation(
                "Taxi network for {Icao}: {Runways} runways, {Points} points, {Paths} paths, {Names} names in {Ms} ms (refused lists: {Refused})",
                icao, network.Runways.Count, network.Nodes.Count, network.PathRows, network.NameRows, ms,
                load.RefusedLists.Count == 0 ? "none" : string.Join(", ", load.RefusedLists));
            _eventLog.Record("taxi.network-loaded", LoadedEvent(network, ms, load.RefusedLists));
            return network;
        }

        return null;
    }

    /// <summary>The payload of <c>taxi.network-loaded</c>. Public for the tests.</summary>
    public static object LoadedEvent(AirportTaxiNetwork network, long ms, IReadOnlyList<string> refusedLists)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(refusedLists);
        return new
        {
            icao = network.Icao,
            runways = network.Runways.Count,
            points = network.Nodes.Count,
            paths = network.PathRows,
            names = network.NameRows,
            ms,
            refusedLists = refusedLists.ToArray(),
        };
    }
}
