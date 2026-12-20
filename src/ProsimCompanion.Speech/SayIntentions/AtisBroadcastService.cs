using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Callouts;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>What the FO says about a new ATIS letter. Pure.</summary>
public static class AtisBroadcastCall
{
    /// <summary>"Information Kilo is now current, QNH niner niner one." — and, when the
    /// captain's altimeter is on a QNH that is not the broadcast's, "Our altimeter shows one
    /// zero one three." The digits come from the shared phraseology table
    /// (<see cref="Aviation.ToDigits"/>).</summary>
    /// <param name="letter">The new letter ("K").</param>
    /// <param name="qnhHpa">The broadcast's QNH; null when it gave none.</param>
    /// <param name="altimeterHpa">The captain's baro setting in hPa; null when it is not known,
    /// in inches, or on STD (above the transition altitude the QNH is not set).</param>
    public static string Compose(string letter, int? qnhHpa, int? altimeterHpa)
    {
        ArgumentNullException.ThrowIfNull(letter);
        var word = Core.Speech.NatoPhonetics.Letter(letter) ?? letter;
        var text = $"Information {word} is now current";
        if (qnhHpa is not { } qnh)
        {
            return text + ".";
        }

        text += $", QNH {Digits(qnh)}.";
        if (altimeterHpa is { } set && set != qnh)
        {
            text += $" Our altimeter shows {Digits(set)}.";
        }

        return text;
    }

    private static string Digits(int value) => Aviation.ToDigits(value.ToString(CultureInfo.InvariantCulture));
}

/// <summary>
/// ATIS changes reach the board, the FO and the check-in at once (EFHK–LGTS 2026-12-11:
/// "information Kilo is now current. QNH 991." at 02:25:09Z, on the board at the interval
/// refresh 02:29:19Z; Lima 02:55:29Z → 02:59:20Z). Every ATC line is read for the broadcast
/// (<see cref="AtisBroadcastParser"/>); a new letter goes into <see cref="AtisBroadcastStore"/>
/// (which lays it over every observation), the SayIntentions weather cache is marked stale so
/// the next refresh fetches past its TTL, and the hero cards are probed again. The station is
/// the one whose frequency we are on: the destination once airborne, the local station on the
/// ground. The FO's own call is <c>sop.monitoring.destinationWeather.announceAtisBroadcast</c>
/// (off by default), once per change.
/// </summary>
public sealed class AtisBroadcastService : Core.Hosting.IStartupModule, IDisposable
{
    /// <summary>An ATIS notice that was not spoken: the crew was busy with the landing
    /// (rc.21, DC). Fields: icao, reason, notice, text.</summary>
    public const string NoticeDroppedEvent = "atis.notice-dropped";

    private readonly AtisBroadcastStore _broadcasts;
    private readonly HeroWeatherStore _cards;
    private readonly WeatherStore _stationWeather;
    private readonly IOptionsMonitor<SopOptions> _sop;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<AtisBroadcastService> _logger;
    private readonly SayIntentionsFrequencyMonitor? _monitor;
    private readonly HeroWeatherService? _hero;
    private readonly IFlightDataSource? _flightData;
    private readonly ISpeechArbiter? _arbiter;
    private readonly OfpStore? _ofp;
    private readonly LandingClearanceWatch? _landing;
    private readonly IDataRefSubscription<bool>? _captainStd;
    private readonly IDataRefSubscription<double>? _captainHpa;
    private readonly IDataRefSubscription<int>? _captainMode;

    public AtisBroadcastService(
        AtisBroadcastStore broadcasts,
        HeroWeatherStore cards,
        WeatherStore stationWeather,
        IOptionsMonitor<SopOptions> sop,
        IOptionsMonitor<SpeechOptions> speech,
        JsonlEventLog eventLog,
        ILogger<AtisBroadcastService> logger,
        SayIntentionsFrequencyMonitor? monitor = null,
        HeroWeatherService? hero = null,
        IFlightDataSource? flightData = null,
        ISpeechArbiter? arbiter = null,
        IProsimDataRefs? dataRefs = null,
        OfpStore? ofp = null,
        LandingClearanceWatch? landing = null)
    {
        _landing = landing;
        ArgumentNullException.ThrowIfNull(broadcasts);
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(stationWeather);
        ArgumentNullException.ThrowIfNull(sop);
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _broadcasts = broadcasts;
        _cards = cards;
        _stationWeather = stationWeather;
        _sop = sop;
        _eventLog = eventLog;
        _logger = logger;
        _monitor = monitor;
        _hero = hero;
        _flightData = flightData;
        _arbiter = arbiter;
        _ofp = ofp;
        if (dataRefs is not null)
        {
            // The captain's side as seated, read once (a seat change needs a restart, as for the FO's side).
            var rightSeat = PilotSeatMap.HumanIsRightSeat(speech.CurrentValue);
            _captainStd = dataRefs.Subscribe(PilotSeatMap.Map(ProsimDataRefNames.Efis1BaroStdGate, rightSeat));
            _captainHpa = dataRefs.Subscribe(PilotSeatMap.Map(ProsimDataRefNames.Efis1BaroHpa, rightSeat));
            _captainMode = dataRefs.Subscribe(PilotSeatMap.Map(new DataRef<int>(ProsimDataRefNames.Efis1BaroMode, DataRefTier.Normal, 1), rightSeat));
        }
    }

