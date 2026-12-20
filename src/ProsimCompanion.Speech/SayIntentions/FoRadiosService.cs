using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Radios;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// The FO works the radios (owner request 2026-10-25, <c>sayIntentions.foRadios.enabled</c>):
/// the SayIntentions copilot is held off (<c>SIAI_COPILOT</c> = 0, re-asserted every two
/// minutes because SI resets it per flight) and every ATC COM1 line the frequency monitor
/// raises is answered the copilot's way — <see cref="ReadbackComposer"/> for the read-back,
/// a COM1 tune through the Core <see cref="IRadioTuner"/> on a hand-off, then the
/// <see cref="CheckInComposer"/> call on the new frequency. Each transmission waits for a quiet
/// COM1 (<see cref="RadioClearGate"/>), is spoken locally in the FO voice when
/// <see cref="SayIntentionsOptions.FoSpeaksTransmission"/> is on (sayAs itself is silent on the
/// SI side — live check 2026-10-25) and goes to ATC through sayAs. "I have the radios" parks the
/// FO (<see cref="SetCaptainOwns"/>); the pilot then answers ATC himself. Transmissions are
/// serialised so a quick ATC pair never produces two overlapping calls.
/// </summary>
public sealed class FoRadiosService : Core.Hosting.IStartupModule, IDisposable
{
    private const int TickMs = 15_000;

    private readonly IOptionsMonitor<SayIntentionsOptions> _options;
    private readonly SayIntentionsFrequencyMonitor _monitor;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FoRadiosService> _logger;
    private readonly IRadioTuner? _tuner;
    private readonly FoHandoffTuneWindow? _handoffWindow;
    private readonly IFlightPhaseSource? _phase;
    private readonly IFlightDataSource? _flightData;
    private readonly ISimLocalTime? _localTime;
    private readonly Core.Speech.ISpokenText? _spokenText;
    private readonly RunwayLocator? _runways;
    private readonly IDepartureRunwaySource? _departureRunway;
    private readonly Core.Aircraft.Ofp.OfpStore? _ofp;
    private readonly Core.Weather.HeroWeatherStore? _weather;
    private readonly RadioClearGate _radioGate;
    private readonly AtcRadioWatch? _atcRadio;
    private readonly Com1TransmitGate _transmitGate;

    /// <summary>The COM1 transmit gate of this service; the composition test asks that the two
    /// services that transmit have the same one (rc.21, DO).</summary>
    internal Com1TransmitGate TransmitGate => _transmitGate;

    private readonly bool _ownsTransmitGate;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _state = new();

    private Timer? _timer;
    private bool _captainOwns;
    private string? _clearedLevel;
    // What the FO has read back about the approach in this arrival (2026-12-10) — the check-in
    // names it instead of the arrival route. Guarded by _state, reset with _clearedLevel.
    private ArrivalApproach _approach = ArrivalApproach.None;
    private readonly HoldSignal? _hold;
    private long _handoffSerial;
    private DateTimeOffset _copilotAssertedUtc = DateTimeOffset.MinValue;
    private bool _copilotSentThisFlight;
    private readonly ISimVars? _simVars;
    private IDataRefSubscription<double>? _copilotLvar;
    private FlightRadioContext _flight = new(false, null, null, null, null, null, null);
    private string? _departureGeometryFor;
    private RunwayGeometry? _departureGeometry;
    private int _geometryLookupBusy;
    private DateTimeOffset _lastAtcLineUtc = DateTimeOffset.MinValue;

    /// <summary>Floor between the hand-off read-back and the retune: the OLD station must hear
    /// "Contacting X on Y" (EHAM 2026-11-01: sayAs and retune in the same millisecond, the new
    /// station answered the read-back as our check-in, the FO then checked in again).</summary>
    internal static readonly TimeSpan HandoffTuneGrace = TimeSpan.FromSeconds(3);

    /// <summary>Longest the check-in waits for COM1 to read the new frequency.</summary>
    internal static readonly TimeSpan FrequencyWaitMax = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan FrequencyPoll = TimeSpan.FromMilliseconds(500);

