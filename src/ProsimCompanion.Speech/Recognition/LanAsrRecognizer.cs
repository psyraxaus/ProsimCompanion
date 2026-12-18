using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.Wave;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Recognition.Vad;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// LAN whisper recognizer (faster-whisper wrapper or whisper.cpp, per <c>speech.asrApi</c> —
/// the wire differences live in <see cref="AsrServerApi"/>): WaveInEvent capture at 16 kHz
/// mono PCM16, segmented into utterances by <see cref="UtteranceSegmenter"/> over a pluggable
/// frame classifier (<c>speech.vadEngine</c>: Silero VAD by default, the legacy RMS energy
/// gate as selectable fallback — it also engages automatically if Silero cannot initialise),
/// each segmented utterance POSTed as multipart "file" to the transcribe endpoint.
/// Transcribe-only: snapping
/// and gating live in the interpreter. Improvements over the predecessor: the configured input
/// device is actually honoured (matched on WaveIn product-name prefix), and grammar phrases
/// are sent for decoder biasing (hotwords / initial prompt).
/// </summary>
public sealed class LanAsrRecognizer : IVoiceRecognizer
{
    /// <summary>Legacy RMS-path segmentation (700 ms end-silence etc.) — deliberately NOT
    /// driven by the Vad* options, so the fallback behaves exactly like the proven
    /// predecessor gate regardless of Silero tuning.</summary>
    private static readonly SegmenterSettings RmsSegmenterSettings =
        new(Threshold: 0.5f, EndSilenceMs: 700, MinSpeechMs: 300, PreRollMs: 300, MaxUtteranceMs: 15_000);

    private const int SampleRate = 16_000;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly ILogger<LanAsrRecognizer> _logger;
    private readonly Core.EventLog.JsonlEventLog? _eventLog;
    private readonly object _gate = new();

    private WaveInEvent? _waveIn;
    private UtteranceSegmenter? _segmenter;
    private SileroVadClassifier? _silero;
    private bool _sileroFailed;
    private IReadOnlyList<string> _grammar = [];
    private int _serverFailureLogged;
    private int _droppedSegments;

    private readonly SelfEchoGuard _echoGuard = new();
    private readonly IDisposable? _speechStatusWatch;
    private readonly SpeechStatusStore? _speechStatus;
    private readonly IExpectedReplyProvider? _expectedReplies;
    private volatile IReadOnlyList<SelfEchoGuard.SpokenLine> _recentlySpoken = [];
    private bool _suppressing;
    private long _suppressedEpisodes;

    // Diagnostics VOICE page (ADR-0016): the ASR latency series, the end-to-end turn clock and
    // the mic/gate meter. All optional — a hand-built recognizer (tests) measures nothing.
    private readonly Core.Diagnostics.Metrics.LatencyTracker? _asrLatency;
    private readonly Core.Diagnostics.Metrics.VoiceTurnTracker? _turns;
    private readonly VoiceSignalStore? _signals;
    private string _vadEngine = "";
    private long _lastSignalPublishTicks;

    // Microphone telemetry (rc.19): the level once a minute and the no-input episode. The
    // meter is fed under the gate; the timer is made on the first StartListening.
    private readonly AsrInputMeter _inputMeter = new();
    private Timer? _inputMeterTimer;
    private string _inputDeviceName = "";

