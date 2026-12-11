using System.Text.Json;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// SayIntentions' taxi route out of flight.json (rc.16). The shapes are the live file's after
/// the LGTS arrival of 2026-12-11 (FIN1897): taxi_route "A, RWY28, A4, D", taxi_path of
/// {"heading", "point": {"lat", "lon"}} entries, and the origin hold point of EFHK.
/// </summary>
public class TaxiRouteRecorderTests
{
    // A whole flight.json in miniature: the reader is given current_flight only, and the key
    // beside it must never reach an event.
    private const string FlightJson = """
        {
          "flight_details": {
            "api_key": "SECRET-KEY-123",
            "callsign": "Finnair 1897",
            "current_airport": "LGTS",
            "current_flight": {
              "taxi_route": "A, RWY28, A4, D",
              "taxi_object": "si_orb_s_green",
              "taxi_path": [
                { "heading": 346.401242495905, "point": { "lon": 22.9737324259731, "lat": 40.5167022378256 } },
                { "heading": 346.401242495905, "point": { "lat": 40.5169469884486, "lon": 22.9736545437523 } },
                { "point": { "lon": 22.9735766615315, "lat": 40.5171917390716 }, "heading": 346.401242495905 }
              ],
              "assigned_gate": "Terminal 2 Gate 10B",
              "assigned_gate_lat": 40.5222,
              "assigned_gate_lon": 22.9769,
              "flight_plan_departing_runway": "04R",
              "flight_plan_origin_hold_point_lat": 60.30824,
              "flight_plan_origin_hold_point_lon": 24.93449,
              "flight_plan_origin_hold_point_heading": 282
            }
          }
        }
        """;

