using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Sim.Facilities;

/// <summary>
/// The simulator's taxi network for an airport over SimConnect facility data (2026-12-13):
/// runways with their displaced thresholds, taxi points, taxi paths and taxi names, each its
/// own request (see <see cref="TaxiFacilityDefinitions"/>). A list the simulator refuses is
/// named in the answer and the others still load; a refused definition stays refused until
/// the next connect.
/// <para>
/// Like <see cref="AirportFacilityService"/> this class holds no SimConnect types:
/// <see cref="SimConnectService"/> attaches a request delegate when connected, feeds rows
/// back through <see cref="OnRow"/> and ends a request through <see cref="OnEnd"/> or
/// <see cref="OnFailed"/>. Nothing is sent to the simulator, not even a definition, before
/// the first <see cref="LoadAsync"/>. Never throws out of it.
/// </para>
/// </summary>
public sealed class TaxiFacilityService : ITaxiNetworkSource, IDisposable
{
    /// <summary>Taxi requests and definitions sit in their own id range, apart from the
    /// SimVar ids and from the parking requests (<see cref="AirportFacilityService.RequestIdBase"/>).</summary>
    public const uint RequestIdBase = 0x5000_0000;

    private readonly ILogger<TaxiFacilityService> _logger;
    private readonly ConcurrentDictionary<uint, Pending> _pending = new();
    private readonly SemaphoreSlim _oneAirport = new(1, 1);
    private readonly object _gate = new();
    private readonly bool[] _refused = new bool[TaxiFacilityDefinitions.Lists.Count];
    private Func<int, string, uint, bool>? _request;
    private uint _nextId = RequestIdBase;

    public TaxiFacilityService(ILogger<TaxiFacilityService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>How long one list may take. Internal so a test need not wait 20 s.</summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Connected: the delegate sends the request for one list (list index, ICAO,
    /// request id) and returns false when it could not be queued.</summary>
    internal void Attach(Func<int, string, uint, bool> request)
    {
        lock (_gate)
        {
            _request = request;
            Array.Clear(_refused);
        }
    }

    /// <summary>Disconnected: fail every pending request.</summary>
    internal void Detach()
    {
        lock (_gate)
        {
            _request = null;
        }

        foreach (var id in _pending.Keys.ToList())
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.Completion.TrySetResult(false);
            }
        }
    }

    /// <summary>The simulator refused the definition of a list (a field name it does not
    /// know): the list stays out until the next connect, and its pending requests fail now.</summary>
    internal void MarkListRefused(int list, string reason)
    {
        if (list < 0 || list >= _refused.Length)
        {
            return;
        }

        lock (_gate)
        {
            _refused[list] = true;
        }

        _logger.LogWarning("Taxi facility list {List} was refused by the simulator: {Reason}", TaxiFacilityDefinitions.Lists[list].Name, reason);
        foreach (var (id, pending) in _pending)
        {
            if (pending.List == list && _pending.TryRemove(id, out _))
            {
                pending.Completion.TrySetResult(false);
            }
        }
    }

    /// <summary>A facility row arrived (pump thread): keep it, never block.</summary>
    internal void OnRow(uint requestId, object row)
    {
        if (!_pending.TryGetValue(requestId, out var pending))
        {
            return;
        }

        pending.Rows.Add(row);
    }

    /// <summary>The request finished (pump thread).</summary>
    internal void OnEnd(uint requestId)
    {
        if (_pending.TryRemove(requestId, out var pending))
        {
            pending.Completion.TrySetResult(true);
        }
    }

    /// <summary>SimConnect reported an exception for a request, or it could not be sent.</summary>
    internal void OnFailed(uint requestId, string reason)
    {
        if (_pending.TryRemove(requestId, out var pending))
        {
            _logger.LogWarning("Taxi facility request {List} for {Icao} failed: {Reason}", TaxiFacilityDefinitions.Lists[pending.List].Name, pending.Icao, reason);
            pending.Completion.TrySetResult(false);
        }
    }

    public async Task<TaxiNetworkLoad?> LoadAsync(string icao, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(icao) || !IsAttached)
        {
            return null;
        }

        var id = icao.Trim().ToUpperInvariant();
        await _oneAirport.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var refused = new List<string>();
            var received = new List<object>?[TaxiFacilityDefinitions.Lists.Count];
            for (var list = 0; list < received.Length; list++)
            {
                // The plain runway list is the fallback only.
                if (list == TaxiFacilityDefinitions.RunwaysPlain && received[TaxiFacilityDefinitions.Runways] is { } nested && nested.OfType<FacilityRunwayRow>().Any())
                {
                    continue;
                }

                received[list] = await RequestListAsync(list, id, cancellationToken).ConfigureAwait(false);
                if (received[list] is null)
                {
                    refused.Add(TaxiFacilityDefinitions.Lists[list].Name);
                }
            }