    /// <param name="eventLog">Session JSONL for per-utterance VAD diagnostics; null (tests,
    /// degraded mode) simply skips the records.</param>
    /// <param name="speechStatus">The arbiter's playing state and recent lines, for the
    /// self-echo guard; null (tests) leaves the mic open.</param>
    /// <param name="expectedReplies">What the FO is waiting to hear (issue #172) — those
    /// replies are never taken for the FO's own voice; null = no exemptions.</param>
    /// <param name="latency">Where the ASR round-trip is recorded; null measures nothing.</param>
    /// <param name="turns">The end-to-end turn clock (utterance end → first FO audio); null
    /// measures nothing.</param>
    /// <param name="signals">The mic meter / gate / last-utterance store; null publishes nothing.</param>
    public LanAsrRecognizer(
        IOptionsMonitor<SpeechOptions> options,
        ILogger<LanAsrRecognizer> logger,
        Core.EventLog.JsonlEventLog? eventLog = null,
        SpeechStatusStore? speechStatus = null,
        IExpectedReplyProvider? expectedReplies = null,
        Core.Diagnostics.Metrics.LatencyRegistry? latency = null,
        Core.Diagnostics.Metrics.VoiceTurnTracker? turns = null,
        VoiceSignalStore? signals = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _logger = logger;
        _eventLog = eventLog;
        _expectedReplies = expectedReplies;
        _speechStatus = speechStatus;
        _speechStatusWatch = speechStatus?.Observe(OnSpeechStatus);
        _asrLatency = latency?[Core.Diagnostics.Metrics.LatencyNames.Asr];
        _turns = turns;
        _signals = signals;
    }

    /// <summary>Arbiter state → the guard: NowPlaying is set from dequeue to the end of the
    /// last segment; the recent lines feed the text check WITH their own stamps — the window
    /// is applied at transcript time (issue #172), never here, because this runs only when the
    /// arbiter publishes and a quiet minute left the list a minute stale. Spoken / Segment
    /// outcomes (and the line playing now) are the ones that reached the playback device.</summary>
    private void OnSpeechStatus(SpeechStatusSnapshot snapshot)
    {
        var now = DateTimeOffset.UtcNow;
        _echoGuard.Update(snapshot.NowPlaying is not null, now);
        List<SelfEchoGuard.SpokenLine> recent = [];
        if (snapshot.NowPlaying is { Length: > 0 } playing)
        {
            recent.Add(new SelfEchoGuard.SpokenLine(playing, now, PlayedAloud: true, StillPlaying: true));
        }

        foreach (var line in snapshot.RecentUtterances)
        {
            if (line.Outcome is "Spoken" or "Segment")
            {
                recent.Add(new SelfEchoGuard.SpokenLine(line.Text, line.TimestampUtc, PlayedAloud: true));
            }
        }

        _recentlySpoken = recent;
    }

    public event EventHandler<RecognizedEventArgs>? Accepted;

    public event EventHandler<RecognizedEventArgs>? Rejected;

    public void SetGrammar(IReadOnlyList<string> phrases)
    {
        ArgumentNullException.ThrowIfNull(phrases);
        _grammar = [.. phrases.Where(p => p != NumberGrammar.Sentinel)];
    }

    /// <summary>Reality, not intent: true only while a capture device is actually open —
    /// the controller's reconcile reads this (issue #61).</summary>
    public bool IsListening
    {
        get
        {
            lock (_gate)
            {
                return _waveIn is not null;
            }
        }
    }

    public bool StartListening()
    {
        lock (_gate)
        {
            if (_waveIn is not null)
            {
                return true;
            }

            try
            {
                _waveIn = new WaveInEvent
                {
                    DeviceNumber = ResolveDevice(_options.CurrentValue.InputDevice),
                    WaveFormat = new WaveFormat(SampleRate, 16, 1),
                    BufferMilliseconds = 50,
                };
                _waveIn.DataAvailable += OnData;
                _segmenter = CreateSegmenter();
                _inputDeviceName = DeviceName(_waveIn.DeviceNumber);
                _waveIn.StartRecording();
                _inputMeterTimer ??= new Timer(_ => InputMeterTick(), null, InputMeterTickPeriod, InputMeterTickPeriod);
            }
            catch (Exception ex)
            {
                // Mic busy at app start is the COMMON case (issue #61) — Debug here; the
                // controller logs the once-per-episode Warning and retries with backoff
                // until the device frees up.
                _logger.LogDebug(ex, "LAN ASR capture failed to start — input device busy or absent");
                if (_waveIn is not null)
                {
                    // StartRecording threw after construction: unhook and drop the half-open
                    // device so the next retry starts clean.
                    _waveIn.DataAvailable -= OnData;
                    _waveIn.Dispose();
                }

                _waveIn = null;
            }

            return _waveIn is not null;
        }
    }