    private static TaxiRouteReading Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.TryGetProperty("flight_details", out var details) ? details : document.RootElement;
        return TaxiRouteReader.Read(root.TryGetProperty("current_flight", out var current) ? current : default);
    }

    private static TaxiRouteReading Current(string currentFlightBody) => Read("{ \"current_flight\": {" + currentFlightBody + "} }");

    [Fact]
    public void TheLiveShape_IsRead_RouteTextPathAndHoldPoint()
    {
        var reading = Read(FlightJson);

        Assert.Equal("A, RWY28, A4, D", reading.Route);
        Assert.Equal(3, reading.Path.Count);
        Assert.Equal(new TaxiPoint(40.5167022378256, 22.9737324259731), reading.Path[0]);
        Assert.Equal(new TaxiHoldPoint(60.30824, 24.93449, 282), reading.HoldPoint);
    }

    [Fact]
    public void TheDocumentedShape_LatLonWithoutPoint_IsReadToo_AndNumbersAsText()
    {
        var reading = Current("""
            "taxi_route": " B, C ",
            "taxi_path": [ { "lat": 51.4706, "lon": -0.4619 }, { "lat": "51.4710", "lon": "-0.4625" }, { "heading": 90 }, "junk", { "lat": 0, "lon": 0 } ]
            """);

        Assert.Equal("B, C", reading.Route);
        Assert.Equal([new TaxiPoint(51.4706, -0.4619), new TaxiPoint(51.4710, -0.4625)], reading.Path);
        Assert.Null(reading.HoldPoint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"taxi_route\": \"\", \"taxi_path\": []")]
    [InlineData("\"taxi_route\": null, \"taxi_path\": null")]
    [InlineData("\"taxi_route\": 7, \"taxi_path\": \"none\"")]
    public void AbsentEmptyOrMalformedFields_ReadAsNoRoute(string body)
    {
        var reading = Current(body);

        Assert.Null(reading.Route);
        Assert.Empty(reading.Path);
    }

    [Fact]
    public void NoCurrentFlight_ReadsAsNone_AndNeverThrows()
    {
        Assert.Equal(TaxiRouteReading.None, TaxiRouteReader.Read(default));
        Assert.Null(Read("{ \"callsign\": \"Finnair 1897\" }").Route);
    }

    [Fact]
    public void TheEvent_HasCountsEndsLengthAndRoundedPoints()
    {
        var route = TaxiRouteReader.ToEvent(Read(FlightJson), " Terminal 2 Gate 10B ", null, "TaxiIn");

        Assert.Equal("A, RWY28, A4, D", route.Route);
        Assert.Equal(3, route.Points);
        Assert.Equal(new TaxiPoint(40.5167, 22.97373), route.First);
        Assert.Equal(new TaxiPoint(40.51719, 22.97358), route.Last);
        Assert.InRange(route.LengthM, 54, 58); // two legs of about 28 m, as on the live file
        Assert.Equal("Terminal 2 Gate 10B", route.Gate);
        Assert.Null(route.Runway);
        Assert.Equal("TaxiIn", route.Phase);
        Assert.Equal(3, route.Path.Count);
        Assert.All(route.Path, p => Assert.Equal(Math.Round(p.Lat, 5), p.Lat));
    }

    [Fact]
    public void ALongPath_IsThinnedToSixtyPoints_WithBothEndsKept_AndTheFullCountAndLength()
    {
        var points = Enumerable.Range(0, 200).Select(i => new TaxiPoint(40.5 + i * 0.0001, 22.9)).ToList();
        var route = TaxiRouteReader.ToEvent(new TaxiRouteReading("A", points, null), null, "28", "TaxiOut");

        Assert.Equal(200, route.Points);
        Assert.Equal(TaxiRouteReader.MaxEventPoints, route.Path.Count);
        Assert.Equal(new TaxiPoint(40.5, 22.9), route.Path[0]);
        Assert.Equal(new TaxiPoint(40.5199, 22.9), route.Path[^1]);
        Assert.InRange(route.LengthM, 2200, 2225); // 199 steps of about 11.1 m
        Assert.Equal("28", route.Runway);
    }

    [Fact]
    public void TheTracker_RecordsOnlyAChange_OfTheRouteTextOrThePointCount()
    {
        var tracker = new TaxiRouteTracker();
        var route = Read(FlightJson);

        Assert.NotNull(tracker.RouteChange(route, "10B", null, "TaxiIn"));

        // The 1 Hz poll: the same file, a new phase, a new gate text - no event.
        for (var second = 0; second < 30; second++)
        {
            Assert.Null(tracker.RouteChange(route, "Gate 10B", null, "Shutdown"));
        }

        Assert.NotNull(tracker.RouteChange(route with { Route = "A, A4, D" }, "10B", null, "TaxiIn"));
        Assert.NotNull(tracker.RouteChange(route with { Route = "A, A4, D", Path = [.. route.Path.Take(2)] }, "10B", null, "TaxiIn"));
        Assert.Null(tracker.RouteChange(route with { Route = "A, A4, D", Path = [.. route.Path.Take(2)] }, "10B", null, "TaxiIn"));
    }

    [Fact]
    public void AnEmptyOrClearedRoute_IsRecordedOnce_AsRouteNull()
    {
        var tracker = new TaxiRouteTracker();

        // The first poll of the flight: nothing there yet.
        var empty = tracker.RouteChange(TaxiRouteReading.None, null, "04R", "Preflight");
        Assert.NotNull(empty);
        Assert.Null(empty.Route);
        Assert.Equal(0, empty.Points);
        Assert.Null(empty.First);
        Assert.Empty(empty.Path);
        Assert.Null(tracker.RouteChange(TaxiRouteReading.None, null, "04R", "Preflight"));

        Assert.NotNull(tracker.RouteChange(Read(FlightJson), null, "04R", "TaxiOut"));

        var cleared = tracker.RouteChange(TaxiRouteReading.None, null, null, "Climb");
        Assert.NotNull(cleared);
        Assert.Null(cleared.Route);
        Assert.Null(tracker.RouteChange(TaxiRouteReading.None, null, null, "Cruise"));
    }

    [Fact]
    public void TheHoldPoint_IsRecordedOncePerChange_AndOnlyWhenPresent()
    {
        var tracker = new TaxiRouteTracker();
        var reading = Read(FlightJson);

        Assert.Equal(new TaxiHoldPoint(60.30824, 24.93449, 282), tracker.HoldPointChange(reading));
        Assert.Null(tracker.HoldPointChange(reading));
        Assert.Null(tracker.HoldPointChange(TaxiRouteReading.None));          // absent: no event, and not a change
        Assert.Null(tracker.HoldPointChange(reading));
        Assert.NotNull(tracker.HoldPointChange(reading with { HoldPoint = new TaxiHoldPoint(40.52, 22.97, null) }));
    }

    [Fact]
    public void NothingButTheTaxiFields_LeavesTheReader_NeverTheApiKey()
    {
        var reading = Read(FlightJson);
        var written = JsonSerializer.Serialize(reading)
            + JsonSerializer.Serialize(TaxiRouteReader.ToEvent(reading, "Terminal 2 Gate 10B", "04R", "TaxiOut"))
            + JsonSerializer.Serialize(new TaxiRouteTracker().HoldPointChange(reading));

        Assert.DoesNotContain("SECRET", written, StringComparison.Ordinal);
        Assert.DoesNotContain("api", written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Finnair", written, StringComparison.Ordinal);       // the callsign is not a taxi field
        Assert.DoesNotContain("si_orb", written, StringComparison.Ordinal);        // nor taxi_object
    }

    // The event is built in SayIntentionsService.RecordTaxiRoute from the reading, the gate and
    // the runway - the method never touches the FlightContext record, which carries the API key.
    [Fact]
    public void TheRecordingMethod_TakesTheTaxiFields_NotTheFlightContext()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Speech", "SayIntentions", "SayIntentionsService.cs"));
        var start = source.IndexOf("private void RecordTaxiRoute(", StringComparison.Ordinal);
        var end = source.IndexOf("private void PollFlightJson()", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var method = source[start..end];

        Assert.StartsWith("private void RecordTaxiRoute(TaxiRouteReading taxi, string? gate, string? departureRunway)", method);
        Assert.DoesNotContain("ApiKey", method, StringComparison.Ordinal);
        Assert.DoesNotContain("FlightContext", method, StringComparison.Ordinal);
        Assert.DoesNotContain("_flight", method.Replace("_flightPhase", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root not found");
    }
}