    public FoRadiosService(
        IOptionsMonitor<SayIntentionsOptions> options,
        SayIntentionsFrequencyMonitor monitor,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<FoRadiosService> logger,
        IRadioTuner? tuner = null,
        IFlightPhaseSource? phase = null,
        IFlightDataSource? flightData = null,
        ISimLocalTime? localTime = null,
        ISimVars? simVars = null,
        Core.Speech.ISpokenText? spokenText = null,
        RunwayLocator? runways = null,
        IDepartureRunwaySource? departureRunway = null,
        Core.Aircraft.Ofp.OfpStore? ofp = null,
        Core.Weather.HeroWeatherStore? weather = null,
        FoHandoffTuneWindow? handoffWindow = null,
        HoldSignal? hold = null,
        AtcRadioWatch? atcRadio = null,
        Com1TransmitGate? transmitGate = null)
    {
        // The shared gate of the composition (rc.21, DO: the requests of SayIntentionsService
        // take the same one); with none (a test), a gate of its own.
        _ownsTransmitGate = transmitGate is null;
        _transmitGate = transmitGate ?? new Com1TransmitGate();
        _handoffWindow = handoffWindow;
        _hold = hold;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _monitor = monitor;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _weather = weather;
        _ofp = ofp;
        _tuner = tuner;
        _phase = phase;
        _flightData = flightData;
        _localTime = localTime;
        _spokenText = spokenText;
        _runways = runways;
        _departureRunway = departureRunway;
        _radioGate = new RadioClearGate(simVars, logger, () => monitor.LastAtcTextUtc, atcRadio);
        _atcRadio = atcRadio;
        _simVars = simVars;
    }

    /// <summary>The FO's read-back of this ATC line went out (2026-12-13): a line that must
    /// come after the read-back waits for it. Raised on the transmit path; a handler fault
    /// is logged and never stops the radios.</summary>
    internal event Action<string>? ReadbackTransmitted;

    private void RaiseReadbackTransmitted(string atcText)
    {
        try
        {
            ReadbackTransmitted?.Invoke(atcText);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FO radios: a read-back listener failed");
        }
    }

    /// <summary>True while the switch is on and the pillar is on.</summary>
    public bool IsActive
    {
        get
        {
            var o = _options.CurrentValue;
            return o.Enabled && o.FoRadios.Enabled;
        }
    }

    /// <summary>Who answers ATC: false = the FO (default), true = the captain ("I have the radios").</summary>
    public bool CaptainOwns
    {
        get
        {
            lock (_state)
            {
                return _captainOwns;
            }
        }
    }

    /// <summary>The pilot's voice override. The SI copilot stays off either way — with the
    /// captain owning, nobody reads back but the captain.</summary>
    public void SetCaptainOwns(bool captainOwns)
    {
        lock (_state)
        {
            _captainOwns = captainOwns;
        }

        _logger.LogInformation("FO radios: {Owner} answers ATC", captainOwns ? "the captain" : "the FO");
        _eventLog.Record("sayintentions.fo-radios", new { owner = captainOwns ? "captain" : "fo" });
    }

    public void Start()
    {
        _monitor.AtcTransmissionObserved += OnAtcTransmission;
        _timer = new Timer(_ => Tick(), null, 2000, TickMs);
    }

    public void Dispose()
    {
        _monitor.AtcTransmissionObserved -= OnAtcTransmission;
        _timer?.Dispose();
        _shutdown.Cancel();
        _radioGate.Dispose();
        _copilotLvar?.Dispose();
        if (_ownsTransmitGate)
        {
            _transmitGate.Dispose();
        }
        _shutdown.Dispose();
    }

