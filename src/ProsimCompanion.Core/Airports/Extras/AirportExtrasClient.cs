using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace ProsimCompanion.Core.Airports.Extras;

/// <summary>What the app asks the user's own service about one airport. These four values
/// are everything that is sent: no callsign, route, time, name or flight-plan data.</summary>
/// <param name="Icao">Four letters or digits.</param>
/// <param name="Departure">True for "departure", false for "arrival".</param>
/// <param name="Runway">"34", "04L"; left out when unknown or not a runway.</param>
/// <param name="Stand">"10B", "546R"; left out when unknown.</param>
public sealed record AirportExtrasRequest(string Icao, bool Departure, string? Runway = null, string? Stand = null)
{
    public string Direction => Departure ? "departure" : "arrival";
}

/// <summary>One note from the service, already made safe to say.</summary>
/// <param name="Kind">"expectedRoute" or "note".</param>
/// <param name="Spoken">Plain text, at most <see cref="AirportExtrasClient.MaxChars"/> characters.</param>
public sealed record AirportExtrasItem(string Kind, string Spoken, string? Source);

/// <param name="Status">"ok", "no-url", "bad-request", "timeout", "http-NNN", "bad-json",
/// "bad-version", "too-large" or "error".</param>
public sealed record AirportExtrasResult(string Status, IReadOnlyList<AirportExtrasItem> Items, int Ms)
{
    public bool Ok => Status == "ok";
}

/// <summary>
/// The airport-extras hook (2026-12-13): one GET to a service the user runs himself, for
/// notes about an airport that the briefing then says. Contract: docs/integrations/
/// airport-extras.md. The request carries the airport, the direction, the runway and the
/// stand, and the bearer token - nothing else. Never throws; every failure is a status. The
/// token is never logged. Redirects are not followed (the token must not travel on).
/// </summary>
public sealed partial class AirportExtrasClient : IDisposable
{
    /// <summary>The response version this app reads.</summary>
    public const int Version = 1;

    /// <summary>At most this many items are used.</summary>
    public const int MaxItems = 2;

    /// <summary>An item longer than this, after cleaning, is dropped.</summary>
    public const int MaxChars = 200;

    /// <summary>A response larger than this is not read.</summary>
    public const int MaxBytes = 64 * 1024;

    private readonly HttpClient _http;
    private readonly ILogger<AirportExtrasClient> _logger;

    public AirportExtrasClient(ILogger<AirportExtrasClient> logger, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = System.Threading.Timeout.InfiniteTimeSpan; // each call has its own limit
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ProsimCompanion");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The request address; null when the base address or the airport is not usable.</summary>
    public static Uri? BuildUri(string? baseUrl, AirportExtrasRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var icao = request.Icao?.Trim().ToUpperInvariant() ?? "";
        if (!Icao().IsMatch(icao)
            || !Uri.TryCreate(baseUrl?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps)
            || root.UserInfo.Length > 0)
        {
            return null;
        }

        var query = new StringBuilder("direction=").Append(request.Direction);
        if (RunwayLocator.NormalizeIdent(request.Runway) is { } runway && Runway().IsMatch(runway))
        {
            query.Append("&runway=").Append(runway);
        }

        if (StandId(request.Stand) is { } stand)
        {
            query.Append("&stand=").Append(stand);
        }

        return new Uri(root, $"v1/airport/{icao}?{query}");
    }

    /// <summary>The stand as sent: the last word of the app's stand name, letters and digits
    /// only ("Terminal 2 Gate 10B" is "10B", "Stand 546R" is "546R"); null when nothing is left.</summary>
    public static string? StandId(string? stand)
    {
        var last = stand?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (last is null)
        {
            return null;
        }

        var id = new string([.. last.Where(char.IsAsciiLetterOrDigit)]).ToUpperInvariant();
        return id.Length is > 0 and <= 8 ? id : null;
    }

    /// <summary>Asks the service. Returns within <paramref name="timeoutSeconds"/> (1 to 10).</summary>
    public async Task<AirportExtrasResult> FetchAsync(
        AirportExtrasRequest request, string? baseUrl, string? token, int timeoutSeconds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var watch = Stopwatch.StartNew();
        AirportExtrasResult Done(string status, IReadOnlyList<AirportExtrasItem>? items = null)
        {
            var result = new AirportExtrasResult(status, items ?? [], (int)watch.ElapsedMilliseconds);

            // One line; never the token, never the address (a private host name is the user's).
            _logger.LogInformation(
                "Airport extras {Icao} {Direction}: {Status}, {Items} item(s), {Ms} ms",
                request.Icao, request.Direction, result.Status, result.Items.Count, result.Ms);
            return result;
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return Done("no-url");
        }

        if (BuildUri(baseUrl, request) is not { } uri)
        {
            return Done("bad-request");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 10)));
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(token))
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            }

            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode != 200)
            {
                return Done(FormattableString.Invariant($"http-{(int)response.StatusCode}"));
            }

            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                return Done("too-large");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[MaxBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token).ConfigureAwait(false)) > 0)
            {
                read += n;
            }

            if (read > MaxBytes)
            {
                return Done("too-large");
            }

            var (status, items) = Parse(buffer.AsSpan(0, read));
            return Done(status, items);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Done("timeout");
        }
        catch (OperationCanceledException)
        {
            return Done("timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or NotSupportedException)
        {
            _logger.LogDebug("Airport extras request failed: {Error}", ex.GetType().Name);
            return Done("error");
        }
    }

    /// <summary>Reads a v1 response: the first <see cref="MaxItems"/> items that are usable.
    /// Pure; never throws.</summary>
    public static (string Status, IReadOnlyList<AirportExtrasItem> Items) Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 8 });
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ("bad-json", []);
            }

            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != Version)
            {
                return ("bad-version", []);
            }

            var items = new List<AirportExtrasItem>();
            if (root.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (items.Count == MaxItems)
                    {
                        break;
                    }

                    if (item.ValueKind != JsonValueKind.Object
                        || Text(item, "kind") is not { } kind || kind is not ("expectedRoute" or "note")
                        || Sanitize(Text(item, "spoken") ?? Text(item, "text")) is not { } spoken)
                    {
                        continue;
                    }

                    items.Add(new AirportExtrasItem(kind, spoken, Sanitize(Text(item, "source"))));
                }
            }

            return ("ok", items);
        }
        catch (JsonException)
        {
            return ("bad-json", []);
        }
    }

    /// <summary>Plain text to say: markup and SSML tags, control characters and the characters
    /// a voice engine could read as markup are taken out, white space is one space. Null when
    /// nothing is left or the text is longer than <see cref="MaxChars"/> - the item is dropped,
    /// never cut (half a taxi instruction is worse than none).</summary>
    public static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = Tag().Replace(text, " ");
        var plain = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is '<' or '>' or '&' or '{' or '}' or '[' or ']' or '`' or '\\' or '|' or '^' or '~' or '*' or '_' or '#')
            {
                plain.Append(' ');
            }
            else if (!char.IsControl(c) && !char.IsSurrogate(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            {
                plain.Append(c);
            }
            else if (c is '\n' or '\r' or '\t')
            {
                plain.Append(' ');
            }
        }

        var clean = Spaces().Replace(plain.ToString(), " ").Trim();
        return clean.Length is > 0 and <= MaxChars && clean.Any(char.IsLetterOrDigit) ? clean : null;
    }

    private static string? Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^[A-Z0-9]{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex Icao();

    [GeneratedRegex(@"^\d{2}[LRC]?$", RegexOptions.CultureInvariant)]
    private static partial Regex Runway();

    [GeneratedRegex(@"<[^<>]{0,200}>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