    public void StopListening()
    {
        lock (_gate)
        {
            if (_waveIn is null)
            {
                return;
            }

            try
            {
                _waveIn.StopRecording();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Stopping LAN ASR capture failed");
            }

            _waveIn.DataAvailable -= OnData;
            _waveIn.Dispose();
            _waveIn = null;

            // PTT release: the flush emits the buffered utterance (fire-and-forget POST)
            // if it contained speech, and discards buffered ambience otherwise.
            _segmenter?.Flush();
            _segmenter = null;
            _signals?.CaptureStopped();
        }
    }

    public void Dispose()
    {
        _speechStatusWatch?.Dispose();
        StopListening();
        lock (_gate)
        {
            _inputMeterTimer?.Dispose();
            _inputMeterTimer = null;
            _silero?.Dispose();
            _silero = null;
        }
    }

    /// <summary>Builds a fresh segmenter for one capture episode; settings are re-read here so
    /// options changes (engine, thresholds) apply on the next StartListening without a
    /// restart. Reset() clears the classifier's recurrent state per episode. Caller holds the
    /// gate.</summary>
    private UtteranceSegmenter CreateSegmenter()
    {
        var options = _options.CurrentValue;
        var classifier = ResolveClassifier(options);
        var settings = classifier is SileroVadClassifier
            ? new SegmenterSettings(
                (float)options.VadThreshold,
                options.VadEndSilenceMs,
                options.VadMinSpeechMs,
                options.VadPreRollMs,
                options.VadMaxUtteranceMs)
            : RmsSegmenterSettings;

        var engine = classifier is SileroVadClassifier ? "silero" : "rms";
        _vadEngine = engine;
        var segmenter = new UtteranceSegmenter(classifier, settings);
        segmenter.Reset();
        segmenter.UtteranceReady += (_, e) =>
        {
            RecordUtterance(e.Stats, engine);
            // The turn clock starts when the pilot stops talking, not when the transcript
            // lands — the ASR round-trip is part of what the pilot waits for.
            _turns?.UtteranceEnded(DateTimeOffset.UtcNow);
            _signals?.UtteranceClosed(e.Stats.DurationMs);
            // When the captured audio began (issue #172): the self-echo guard compares it with
            // the end of the FO line the transcript resembles. The length is the buffer's own
            // (pre-roll and closing silence included), so this is the capture clock's answer.
            var beganUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(e.Stats.DurationMs);
            _ = TranscribeAsync(e.Pcm, beganUtc, e.Stats.EndReason, e.Stats.PeakProbability);
        };
        segmenter.UtteranceDropped += (_, e) =>
        {
            var dropped = Interlocked.Increment(ref _droppedSegments);
            _logger.LogDebug(
                "ASR segment dropped under min-speech ({DurationMs} ms, {DroppedTotal} total this session)",
                e.DurationMs, dropped);
        };
        return segmenter;
    }

    /// <summary>Per-utterance VAD diagnostics into the session JSONL — the tuning data for
    /// <c>speech.vadThreshold</c> / <c>vadEndSilenceMs</c>. Field names and the camelCase
    /// endReason values (silence | hardCap | pttRelease) are read by the flight-verification
    /// workflow — keep them stable.</summary>
    private void RecordUtterance(UtteranceStats stats, string engine)
    {
        _eventLog?.Record("asr.utterance", new
        {
            durationMs = stats.DurationMs,
            peakSpeechProb = Math.Round(stats.PeakProbability, 3),
            endReason = EndReasonName(stats.EndReason),
            vadEngine = engine,
        });
    }

    /// <summary>silence | hardCap | pttRelease — the one spelling for both events.</summary>
    private static string EndReasonName(UtteranceEndReason endReason)
    {
        var reason = endReason.ToString();
        return char.ToLowerInvariant(reason[0]) + reason[1..];
    }

