using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Airports.Extras;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Diagnostics;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Briefings;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The airport-extras hook (2026-12-13, briefing.airportExtrasEnabled): one GET to a
/// service the user runs, and at most two notes after a briefing. The airport and the
/// example service address are made up.</summary>
public sealed class AirportExtrasTests : IDisposable
{
    private const string Token = "s3cret-token-value";
    private const string TwoNotes = """
        { "version": 1, "items": [
          { "kind": "expectedRoute", "text": "Stand 10B normally taxis via D, A4 and A.", "spoken": "Stand ten Bravo normally taxis via Delta, Alpha four and Alpha", "source": "my notes" },
          { "kind": "note", "text": "Hold short of runway 28 is far back." }
        ] }
        """;

    private readonly BriefingOptions _options = new()
    {
        AirportExtrasEnabled = true,
        AirportExtrasBaseUrl = "http://localhost:8765",
        AirportExtrasToken = Token,
    };

    private readonly Handler _handler = new();
    private readonly CapturingLogger<AirportExtrasClient> _log = new();
    private readonly FakePhaseSource _phase = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly AirportExtrasClient _client;
    private readonly AirportExtrasBriefing _briefing;

    public AirportExtrasTests()
    {
        _client = new AirportExtrasClient(_log, _handler);
        _phase.SetPhase(FlightPhase.Departure);
        _briefing = new AirportExtrasBriefing(
            SpeechTestSupport.BriefingMonitor(_options), _client, _eventLog, NullLogger<AirportExtrasBriefing>.Instance, _phase);
    }

    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static BriefingFacts Facts(bool departure = true, string? airport = "LGTS", string? runway = "34")
        => new(departure, airport, runway, null, null, null, NavDataFacts.None, null, null, null, null, null, null, null);

