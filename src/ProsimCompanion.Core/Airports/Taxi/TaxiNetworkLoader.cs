using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Hosting;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Airports.Taxi;

/// <summary>
/// Has the taxi network ready before a feature wants it (2026-12-13): the origin's while the
/// aircraft is on the ground before departure, the destination's from the top-of-descent
/// call on. It asks for nothing unless a registered <see cref="ITaxiNetworkNeed"/> is true -
/// with every option that uses the network off, the simulator gets no taxi facility request.
/// Triggers: a new OFP, a phase change, the top-of-descent signal. A load that finds the
/// simulator not connected is not kept, so the next trigger asks again.
/// </summary>
public sealed class TaxiNetworkLoader : IStartupModule, IDisposable
{
    private readonly OfpStore _ofp;
    private readonly IFlightPhaseSource _flight;
    private readonly GroundOpsSignals _signals;
    private readonly ITaxiNetworkCatalog _catalog;
    private readonly IReadOnlyList<ITaxiNetworkNeed> _needs;
    private readonly ILogger<TaxiNetworkLoader> _logger;
    private readonly IDepartureAirportSource? _departure;

    public TaxiNetworkLoader(
        OfpStore ofp,
        IFlightPhaseSource flight,
        GroundOpsSignals signals,
        ITaxiNetworkCatalog catalog,
        IEnumerable<ITaxiNetworkNeed> needs,
        ILogger<TaxiNetworkLoader> logger,
        IDepartureAirportSource? departure = null)
    {
        _departure = departure;
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(logger);
        _ofp = ofp;
        _flight = flight;
        _signals = signals;
        _catalog = catalog;
        _needs = [.. needs];
        _logger = logger;
    }

    public void Start()
    {
        _ofp.Changed += OnOfpChanged;
        _flight.PhaseChanged += OnPhaseChanged;
        _signals.TodApproaching += OnTodApproaching;
    }

    public void Dispose()
    {
        _ofp.Changed -= OnOfpChanged;
        _flight.PhaseChanged -= OnPhaseChanged;
        _signals.TodApproaching -= OnTodApproaching;
    }

    private void OnOfpChanged(object? sender, EventArgs e) => _ = EvaluateAsync(topOfDescent: false);

    private void OnPhaseChanged(object? sender, FlightPhaseChangedEventArgs e) => _ = EvaluateAsync(topOfDescent: false);

    private void OnTodApproaching(TodApproaching estimate) => _ = EvaluateAsync(topOfDescent: true);

    /// <summary>One evaluation: loads the airport <see cref="AirportToLoad"/> names, when a
    /// feature needs it. Public for the tests; never throws.</summary>
    public async Task EvaluateAsync(bool topOfDescent)
    {
        try
        {
            if (!_needs.Any(n => n.IsNeeded))
            {
                return;
            }

            var ofp = _ofp.Current;
            // The departure side is the airport the aircraft stands at: between an arrival
            // and the next plan that is not the plan's origin (rc.19, DepartureAirportRule).
            var origin = _departure is null ? ofp?.OriginIcao : _departure.CurrentIcao;
            if (AirportToLoad(_flight.CurrentPhase, topOfDescent, origin, ofp?.DestinationIcao) is { } icao)
            {
                await _catalog.GetAsync(icao).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Taxi network load failed");
        }
    }

    /// <summary>Pure: which airport's network is wanted now, or null. The origin on the ground
    /// before departure (gate, pushback, taxi out); the destination from the top-of-descent
    /// call through the taxi in; nothing in between.</summary>
    public static string? AirportToLoad(FlightPhase phase, bool topOfDescent, string? originIcao, string? destinationIcao)
    {
        if (topOfDescent || phase is FlightPhase.Descent or FlightPhase.Approach or FlightPhase.LandingRollout or FlightPhase.TaxiIn)
        {
            return Icao(destinationIcao);
        }

        return phase.IsBeforeTaxiOut() || phase == FlightPhase.TaxiOut ? Icao(originIcao) : null;

        static string? Icao(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();
    }
}
