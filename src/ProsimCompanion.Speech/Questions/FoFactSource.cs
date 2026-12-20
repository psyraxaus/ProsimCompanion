using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Weather;

namespace ProsimCompanion.Speech.Questions;

/// <summary>
/// Gathers the live inputs for <see cref="FoFactSheetBuilder"/> (issue #149): every Core store
/// the FO can be asked about, plus the three aircraft figures no store holds (fuel on board,
/// zero fuel weight, gross weight) from dataref subscriptions registered once.
/// </summary>
public sealed class FoFactSource : ILiveAircraftFacts, IDisposable
{
    private readonly IFlightPhaseSource _flight;
    private readonly FlightProgressStore _progress;
    private readonly FlightTimesStore _times;
    private readonly OfpStore _ofp;
    private readonly LoadsheetStore _loadsheet;
    private readonly HeroWeatherStore _weather;
    private readonly ArrivalMinimaStore _minima;
    private readonly ITechLogService? _techLog;
    private readonly HoldingTimeStore? _holding; // issue #183: the "how long can we hold" line
    private readonly IDataRefSubscription<double> _fuel;
    private readonly IDataRefSubscription<double> _zfw;
    private readonly IDataRefSubscription<double> _gross;

    public FoFactSource(
        IFlightPhaseSource flight,
        FlightProgressStore progress,
        FlightTimesStore times,
        OfpStore ofp,
        LoadsheetStore loadsheet,
        HeroWeatherStore weather,
        ArrivalMinimaStore minima,
        IProsimDataRefs dataRefs,
        ITechLogService? techLog = null,
        HoldingTimeStore? holding = null)
    {
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(times);
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(loadsheet);
        ArgumentNullException.ThrowIfNull(weather);
        ArgumentNullException.ThrowIfNull(minima);
        ArgumentNullException.ThrowIfNull(dataRefs);

        _flight = flight;
        _progress = progress;
        _times = times;
        _ofp = ofp;
        _loadsheet = loadsheet;
        _weather = weather;
        _minima = minima;
        _techLog = techLog;
        _holding = holding;
        _fuel = dataRefs.Subscribe(ProsimDataRefNames.FuelTotal);
        _zfw = dataRefs.Subscribe(ProsimDataRefNames.WeightZfw);
        _gross = dataRefs.Subscribe(ProsimDataRefNames.WeightGross);
    }

    public double? FuelOnBoardKg => Live(_fuel);

    public double? ZeroFuelWeightKg => Live(_zfw);

    public double? GrossWeightKg => Live(_gross);

    /// <summary>The sheet as of now. Never throws: a store that fails to read is left out.</summary>
    public FoFactSheet Build(DateTimeOffset nowUtc)
        => FoFactSheetBuilder.Build(new FoFactInputs(
            Safe(() => _flight.Snapshot()),
            Safe(() => _progress.Snapshot()),
            Safe(() => _times.Snapshot()),
            Safe(() => _ofp.Current),
            Safe(() => _loadsheet.Snapshot()),
            this,
            Safe(() => _weather.Snapshot()),
            Safe(() => _minima.Current),
            _techLog is { IsEnabled: true } log ? Safe(() => log.OpenDefects) : null,
            nowUtc,
            _holding is null ? null : Safe(() => _holding.Current)));

    /// <summary>Where we are and which way we are going, for "what are we flying over?"
    /// (issue #153): the progress store's rounded position and true track (the sim has no
    /// heading in this snapshot; in cruise the two agree within the crab angle). Null while
    /// the sim has no position.</summary>
    public (GeoPoint Position, double? TrackTrueDeg)? PositionAndTrack()
    {
        var progress = Safe(() => _progress.Snapshot());
        return progress?.Position is { } p ? (p, progress.TrackTrueDeg) : null;
    }

    /// <summary>The points of this flight that a small-talk question can be about (flight of
    /// 2026-12-19: "any interesting facts about" the destination city): the destination, the
    /// position now, the origin - in that order, each only when it is known. Read only.</summary>
    public IReadOnlyList<GeoPoint> FlightPlaces()
    {
        var progress = Safe(() => _progress.Snapshot());
        var points = new List<GeoPoint>();
        if (progress?.Destination is { } destination)
        {
            points.Add(destination.Position);
        }

        if (progress?.Position is { } position)
        {
            points.Add(position);
        }

        if (progress?.Origin is { } origin)
        {
            points.Add(origin.Position);
        }

        return points;
    }

    /// <summary>How close to a flight-plan airport's reference point the aircraft must be to
    /// be "at" it on the ground. Large airports reach 3 nm from their reference point.</summary>
    internal const double AtAirportNm = 5;

    /// <summary>Whether we are on the ground, and at which flight-plan airport (ICAO) when
    /// we are within <see cref="AtAirportNm"/> of the origin or the destination — for the
    /// on-ground form of the place answer (2026-12-10). Not on the ground while the sim data
    /// is not valid.</summary>
    public (bool OnGround, string? AirportIcao) GroundPlace()
    {
        var view = Safe(() => _flight.Snapshot());
        if (view?.Data is not { IsValid: true, OnGround: true })
        {
            return (false, null);
        }

        var progress = Safe(() => _progress.Snapshot());
        return (true, progress?.Position is { } position ? AirportAt(position, progress.Origin, progress.Destination) : null);
    }

    /// <summary>The nearer of the two airports when it is within <see cref="AtAirportNm"/>. Pure.</summary>
    internal static string? AirportAt(GeoPoint position, AirportLocation? origin, AirportLocation? destination)
    {
        string? icao = null;
        var best = AtAirportNm;
        foreach (var airport in new[] { origin, destination })
        {
            if (airport is null)
            {
                continue;
            }

            var nm = GreatCircle.DistanceNm(position, airport.Position);
            if (nm <= best)
            {
                best = nm;
                icao = airport.Icao;
            }
        }

        return icao;
    }

    public void Dispose()
    {
        _fuel.Dispose();
        _zfw.Dispose();
        _gross.Dispose();
    }

    private static double? Live(IDataRefSubscription<double> sub)
        => sub.RawValue is null || sub.IsStale ? null : sub.Value;

    private static T? Safe<T>(Func<T?> read)
        where T : class
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