    private List<JsonElement> Events()
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == AirportExtrasBriefing.Event)
            .Select(e => e.GetProperty("payload"))];
    }

    // ---- off ----

    [Fact]
    public async Task Off_ByDefault_NoCall_NoLine_NoEvent()
    {
        Assert.False(new BriefingOptions().AirportExtrasEnabled);
        Assert.Equal("", new BriefingOptions().AirportExtrasBaseUrl);
        Assert.Equal(2, new BriefingOptions().AirportExtrasTimeoutSeconds);
        _options.AirportExtrasEnabled = false;

        Assert.Empty(await _briefing.LinesAsync(Facts()));
        Assert.Empty(await _briefing.LinesAsync(Facts(departure: false, airport: "EFHK", runway: "04L")));

        Assert.Empty(_handler.Requests);
        Assert.Empty(Events());
    }

    // ---- the request ----

    [Fact]
    public async Task TheRequest_CarriesOnlyTheAirportTheDirectionTheRunwayAndTheBearerToken()
    {
        _handler.Body = TwoNotes;

        await _briefing.LinesAsync(Facts());

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("http://localhost:8765/v1/airport/LGTS?direction=departure&runway=34", request.Uri);
        Assert.Equal("Bearer " + Token, request.Authorization);
        Assert.Null(request.Body);
        // Nothing else of the flight: the only headers are the three below.
        Assert.Equal(["Accept", "Authorization", "User-Agent"], request.Headers.Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.Equal("ProsimCompanion", request.Headers.Single(h => h.Name == "User-Agent").Value);
        Assert.Equal("application/json", request.Headers.Single(h => h.Name == "Accept").Value);
    }

    [Theory]
    [InlineData("http://localhost:8765/", "EFHK", false, "04L", "Terminal 2 Gate 26", "http://localhost:8765/v1/airport/EFHK?direction=arrival&runway=04L&stand=26")]
    [InlineData("https://notes.example/api", "lgts", true, "RW34", "Stand 10B", "https://notes.example/api/v1/airport/LGTS?direction=departure&runway=34&stand=10B")]
    [InlineData("http://192.0.2.5:9000", "EGLL", true, "9R", "546R", "http://192.0.2.5:9000/v1/airport/EGLL?direction=departure&runway=09R&stand=546R")]
    [InlineData("http://localhost:8765", "EGLL", true, null, null, "http://localhost:8765/v1/airport/EGLL?direction=departure")]
    [InlineData("http://localhost:8765", "EGLL", true, "north&x=1", "a/b?c=d&e", "http://localhost:8765/v1/airport/EGLL?direction=departure&stand=ABCDE")]
    public void TheAddress(string baseUrl, string icao, bool departure, string? runway, string? stand, string expected)
        => Assert.Equal(expected, AirportExtrasClient.BuildUri(baseUrl, new AirportExtrasRequest(icao, departure, runway, stand))!.AbsoluteUri);

    [Theory]
    [InlineData("", "LGTS")]
    [InlineData("localhost:8765", "LGTS")]
    [InlineData("ftp://localhost", "LGTS")]
    [InlineData("http://user:pass@localhost", "LGTS")]
    [InlineData("http://localhost:8765", "LG")]
    [InlineData("http://localhost:8765", "../x")]
    [InlineData("http://localhost:8765", "LGTS?a=1")]
    public void NoAddress_ForABadBaseOrABadAirport(string baseUrl, string icao)
        => Assert.Null(AirportExtrasClient.BuildUri(baseUrl, new AirportExtrasRequest(icao, true)));

    [Fact]
    public async Task NoToken_NoAuthorizationHeader_AndNoAddress_NoCall()
    {
        _handler.Body = TwoNotes;
        _options.AirportExtrasToken = "";
        await _briefing.LinesAsync(Facts());
        Assert.Null(Assert.Single(_handler.Requests).Authorization);

        _options.AirportExtrasBaseUrl = " ";
        Assert.Empty(await _briefing.LinesAsync(Facts()));
        Assert.Single(_handler.Requests);
        Assert.Equal("no-url", Events()[^1].GetProperty("status").GetString());
    }

    // ---- the answer ----

    [Fact]
    public async Task TwoNotes_AreSaidAfterThePrefix_AsOneLine_AndTheEventHasNoTexts()
    {
        _handler.Body = TwoNotes;

        var line = Assert.Single(await _briefing.LinesAsync(Facts()));

        Assert.Equal(
            "From your airport notes: Stand ten Bravo normally taxis via Delta, Alpha four and Alpha. Hold short of runway 28 is far back.",
            line);
        var logged = Assert.Single(Events());
        Assert.Equal(["direction", "icao", "status", "items", "ms"], logged.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("departure", "LGTS", "ok", 2), (
            logged.GetProperty("direction").GetString(), logged.GetProperty("icao").GetString(),
            logged.GetProperty("status").GetString(), logged.GetProperty("items").GetInt32()));
    }

    [Fact]
    public void AtMostTwoItems_TheFirstTwoThatAreUsable()
    {
        var long201 = new string('a', 201);
        var json = $$"""
            { "version": 1, "items": [
              { "kind": "advert", "text": "Buy now" },
              { "kind": "note" },
              { "kind": "note", "text": "{{long201}}" },
              "not an object",
              { "kind": "note", "text": "One." },
              { "kind": "expectedRoute", "spoken": "Two", "text": "ignored when spoken is there" },
              { "kind": "note", "text": "Three" }
            ] }
            """;

        var (status, items) = AirportExtrasClient.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal("ok", status);
        Assert.Equal(["One.", "Two"], items.Select(i => i.Spoken));
        Assert.Equal(["From your airport notes: One. Two."], AirportExtrasBriefing.Lines(items));
    }

    [Theory]
    [InlineData("Taxi via <b>Alpha</b>", "Taxi via Alpha")]
    [InlineData("<speak>Hold <break time=\"5s\"/> short<prosody rate=\"x-slow\"> of 28</prosody></speak>", "Hold short of 28")]
    [InlineData("Line one\r\nline\ttwo\u0000\u0007", "Line one line two")]
    [InlineData("  many     spaces  ", "many spaces")]
    [InlineData("[[slnc 5000]] {x} `code` a|b #1 *bold* _i_ \\n", "slnc 5000 x code a b 1 bold i n")]
    [InlineData("5 < 6 & 7 > 2", "5 2")] // what stands between < and > is taken as a tag
    [InlineData("a > b & c", "a b c")]
    [InlineData("Zero​width‮override", "Zerowidthoverride")]
    [InlineData("Stand 10B: push facing east, Captain.", "Stand 10B: push facing east, Captain.")]
    public void OnlyPlainTextIsSaid(string text, string expected) => Assert.Equal(expected, AirportExtrasClient.Sanitize(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<script></script>")]
    [InlineData("...")]
    [InlineData("\u0001\u0002")]
    public void NothingLeft_TheItemIsDropped(string? text) => Assert.Null(AirportExtrasClient.Sanitize(text));

    [Fact]
    public void TwoHundredCharactersIsTheLimit_ALongerItemIsDropped_NotCut()
    {
        Assert.Equal(200, AirportExtrasClient.Sanitize(new string('a', 200))!.Length);
        Assert.Null(AirportExtrasClient.Sanitize(new string('a', 201)));
    }

    [Theory]
    [InlineData("not json", "bad-json")]
    [InlineData("", "bad-json")]
    [InlineData("[1, 2]", "bad-json")]
    [InlineData("{ \"items\": [] }", "bad-version")]
    [InlineData("{ \"version\": 2, \"items\": [ { \"kind\": \"note\", \"text\": \"x\" } ] }", "bad-version")]
    [InlineData("{ \"version\": \"1\", \"items\": [] }", "bad-version")]
    [InlineData("{ \"version\": 1 }", "ok")]
    [InlineData("{ \"version\": 1, \"items\": \"none\" }", "ok")]
    public async Task ABadAnswer_IsSilence_WithItsStatus(string body, string status)
    {
        _handler.Body = body;

        Assert.Empty(await _briefing.LinesAsync(Facts()));

        Assert.Equal(status, Assert.Single(Events()).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "http-404")]
    [InlineData(HttpStatusCode.Unauthorized, "http-401")]
    [InlineData(HttpStatusCode.InternalServerError, "http-500")]
    [InlineData(HttpStatusCode.NoContent, "http-204")]
    [InlineData(HttpStatusCode.Redirect, "http-302")]
    public async Task AnythingBut200_IsSilence(HttpStatusCode code, string status)
    {
        _handler.Body = TwoNotes;
        _handler.Status = code;

        Assert.Empty(await _briefing.LinesAsync(Facts()));

        Assert.Equal(status, Assert.Single(Events()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AServiceThatDoesNotAnswer_TheBriefingWaitsTheTimeoutAndNoLonger()
    {
        _handler.Hang = true;
        _options.AirportExtrasTimeoutSeconds = 1;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Empty(await _briefing.LinesAsync(Facts()));

        Assert.InRange(watch.ElapsedMilliseconds, 800, 4000);
        Assert.Equal("timeout", Assert.Single(Events()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AServiceThatIsNotThere_IsSilence_AndAnAnswerThatIsTooLarge()
    {
        _handler.Throw = true;
        Assert.Empty(await _briefing.LinesAsync(Facts()));

        _handler.Throw = false;
        _handler.Body = "{ \"version\": 1, \"items\": [], \"pad\": \"" + new string('x', AirportExtrasClient.MaxBytes) + "\" }";
        Assert.Empty(await _briefing.LinesAsync(Facts()));

        Assert.Equal(["error", "too-large"], Events().Select(e => e.GetProperty("status").GetString()));
    }

    // ---- when ----

    [Theory]
    [InlineData(FlightPhase.Unknown, true)]
    [InlineData(FlightPhase.Preflight, true)]
    [InlineData(FlightPhase.PushbackAndStart, true)]
    [InlineData(FlightPhase.TaxiOut, false)]
    [InlineData(FlightPhase.Cruise, false)]
    public async Task TheDepartureBriefing_OnlyBeforeTaxi(FlightPhase phase, bool asked)
    {
        _handler.Body = TwoNotes;
        _phase.SetPhase(phase);

        await _briefing.LinesAsync(Facts());

        Assert.Equal(asked ? 1 : 0, _handler.Requests.Count);
    }

    [Fact]
    public async Task TheArrivalBriefing_AsksForTheDestination_AndABriefingWithNoAirportAsksNothing()
    {
        _handler.Body = TwoNotes;
        _phase.SetPhase(FlightPhase.Descent);

        Assert.Single(await _briefing.LinesAsync(Facts(departure: false, airport: "EFHK", runway: "04L")));
        Assert.Empty(await _briefing.LinesAsync(Facts(departure: false, airport: null)));

        Assert.Equal("http://localhost:8765/v1/airport/EFHK?direction=arrival&runway=04L", Assert.Single(_handler.Requests).Uri);
    }

    // ---- the token stays a secret ----

    [Fact]
    public async Task TheTokenIsNeverLogged_NeverInAnEvent_AndIsAProtectedAndMaskedSetting()
    {
        _handler.Body = TwoNotes;
        await _briefing.LinesAsync(Facts());
        _handler.Status = HttpStatusCode.Unauthorized;
        await _briefing.LinesAsync(Facts());
        _handler.Throw = true;
        await _briefing.LinesAsync(Facts());

        Assert.Equal(3, _log.Lines.Count(l => l.Level == LogLevel.Information)); // one line per call
        Assert.DoesNotContain(_log.Lines, l => l.Text.Contains(Token, StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, l => l.Text.Contains("localhost", StringComparison.Ordinal));
        Assert.DoesNotContain(Events(), e => e.GetRawText().Contains(Token, StringComparison.Ordinal));

        Assert.Contains("briefing:airportExtrasToken", SecretProtector.SecretPaths);
        Assert.True(SettingsRedactor.IsSecretName("airportExtrasToken"));
    }

    private sealed record Seen(string Method, string Uri, string? Authorization, string? Body, IReadOnlyList<(string Name, string Value)> Headers);

    private sealed class Handler : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        public string Body { get; set; } = "{ \"version\": 1, \"items\": [] }";

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public bool Hang { get; set; }

        public bool Throw { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Seen(
                request.Method.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
                [.. request.Headers.Select(h => (h.Key, string.Join(",", h.Value)))]));
            if (Throw)
            {
                throw new HttpRequestException("connection refused");
            }

            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
            }
        }
    }
}