    /// <summary>Re-reads flight.json and keeps the SI copilot off while the switch is on.</summary>
    private void Tick()
    {
        try
        {
            if (!IsActive)
            {
                _copilotSentThisFlight = false; // switched off: the next switch-on says it once again
                return;
            }

            var context = FlightJsonFile.TryReadRadioContext();
            if (context is not null)
            {
                lock (_state)
                {
                    if (!_flight.IsActive && context.IsActive)
                    {
                        _clearedLevel = null; // a new flight: the last clearance was the old one's
                        _approach = ArrivalApproach.None;
                    }

                    _flight = context;
                }

                if (!context.IsActive)
                {
                    _copilotSentThisFlight = false; // no flight: the next one starts with one "off"
                }
            }

            var apiKey = SayIntentionsFrequencyMonitor.ResolveSapiCredential(_options.CurrentValue);
            if (apiKey is null || context is not { IsActive: true })
            {
                return;
            }

            // The SI copilot is told "off" once per flight, and again only when SayIntentions
            // shows it back on (owner's rig 2026-11-14: the old two-minute re-assert made the
            // SayIntentions client play its two-note copilot tone every two minutes although
            // the copilot was already off — proven by switching this feature off).
            var now = DateTimeOffset.UtcNow;
            var copilot = CopilotLvar();
            var reason = CopilotOffRule.Decide(_copilotSentThisFlight, copilot, now - _copilotAssertedUtc);
            if (reason != CopilotOffReason.None)
            {
                _copilotAssertedUtc = now;
                _copilotSentThisFlight = true;
                var why = reason == CopilotOffReason.FlightStart ? "flight start" : "copilot back on";
                _logger.LogInformation("FO radios: SayIntentions copilot told off ({Reason}, L:SIAI_COPILOT read {Lvar})", why, copilot);
                _eventLog.Record("sayintentions.copilot-off", new { reason = why, lvar = copilot });
                _ = SapiClient.SetVarAsync(apiKey, "SIAI_COPILOT", "0", _logger, _shutdown.Token);
            }

            PrimeDepartureRunway(context);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FO radios tick failed");
        }
    }

    /// <summary>L:SIAI_COPILOT as the sim has it (1 = the SI copilot has the comms), or null
    /// with no SimConnect layer or a failed subscription — then only the once-per-flight
    /// "off" is sent.</summary>
    private double? CopilotLvar()
    {
        if (_simVars is null)
        {
            return null;
        }

        try
        {
            _copilotLvar ??= _simVars.Subscribe(SayIntentionsLvarNames.Copilot);
            return _copilotLvar.Value;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FO radios: L:SIAI_COPILOT not readable");
            return null;
        }
    }