    /// <summary>One Silero session for the recognizer's lifetime; any initialisation failure
    /// (missing model, native load error) warns once and degrades permanently to the RMS gate
    /// — recognition must never be lost because of the VAD. Caller holds the gate.</summary>
    private ISpeechFrameClassifier ResolveClassifier(SpeechOptions options)
    {
        if (!options.VadEngine.Trim().Equals("silero", StringComparison.OrdinalIgnoreCase) || _sileroFailed)
        {
            return new RmsClassifier();
        }

        if (_silero is not null)
        {
            return _silero;
        }

        try
        {
            _silero = new SileroVadClassifier(SileroVadClassifier.DefaultModelPath);
            _logger.LogInformation("Silero VAD initialised ({ModelPath})", SileroVadClassifier.DefaultModelPath);
            return _silero;
        }
        catch (Exception ex)
        {
            _sileroFailed = true;
            _logger.LogWarning(ex, "Silero VAD failed to initialise — falling back to the RMS energy gate");
            return new RmsClassifier();
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        lock (_gate)
        {
            if (_segmenter is null)
            {
                return;
            }

            // Before the self-echo gate: the meter measures the device, not what is kept.
            _inputMeter.Push(e.Buffer, e.BytesRecorded);
            var options = _options.CurrentValue;
            if (options.MuteMicWhileSpeaking && _echoGuard.IsSuppressed(DateTimeOffset.UtcNow, options.MicTailAfterSpeakingMs))
            {
                if (!_suppressing)
                {
                    // Entering suppression: anything half-captured is the FO's own voice
                    // starting up — discard it rather than let it close as an utterance.
                    _suppressing = true;
                    _segmenter.Reset();
                    _logger.LogDebug("ASR mic ignored while the FO speaks (episode {Episode})", Interlocked.Increment(ref _suppressedEpisodes));
                }

                return;
            }

            _suppressing = false;
            _segmenter.Push(e.Buffer, e.BytesRecorded);
            PublishSignal(e.Buffer, e.BytesRecorded, _segmenter.InSpeech);
        }
    }

    private static readonly TimeSpan InputMeterTickPeriod = TimeSpan.FromSeconds(5);

    /// <summary>Records <c>asr.input-level</c> (once a minute while the capture is open) and
    /// the <c>asr.no-input</c> edges. Telemetry only.</summary>
    private void InputMeterTick()
    {
        try
        {
            AsrInputReport report;
            string device;
            lock (_gate)
            {
                report = _inputMeter.Tick(DateTimeOffset.UtcNow, _waveIn is not null);
                device = _inputDeviceName;
            }

            if (report.Level is { } level)
            {
                _eventLog?.Record("asr.input-level", new
                {
                    rmsDb = level.RmsDb,
                    peakDb = level.PeakDb,
                    frames = level.Frames,
                    seconds = level.Seconds,
                    device,
                });
            }

            if (report.NoInput is { } edge)
            {
                if (edge.Raised)
                {
                    _logger.LogWarning(
                        "No microphone input for {Seconds:F0} s ({NoInputReason}) on {InputDevice}", edge.Seconds, edge.Reason, device);
                }
                else
                {
                    _logger.LogInformation("Microphone input is back after {Seconds:F0} s on {InputDevice}", edge.Seconds, device);
                }

                // The episode on the status snapshot (rc.19): the FO's "I can't hear you" line
                // after a question and the Status board's question card read it.
                _speechStatus?.Update(s => s.MicNoInput == edge.Raised ? s : s with { MicNoInput = edge.Raised });

                _eventLog?.Record("asr.no-input", new
                {
                    state = edge.Raised ? "raised" : "cleared",
                    reason = edge.Reason,
                    seconds = Math.Round(edge.Seconds),
                    device,
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Microphone telemetry tick failed");
        }
    }

    /// <summary>The capture device's product name, for the telemetry; empty when it cannot be read.</summary>
    private static string DeviceName(int deviceNumber)
    {
        try
        {
            return deviceNumber >= 0 && deviceNumber < WaveInEvent.DeviceCount
                ? WaveInEvent.GetCapabilities(deviceNumber).ProductName
                : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>The mic meter for the diagnostics page: peak dBFS of the capture buffer and
    /// the gate state, published at most four times a second. One pass over 800 samples per
    /// 50 ms callback — cheaper than the classifier that follows it. Caller holds the gate.</summary>
    private void PublishSignal(byte[] buffer, int bytes, bool inSpeech)
    {
        if (_signals is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastSignalPublishTicks < 250)
        {
            return;
        }

        _lastSignalPublishTicks = now;
        _signals.Signal(PeakDb(buffer, bytes), SampleRate, inSpeech, _vadEngine);
    }

    /// <summary>Peak level of a PCM16 buffer in dBFS (0 = full scale), floored at -90 for silence.
    /// Exposed for tests.</summary>
    internal static double PeakDb(byte[] buffer, int bytes)
    {
        var samples = Math.Min(bytes, buffer.Length) / 2;
        var peak = 0;
        for (var i = 0; i < samples; i++)
        {
            var sample = Math.Abs((int)BitConverter.ToInt16(buffer, i * 2));
            if (sample > peak)
            {
                peak = sample;
            }
        }

        return peak == 0 ? -90 : Math.Max(-90, 20 * Math.Log10(peak / 32768.0));
    }

    /// <summary>Every rejection path: the turn clock stops (nothing will be answered) and the
    /// BLEED counter ticks.</summary>
    private void NoteRejected()
    {
        _turns?.UtteranceRejected();
        _signals?.Rejected(DateTimeOffset.UtcNow);
    }

    private async Task TranscribeAsync(byte[] pcm, DateTimeOffset beganUtc, UtteranceEndReason endReason, float? peakSpeechProb = null)
    {
        try
        {
            var options = _options.CurrentValue;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1000, options.AsrTimeoutMs)));

            var api = options.AsrApi;
            using var form = new MultipartFormDataContent();
            var wav = new ByteArrayContent(ToWav(pcm));
            wav.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            form.Add(wav, "file", "utterance.wav");

            var grammar = _grammar;
            if (grammar.Count is > 0 and <= 50)
            {
                form.Add(new StringContent(string.Join(", ", grammar)), AsrServerApi.BiasField(api));
            }

            foreach (var (name, value) in AsrServerApi.ExtraFields(api))
            {
                form.Add(new StringContent(value), name);
            }

            var url = options.AsrBaseUrl.TrimEnd('/') + AsrServerApi.TranscribePath(api);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await Http.PostAsync(url, form, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                NoteServerFailure(url, (int)response.StatusCode, api);
                NoteRejected();
                Rejected?.Invoke(this, new RecognizedEventArgs("", 0, null, null));
                return;
            }

            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var transcript = AsrServerApi.Parse(api, body);
            if (transcript is null)
            {
                NoteServerFailure(url, (int)response.StatusCode, api);
                NoteRejected();
                Rejected?.Invoke(this, new RecognizedEventArgs("", 0, null, null));
                return;
            }

            // Recorded only for a parsed answer: a 5xx or a wrong-shape body is a failure,
            // not a slow success.
            _asrLatency?.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            NoteServerRecovered(url);
            if (transcript.Text.Length == 0)
            {
                NoteRejected();
                Rejected?.Invoke(this, new RecognizedEventArgs("", 0, null, transcript.NoSpeechProb));
                return;
            }

            // The FO's own words came back through the speakers (bleed the timing gate missed,
            // or the gate is off): drop them, never answer them. Not the pilot repeating the
            // FO's words later, and not a command of the open window said after the line ended
            // (issue #172, 2026-11-14) — the guard is told when the utterance began.
            if (options.MuteMicWhileSpeaking && SelfEchoGuard.MatchOwnSpeech(
                    transcript.Text, _recentlySpoken, DateTimeOffset.UtcNow,
                    TimeSpan.FromSeconds(Math.Max(0, options.SelfEchoWindowSeconds)),
                    _expectedReplies?.ExpectedReplies ?? [],
                    new SelfEchoGuard.HeardUtterance(
                        beganUtc, SelfEchoGuard.EchoTailFor(options.MicTailAfterSpeakingMs), grammar,
                        EndedByPushToTalk: endReason == UtteranceEndReason.PttRelease,
                        AnswerAwaited: _expectedReplies?.AnswerAwaited ?? false)) is { } echoed)
            {
                // Negative = the utterance began while the line was still playing.
                var afterPlaybackMs = echoed.StillPlaying ? (int?)null : (int)(beganUtc - echoed.SpokenAtUtc).TotalMilliseconds;
                _logger.LogInformation(
                    "ASR dropped the FO's own words heard back from the speakers: {Text} (utterance began {AfterPlaybackMs} ms after the line's playback ended)",
                    transcript.Text, afterPlaybackMs);
                _eventLog?.Record("asr.self-echo", new
                {
                    text = transcript.Text,
                    windowSeconds = options.SelfEchoWindowSeconds,
                    afterPlaybackMs,
                    endReason = EndReasonName(endReason),
                });
                NoteRejected();
                Rejected?.Invoke(this, new RecognizedEventArgs("", 0, null, transcript.NoSpeechProb));
                return;
            }

            _signals?.Accepted(transcript.Text, transcript.Confidence, DateTimeOffset.UtcNow);
            Accepted?.Invoke(this, new RecognizedEventArgs(
                transcript.Text, transcript.Confidence ?? 0, transcript.Confidence, transcript.NoSpeechProb)
            {
                PeakSpeechProb = peakSpeechProb,
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LAN ASR transcription failed");
            NoteRejected();
            Rejected?.Invoke(this, new RecognizedEventArgs("", 0, null, null));
        }
    }

    /// <summary>One Warning per failure episode, Debug thereafter. A server that answers but
    /// not in the configured shape (wrong <c>speech.asrApi</c>, wrong path) used to drop every
    /// utterance with no log line at all — 2026-08-29, a whole morning of "voice is broken"
    /// with <c>/health</c> green.</summary>
    private void NoteServerFailure(string url, int statusCode, AsrApiKind api)
    {
        if (Interlocked.Exchange(ref _serverFailureLogged, 1) == 0)
        {
            _logger.LogWarning(
                "LAN ASR server {Url} answered {StatusCode} for flavour {Api} — utterances are being dropped; check speech.asrApi matches the server",
                url, statusCode, api);
        }
        else
        {
            _logger.LogDebug("LAN ASR server {Url} answered {StatusCode}", url, statusCode);
        }
    }

    private void NoteServerRecovered(string url)
    {
        if (Interlocked.Exchange(ref _serverFailureLogged, 0) == 1)
        {
            _logger.LogInformation("LAN ASR server {Url} answering again", url);
        }
    }

    /// <summary>Canonical 44-byte WAV header + PCM.</summary>
    private static byte[] ToWav(byte[] pcm)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + pcm.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(SampleRate);
        w.Write(SampleRate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(pcm.Length);
        w.Write(pcm);
        return ms.ToArray();
    }

    // Internal: SpeechDiagnosticsService's mic test must open the same device the recognizer
    // will, so they share one resolution rule.
    internal static int ResolveDevice(string configuredName)
    {
        if (string.IsNullOrWhiteSpace(configuredName))
        {
            return 0;
        }

        // WaveIn product names are truncated to 31 chars — prefix-match both ways.
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var product = WaveInEvent.GetCapabilities(i).ProductName;
            if (product.StartsWith(configuredName, StringComparison.OrdinalIgnoreCase)
                || configuredName.StartsWith(product, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

}
