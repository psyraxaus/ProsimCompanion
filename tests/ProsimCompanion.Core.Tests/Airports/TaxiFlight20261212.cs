using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Core.Tests.Airports;

/// <summary>
/// The real SayIntentions taxi routes and ATC lines of FIN1898 LGTS-EFHK, 2026-12-12
/// (session-20261212-003340, rc.16), and the LGTS arrival of 2026-12-11 - times UTC, the
/// first and last point and the length as the <c>sayintentions.taxi-route</c> events have
/// them. Shared by the taxi tests.
/// </summary>
internal static class TaxiFlight20261212
{
    public static readonly DateTimeOffset Day = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    /// <summary>00:33:42Z, at the gate at app start (phase Unknown): the first segment is D.</summary>
    public static TaxiRouteSnapshot LgtsAtTheGate { get; } = Snapshot(
        "D, A4, A, RWY28, A6, RWY34", (40.52206, 22.97671), (40.51, 22.97411), 2266, null, FlightPhase.Unknown, At(0, 33, 42));

    /// <summary>01:16:55Z, after the push: D became C. 9 s before Ground's clearance.</summary>
    public static TaxiRouteSnapshot LgtsAfterPush { get; } = Snapshot(
        "C, A4, A, RWY28, A6, RWY34", (40.5219, 22.97633), (40.51, 22.97411), 2227, null, FlightPhase.PushbackAndStart, At(1, 16, 55));

    /// <summary>01:26:38Z, at the holding point: SayIntentions cleared the route (0 points).</summary>
    public static TaxiRouteSnapshot LgtsCleared { get; } = new(null, [], 0, null, FlightPhase.TaxiOut, At(1, 26, 38));

    /// <summary>04:40:53Z, in the landing rollout on 04L: never to be spoken.</summary>
    public static TaxiRouteSnapshot EfhkInTheRollout { get; } = Snapshot(
        "RWY04L, WM, WL, W, G, PG, RWY22L, ZG, VG, AC", (60.31598, 24.91054), (60.31937, 24.96694), 4453, "Terminal 2 Gate 26", FlightPhase.LandingRollout, At(4, 40, 53));

    /// <summary>04:42:10Z, vacated: 1 s before Ground's clearance.</summary>
    public static TaxiRouteSnapshot EfhkTaxiIn { get; } = Snapshot(
        "WM, WL, W, G, PG, RWY22L, ZG, VG, AC", (60.32269, 24.93117), (60.31937, 24.96694), 3048, "Terminal 2 Gate 26", FlightPhase.TaxiIn, At(4, 42, 10));

    /// <summary>The LGTS arrival of the day before (the spike's sample, flight.json read after
    /// the flight): exit A5 to Gate 10B.</summary>
    public static TaxiRouteSnapshot LgtsArrival20261211 { get; } = Snapshot(
        "A, RWY28, A4, D", (40.5167022, 22.9737324), (40.5222397, 22.9769511), 1362, "Terminal 2 Gate 10B", FlightPhase.TaxiIn, new DateTimeOffset(2026, 12, 11, 6, 12, 0, TimeSpan.Zero));

    /// <summary>01:17:04Z Makedonia Ground.</summary>
    public const string LgtsTaxiClearance = "Finnair-one-eight-niner-eight, Taxi to holding point runway 34 via Charlie, Alpha-4, Alpha, hold-short-of runway 28.";

    /// <summary>01:20:56Z Makedonia Ground.</summary>
    public const string LgtsCrossClearance = "cross-runway two-eight, then continue taxi via A6";

    /// <summary>04:42:11Z Helsinki Ground. SayIntentions' route says RWY22L for this runway.</summary>
    public const string EfhkTaxiClearance = "Taxi to Terminal 2 Gate 26 via Whiskey-Mike, Whiskey-Lima, Whiskey, Golf, Papa-Golf, hold-short-of runway 04R.";

    /// <summary>04:46:01Z Helsinki Ground.</summary>
    public const string EfhkCrossClearance = "cross-runway zero-four-right, then continue taxi via ZG, VG, AC to Terminal 2 Gate 26";

    public static DateTimeOffset At(int hour, int minute, int second) => Day.AddHours(hour).AddMinutes(minute).AddSeconds(second);

    private static TaxiRouteSnapshot Snapshot(string route, (double Lat, double Lon) first, (double Lat, double Lon) last, int lengthM, string? gate, FlightPhase phase, DateTimeOffset at)
        => new(TaxiRouteParser.Parse(route), [new GeoPoint(first.Lat, first.Lon), new GeoPoint(last.Lat, last.Lon)], lengthM, gate, phase, at);
}