    public void Start()
    {
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved += OnAtcTransmission;
        }

        if (_ofp is not null)
        {
            _ofp.Changed += OnOfpChanged;
        }
    }

    public void Dispose()
    {
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved -= OnAtcTransmission;
        }

        if (_ofp is not null)
        {
            _ofp.Changed -= OnOfpChanged;
        }
    }

    // Another plan: other stations. A note for the old ones must not outlive them.
    private void OnOfpChanged(object? sender, EventArgs e) => _broadcasts.Clear();

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission transmission)
    {
        try
        {
            Observe(transmission.Text, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ATIS broadcast handling failed");
        }
    }

    /// <summary>One ATC line, clock supplied. Returns the change it made, or null when the
    /// line is no ATIS broadcast, the station is unknown or the letter is already held.</summary>
    public AtisBroadcastNote? Observe(string? atcText, DateTimeOffset nowUtc)
    {
        if (!AtisBroadcastParser.TryParse(atcText, out var letter, out var qnh))
        {
            return null;
        }

        var snapshot = _cards.Snapshot();
        var airborne = _flightData?.Sample()?.OnGround == false;
        var card = airborne && snapshot.Second.Role == WeatherCardRole.Destination && snapshot.Second.Icao.Length > 0
            ? snapshot.Second
            : snapshot.Local;
        if (card.Icao.Length == 0)
        {
            _logger.LogDebug("ATIS broadcast {Letter} heard with no station to take it for", letter);
            return null;
        }

        var note = _broadcasts.Note(card.Icao, letter, qnh, card.Facts.AtisLetter, nowUtc);
        if (note is null)
        {
            return null;
        }

        _logger.LogInformation(
            "ATIS {Icao}: information {From} -> {To}, QNH {Qnh} (heard on the frequency)",
            note.Icao, note.From ?? "none", note.To, note.QnhHpa);
        _eventLog.Record("atis.changed", new { icao = note.Icao, from = note.From, to = note.To, qnh = note.QnhHpa, source = "atc-broadcast" });

        // Past the TTL: the cache is stale by the broadcast's own word. The cards probe again
        // now; the fetch itself keeps its debounce.
        _stationWeather.Update(s => s with { FetchedAtUtc = null });
        _hero?.RequestRefresh("ATIS broadcast");

        if (_sop.CurrentValue.Monitoring.DestinationWeather.AnnounceAtisBroadcast && _arbiter is not null)
        {
            var text = AtisBroadcastCall.Compose(note.To, note.QnhHpa, AltimeterHpa());
            // rc.21, DC: not after the landing clearance or below 1,000 ft. The board has the letter.
            if (airborne && _landing?.QuietReason() is { } quiet)
            {
                _logger.LogInformation("ATIS {Icao}: notice not spoken ({Reason})", note.Icao, quiet);
                _eventLog.Record(NoticeDroppedEvent, new { icao = note.Icao, reason = quiet, notice = "atc-broadcast", text });
                return note;
            }

            _eventLog.Record("atis.announced", new { icao = note.Icao, to = note.To, qnh = note.QnhHpa, text });
            _ = _arbiter.EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, Tag: "atis.changed"));
        }

        return note;
    }

    /// <summary>The captain's baro setting when it is a QNH in hectopascals; null on STD, in
    /// inches, or with no fresh value.</summary>
    private int? AltimeterHpa()
    {
        if (_captainHpa is null || _captainStd is null || _captainMode is null
            || _captainHpa.RawValue is null || _captainHpa.IsStale || _captainStd.Value || _captainMode.Value == 0)
        {
            return null;
        }

        var hpa = (int)Math.Round(_captainHpa.Value);
        return hpa is >= 900 and <= 1100 ? hpa : null;
    }
}