            if (received.All(r => r is null))
            {
                _logger.LogWarning("Taxi facility data for {Icao}: no list was delivered", id);
                return null;
            }

            var rows = ToRows(
                received.SelectMany(r => r ?? []).OfType<FacilityAirportRow>().Cast<FacilityAirportRow?>().FirstOrDefault(),
                received[TaxiFacilityDefinitions.Runways] is { } withThresholds && withThresholds.OfType<FacilityRunwayRow>().Any()
                    ? withThresholds
                    : received[TaxiFacilityDefinitions.RunwaysPlain] ?? received[TaxiFacilityDefinitions.Runways],
                received[TaxiFacilityDefinitions.TaxiPoints]?.OfType<FacilityTaxiPointRow>().ToList(),
                received[TaxiFacilityDefinitions.TaxiPaths]?.OfType<FacilityTaxiPathRow>().ToList(),
                received[TaxiFacilityDefinitions.TaxiNames]?.OfType<FacilityTaxiNameRow>().ToList());
            return new TaxiNetworkLoad(AirportTaxiNetwork.Build(id, rows), refused);
        }
        finally
        {
            _oneAirport.Release();
        }
    }

    public void Dispose() => _oneAirport.Dispose();

    /// <summary>Pure: facility rows → Core's plain rows. Public for tests.
    /// <paramref name="runwayRows"/> is the runway request as it arrived: a RUNWAY row, then
    /// (when the definition has them) its primary and its secondary threshold.</summary>
    public static TaxiNetworkRows ToRows(
        FacilityAirportRow? airport,
        IReadOnlyList<object>? runwayRows,
        IReadOnlyList<FacilityTaxiPointRow>? points,
        IReadOnlyList<FacilityTaxiPathRow>? paths,
        IReadOnlyList<FacilityTaxiNameRow>? names)
    {
        List<TaxiRunwayRow>? runways = null;
        if (runwayRows is not null)
        {
            runways = [];
            var thresholdsOfLast = 0;
            foreach (var row in runwayRows)
            {
                if (row is FacilityRunwayRow r)
                {
                    runways.Add(new TaxiRunwayRow(r.Latitude, r.Longitude, r.HeadingDeg, r.LengthM, r.WidthM, r.PrimaryNumber, r.PrimaryDesignator, r.SecondaryNumber, r.SecondaryDesignator, 0, 0));
                    thresholdsOfLast = 0;
                }
                else if (row is FacilityPavementRow p && runways.Count > 0)
                {
                    runways[^1] = thresholdsOfLast++ == 0
                        ? runways[^1] with { PrimaryDisplacedM = p.LengthM }
                        : runways[^1] with { SecondaryDisplacedM = p.LengthM };
                }
            }
        }

        return new TaxiNetworkRows(
            airport is { } a ? GeoPoint.FromRaw(a.Latitude, a.Longitude) : null,
            runways,
            points?.Select(p => new TaxiPointRow(p.Type, p.BiasX, p.BiasZ)).ToList(),
            paths?.Select(p => new TaxiPathRow(p.Type, p.RunwayNumber, p.RunwayDesignator, p.Start, p.End, p.NameIndex > int.MaxValue ? -1 : (int)p.NameIndex)).ToList(),
            names?.Select(n => (n.Name ?? "").Trim()).ToList());
    }

    private bool IsAttached
    {
        get
        {
            lock (_gate)
            {
                return _request is not null;
            }
        }
    }

    /// <summary>One list: its rows, or null when it is refused, failed or timed out.</summary>
    private async Task<List<object>?> RequestListAsync(int list, string icao, CancellationToken cancellationToken)
    {
        Func<int, string, uint, bool>? request;
        uint requestId;
        lock (_gate)
        {
            if (_request is null || _refused[list])
            {
                return null;
            }

            request = _request;
            requestId = _nextId++;
        }

        var pending = new Pending(list, icao);
        _pending[requestId] = pending;
        try
        {
            if (!request(list, icao, requestId))
            {
                _pending.TryRemove(requestId, out _);
                return null;
            }

            return await pending.Completion.Task.WaitAsync(Timeout, cancellationToken).ConfigureAwait(false) ? pending.Rows : null;
        }
        catch (TimeoutException)
        {
            _pending.TryRemove(requestId, out _);
            _logger.LogWarning("Taxi facility list {List} for {Icao} timed out after {Timeout}s", TaxiFacilityDefinitions.Lists[list].Name, icao, Timeout.TotalSeconds);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _pending.TryRemove(requestId, out _);
            throw;
        }
    }

    private sealed class Pending(int list, string icao)
    {
        public int List { get; } = list;

        public string Icao { get; } = icao;

        /// <summary>Filled on the pump thread only, read after <see cref="Completion"/>.</summary>
        public List<object> Rows { get; } = [];

        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
