using System.Collections.Concurrent;
using System.Text.Json;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Core.Tests.Airports;

/// <summary>The real taxi networks of EFHK, LGTS and EGLL for tests: trimmed copies of the
/// facility dumps of the 2026-12-12 data spike (MSFS 2024 SunRise 12.2), under
/// <c>Airports/Fixtures/taxi-ICAO.json</c>. Shared by every test that needs a network.</summary>
internal static class TaxiFixtures
{
    private static readonly ConcurrentDictionary<string, TaxiNetworkRows> RowCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, AirportTaxiNetwork> NetworkCache = new(StringComparer.Ordinal);

    /// <summary>The rows as the simulator gave them.</summary>
    public static TaxiNetworkRows Rows(string icao) => RowCache.GetOrAdd(icao, Read);

    /// <summary>The network built from every list.</summary>
    public static AirportTaxiNetwork Network(string icao) => NetworkCache.GetOrAdd(icao, id => AirportTaxiNetwork.Build(id, Rows(id)));

    private static TaxiNetworkRows Read(string icao)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Airports", "Fixtures", $"taxi-{icao}.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var airport = root.GetProperty("airport");
        return new TaxiNetworkRows(
            new GeoPoint(airport.GetProperty("lat").GetDouble(), airport.GetProperty("lon").GetDouble()),
            [.. root.GetProperty("runways").EnumerateArray().Select(r => new TaxiRunwayRow(
                r[0].GetDouble(), r[1].GetDouble(), r[2].GetDouble(), r[3].GetDouble(), r[4].GetDouble(),
                r[5].GetInt32(), r[6].GetInt32(), r[7].GetInt32(), r[8].GetInt32(), r[9].GetDouble(), r[10].GetDouble()))],
            [.. root.GetProperty("points").EnumerateArray().Select(p => new TaxiPointRow(p[0].GetInt32(), p[1].GetDouble(), p[2].GetDouble()))],
            [.. root.GetProperty("paths").EnumerateArray().Select(p => new TaxiPathRow(
                p[0].GetInt32(), p[1].GetInt32(), p[2].GetInt32(), p[3].GetInt32(), p[4].GetInt32(), p[5].GetInt32()))],
            [.. root.GetProperty("names").EnumerateArray().Select(n => n.GetString() ?? "")]);
    }
}