    /// <summary>Resolves the departure runway's geometry once per (airport, runway) while on
    /// the ground, so the Tower check-in can say "at the holding point" (owner report
    /// 2026-11-01). The FMS runway source names the airport; flight.json names only the
    /// runway, so without the FMS the distance stays unknown and the old wording holds.</summary>
    private void PrimeDepartureRunway(FlightRadioContext flight)
    {
        if (_runways is null || _phase?.Snapshot().Phase.IsAirborne() != false)
        {
            return;
        }

        string? icao = null, runway = null;
        if (_departureRunway?.Current() is { } live)
        {
            (icao, runway) = live;
        }
        else if (RunwayLocator.NormalizeIdent(flight.DepartureRunway) is { } ident)
        {
            runway = ident;
        }

        if (string.IsNullOrWhiteSpace(icao) || string.IsNullOrWhiteSpace(runway))
        {
            return;
        }

        var geometryId = icao + "/" + runway;
        lock (_state)
        {
            if (string.Equals(_departureGeometryFor, geometryId, StringComparison.Ordinal))
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _geometryLookupBusy, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var geometry = await _runways.FindAsync(icao, runway, _shutdown.Token).ConfigureAwait(false);
                lock (_state)
                {
                    _departureGeometryFor = geometryId;
                    _departureGeometry = geometry;
                }

                _logger.LogInformation("FO radios: departure runway {Airport}/{Runway} geometry {Outcome} (for the holding-point check-in)",
                    icao, runway, geometry is null ? "unknown" : "from " + geometry.Source);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "FO radios: departure runway lookup failed");
            }
            finally
            {
                Interlocked.Exchange(ref _geometryLookupBusy, 0);
            }
        });
    }

    /// <summary>Distance from the aircraft to the departure runway strip, null while the
    /// geometry or the position is unknown.</summary>
    private double? DistanceToDepartureRunwayNm()
    {
        RunwayGeometry? geometry;
        lock (_state)
        {
            geometry = _departureGeometry;
        }

        var position = _phase?.Snapshot().Data?.Position;
        return geometry is not null && position is { } p ? geometry.DistanceToRunwayNm(p) : null;
    }

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission tx)
    {
        try
        {
            if (!IsActive)
            {
                return;
            }

            FlightRadioContext flight;
            bool captainOwns;
            lock (_state)
            {
                flight = _flight;
                captainOwns = _captainOwns;
                if (!ReadbackComposer.IsBroadcast(tx.Text))
                {
                    _lastAtcLineUtc = DateTimeOffset.UtcNow; // ATC spoke to us (the check-in rule reads it)
                }

                if (ClearedLevelParser.Parse(tx.Text) is { } cleared)
                {
                    _clearedLevel = cleared;
                }
            }

            if (captainOwns)
            {
                _logger.LogInformation("FO radios: the captain has the radios — \"{Atc}\" left to them", tx.Text);
                RecordDrop(tx.Text, "the captain has the radios");
                return;
            }

            var readback = ReadbackComposer.Compose(tx.Text, flight.Callsign, tx.Station, OurAtisLetter(), RadioSpeech.Style(_options.CurrentValue.Phraseology), ProcedureWords(flight));
            if (readback is null)
            {
                // Same shape as a transmitted read-back (probe si-fo-radios reads payload.* and
                // spoken/sent on every event; the flat form failed it on 2026-10-31).
                _eventLog.Record("sayintentions.readback", new
                {
                    payload = new { atc = tx.Text, kind = "none", transmit = "" },
                    spoken = "",
                    radioWaitMs = 0,
                    radioBusyAtTx = false,
                    sent = false,
                });
                return;
            }

            // A heading or an approach clearance the FO reads back in the descent or on the
            // approach is remembered for the next check-in. A heading on the way out is not.
            var arrivalPhase = _phase?.Snapshot().Phase;

            // A hold, or the clearance to leave it, heard in the air: the cabin's "ready for
            // landing" report comes again after the hold (2026-12-10 EFHK, LAKUT).
            if (arrivalPhase is null or FlightPhase.Cruise or FlightPhase.Descent or FlightPhase.Approach)
            {
                _hold?.Raise(HoldClearance.Classify(tx.Text));
            }

            if (readback.Kind == ReadbackKind.Readback
                && arrivalPhase is null or FlightPhase.Descent or FlightPhase.Approach)
            {
                lock (_state)
                {
                    _approach = _approach.After(tx.Text);
                }
            }

            _ = RespondAsync(tx, readback, flight);
        }
        catch (Exception ex)
        {
            // Every silent path here cost a whole departure's read-backs once (EHAM 2026-11-01,
            // 15:13–15:25 local: push, taxi, tower, takeoff all unanswered, nothing logged).
            _logger.LogWarning(ex, "FO radios: ATC line handling failed for \"{Atc}\"", tx.Text);
            RecordDrop(tx.Text, "handler error: " + ex.GetType().Name);
        }
    }

    /// <summary>A COM1 ATC line the FO did not answer, and why — same shape as a read-back
    /// event so the probe's required-fields block holds (kind "dropped").</summary>
    private void RecordDrop(string atc, string reason)
    {
        _eventLog.Record("sayintentions.readback", new
        {
            payload = new { atc, kind = "dropped", transmit = "" },
            spoken = "",
            radioWaitMs = 0,
            radioBusyAtTx = false,
            sent = false,
            reason,
        });
    }

    private async Task RespondAsync(SayIntentionsFrequencyMonitor.AtcTransmission tx, Readback readback, FlightRadioContext flight)
    {
        var options = _options.CurrentValue;
        var apiKey = SayIntentionsFrequencyMonitor.ResolveSapiCredential(options);
        if (apiKey is null)
        {
            _logger.LogWarning("FO radios: no SayIntentions API key at hand — \"{Atc}\" not read back", tx.Text);
            RecordDrop(tx.Text, "no API key");
            return;
        }

        long serial;
        lock (_state)
        {
            serial = readback.Kind == ReadbackKind.Handoff ? ++_handoffSerial : _handoffSerial;
        }

        var lease = await _transmitGate.EnterAsync("read-back", _shutdown.Token).ConfigureAwait(false);

        // From the read-back to the end of this hand-off the FO changes COM1 itself: the
        // wrong-frequency question must not ask about it (2026-11-16). Opened before the
        // read-back goes out — the assignment has already changed by now.
        var handoffOpen = readback.Kind == ReadbackKind.Handoff && readback.HandoffKhz is not null;
        if (handoffOpen)
        {
            _handoffWindow?.Begin();
        }

        try
        {
            await TransmitAsync(apiKey, readback, options, "sayintentions.readback", new
            {
                atc = tx.Text,
                kind = readback.Kind.ToString().ToLowerInvariant(),
                transmit = readback.Transmit,
            }).ConfigureAwait(false);
            RaiseReadbackTransmitted(tx.Text);

            if (readback.Kind != ReadbackKind.Handoff || readback.HandoffKhz is not { } khz)
            {
                return;
            }


            // The gate serialises TRANSMISSIONS, not the hand-off's waits: holding it through
            // the frequency-clear wait, the tune and the COM1 wait queued every later read-back
            // behind one hand-off for up to ~64 s (review 2026-11-05). Released here; taken
            // again only around the check-in's own transmission.
            lease.Dispose();

            // The OLD station must hear "Contacting X on Y" before COM1 changes (EHAM 2026-11-01:
            // the sayAs and the retune were logged in the same millisecond; SayIntentions
            // processed the text after the change and the NEW station answered the read-back as
            // our first call — "Schiphol Departure, climb altitude 6,000" two seconds after
            // "Contacting Schiphol Departure…" — and the FO then checked in a second time). Wait
            // for the frequency to go quiet (our own words, ATC's goodbye), never less than the grace.
            var readBackAt = DateTimeOffset.UtcNow;
            await _radioGate.WaitForClearAsync(_shutdown.Token).ConfigureAwait(false);
            var grace = HandoffTuneGrace - (DateTimeOffset.UtcNow - readBackAt);
            if (grace > TimeSpan.Zero)
            {
                await Task.Delay(grace, _shutdown.Token).ConfigureAwait(false);
            }

            if (options.FoRadios.TuneOnHandoff && _tuner is not null)
            {
                // Not while a request of SayIntentionsService is on COM1 (rc.21, DO).
                var tuneLease = await _transmitGate.EnterAsync("handoff-tune", _shutdown.Token).ConfigureAwait(false);
                RadioTuneOutcome outcome;
                try
                {
                    outcome = await _tuner.TuneCom1Async(khz, "handoff", _shutdown.Token).ConfigureAwait(false);
                }
                finally
                {
                    tuneLease.Dispose();
                }
                if (outcome is not RadioTuneOutcome.Tuned)
                {
                    await _arbiter.EnqueueAsync(new SpeechRequest(
                        $"Could not tune {Callouts.Aviation.ToDigits(RadioFrequency.Format(khz))}, Captain — the radios are yours.",
                        SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(20), Tag: "sayintentions.tx")).ConfigureAwait(false);
                    return;
                }
            }

            var tunedAt = DateTimeOffset.UtcNow;
            if (!options.FoRadios.CheckIn)
            {
                return;
            }

            // The check-in goes out on the new frequency only: COM1 must read it first (the
            // captain tunes by hand when the auto-tune is off), then the configured pause.
            if (!await WaitForCom1Async(khz, _shutdown.Token).ConfigureAwait(false))
            {
                SkipCheckIn(readback, khz, $"COM1 is not on {RadioFrequency.Format(khz)} after {FrequencyWaitMax.TotalSeconds:0} s");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.FoRadios.CheckInDelaySeconds, 3, 30)), _shutdown.Token).ConfigureAwait(false);
            DateTimeOffset lastAtcLine;
            lock (_state)
            {
                if (_captainOwns || serial != _handoffSerial)
                {
                    return; // the pilot took the radios, or ATC handed us on again meanwhile
                }

                lastAtcLine = _lastAtcLineUtc;
            }

            // The new station already spoke to us (it took an instruction, or the read-back, as
            // our first call): a second "good afternoon" would only repeat ourselves.
            if (lastAtcLine > tunedAt)
            {
                SkipCheckIn(readback, khz, "ATC already answered us on the new frequency");
                return;
            }

            var checkIn = CheckInComposer.Compose(BuildCheckInContext(flight));
            if (checkIn is null)
            {
                return;
            }

            lease = await _transmitGate.EnterAsync("check-in", _shutdown.Token).ConfigureAwait(false);
            await TransmitAsync(apiKey, checkIn, options, "sayintentions.checkin", new
            {
                station = readback.HandoffStation,
                khz,
                transmit = checkIn.Transmit,
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FO radios: transmission failed");
        }
        finally
        {
            if (handoffOpen)
            {
                _handoffWindow?.End(DateTimeOffset.UtcNow);
            }

            lease.Dispose(); // nothing when it was given back already
        }
    }

    /// <summary>True once COM1 active reads <paramref name="khz"/> (within the channel
    /// tolerance), false after <see cref="FrequencyWaitMax"/>. Without a readable COM1 (no
    /// ProSim) the answer is true at once — nothing to wait for, the old timing holds.</summary>
    private async Task<bool> WaitForCom1Async(int khz, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        while (true)
        {
            var active = _tuner?.ActiveKhz;
            if (active is null || Math.Abs(active.Value - khz) <= FrequencyWatchCore.ToleranceKhz)
            {
                return true;
            }

            if (DateTimeOffset.UtcNow - started >= FrequencyWaitMax)
            {
                return false;
            }

            await Task.Delay(FrequencyPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private void SkipCheckIn(Readback readback, int khz, string reason)
    {
        _logger.LogInformation("FO radios: check-in on {Station} skipped — {Reason}", readback.HandoffStation, reason);
        _eventLog.Record("sayintentions.checkin", new
        {
            payload = new { station = readback.HandoffStation, khz, transmit = "" },
            spoken = "",
            radioWaitMs = 0,
            radioBusyAtTx = false,
            sent = false,
            reason,
        });
    }

    /// <summary>Quiet COM1 → the FO voice (awaited, so ATC reacts after the words) → sayAs.</summary>
    private async Task TransmitAsync(string apiKey, Readback line, SayIntentionsOptions options, string eventType, object payload)
    {
        // A read-back answers a text that can be ahead of ATC's audio: with the option on the
        // gate first waits for that audio to start (2026-12-19).
        var answersAtcText = options.WaitForAtcBeforeSpeaking && eventType == "sayintentions.readback";
        var gate = await _radioGate.WaitForClearAsync(answersAtcText, _shutdown.Token).ConfigureAwait(false);
        var (waited, busy) = (gate.Waited, gate.TimedOut);
        if (options.FoSpeaksTransmission)
        {
            await _arbiter.EnqueueAsync(new SpeechRequest(
                line.Spoken, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(30), Tag: "sayintentions.tx")).ConfigureAwait(false);
        }

        var sent = await SapiClient.SayAsAsync(apiKey, line.Transmit, _logger, _shutdown.Token).ConfigureAwait(false);
        // What ATC says next is its answer to this call (rc.21, DA).
        _atcRadio?.NoteOwnTransmission();
        _logger.LogInformation("FO radios {Kind}: \"{Transmit}\" (radio wait {WaitMs} ms, busy {Busy}, sent {Sent})",
            eventType, line.Transmit, (int)waited.TotalMilliseconds, busy, sent);
        _eventLog.Record(eventType, new
        {
            payload,
            spoken = line.Spoken,
            radioWaitMs = (int)waited.TotalMilliseconds,
            radioBusyAtTx = busy,
            sent,
            // What the gate read (2026-12-19, telemetry only).
            receivingAtGateStart = gate.ReceivingAtStart,
            receivingStale = gate.Unreadable,
            msSinceAtcText = gate.MsSinceAtcText,
            gateWaitedForEdge = gate.WaitedForEdge,
            gatePreWait = gate.PreWait,
        });
    }

    private CheckInContext BuildCheckInContext(FlightRadioContext flight)
    {
        var view = _phase?.Snapshot();
        var data = _flightData?.Sample();
        var phase = view?.Phase ?? FlightPhase.Unknown;
        var onGround = data?.OnGround ?? !phase.IsAirborne();
        string? cleared;
        ArrivalApproach approach;
        lock (_state)
        {
            cleared = _clearedLevel;
            approach = _approach;
        }

        return new CheckInContext(
            Approach: approach.CheckInPhrase(flight.ArrivalRunway),
            Greeting: Core.Aircraft.TimeOfDayGreeting.Greeting(_localTime?.LocalTimeOfDay),
            Callsign: flight.Callsign ?? "",
            Phase: phase,
            OnGround: onGround,
            AltitudeFt: data?.SpokenAltitudeFt ?? 0, // the pilot's PFD (issue #198), not the true altitude
            ClearedLevel: cleared,
            Sid: flight.Sid,
            Star: flight.Star,
            DepartureRunway: flight.DepartureRunway,
            ArrivalRunway: flight.ArrivalRunway,
            Gate: flight.Gate,
            DistanceToDepartureRunwayNm: onGround ? DistanceToDepartureRunwayNm() : null,
            GroundSpeedKt: data?.GroundSpeedKt ?? 0,
            VerticalSpeedFpm: data is null || onGround ? null : data.VerticalSpeedFpm,
            HoldingPointDistanceNm: Math.Max(0.05, _options.CurrentValue.CommsHandover.HoldingPointDistanceNm),
            Style: RadioSpeech.Style(_options.CurrentValue.Phraseology),
            // The crew's names for the procedures (2026-10-29) — flight.json names no airport,
            // so the OFP navlog tier answers and the DFD tier only when the ident is unique.
            // The airport pins the fix-name lookup to its region (issue #202: without it the
            // DFD named the EHAM STAR REDF1A "Redfern Railway Station" from an Australian row).
            SidSpoken: flight.Sid is { Length: > 0 } ? _spokenText?.Procedure(flight.Sid, _ofp?.Current?.OriginIcao) : null,
            StarSpoken: flight.Star is { Length: > 0 } ? _spokenText?.Procedure(flight.Star, _ofp?.Current?.DestinationIcao) : null);
    }

    /// <summary>The crew's words for the procedures ATC can name in a line (2026-12-12): the
    /// flight's SID and STAR as the check-in says them, and the shared procedure speech for
    /// another identifier - a departure is looked up at the origin, an arrival at the
    /// destination (issue #202: the airport pins the fix-name lookup to its region). Null
    /// without the spoken-text service: the read-back is spoken as before.</summary>
    private SpokenProcedures? ProcedureWords(FlightRadioContext flight)
    {
        if (_spokenText is not { } spoken)
        {
            return null;
        }

        var origin = _ofp?.Current?.OriginIcao;
        var destination = _ofp?.Current?.DestinationIcao;
        return new SpokenProcedures(
            flight.Sid,
            flight.Sid is { Length: > 0 } ? spoken.Procedure(flight.Sid, origin) : null,
            flight.Star,
            flight.Star is { Length: > 0 } ? spoken.Procedure(flight.Star, destination) : null,
            (identifier, arrival) => spoken.Procedure(identifier, arrival ? destination : origin));
    }

    /// <summary>The ATIS letter we hold for the airport ATC is asking about: the destination's
    /// card once airborne, the local card on the ground. Null when no card has one.</summary>
    private string? OurAtisLetter()
    {
        if (_weather is null)
        {
            return null;
        }

        var snapshot = _weather.Snapshot();
        var airborne = _flightData?.Sample()?.OnGround == false;
        var card = airborne && snapshot.Second.Role == Core.Weather.WeatherCardRole.Destination ? snapshot.Second : snapshot.Local;
        return card.Status == Core.Weather.WxProbeStatus.Found ? card.Facts.AtisLetter : null;
    }
}
