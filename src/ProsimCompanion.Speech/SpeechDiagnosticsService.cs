using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.Wave;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.Playback;
using ProsimCompanion.Speech.Recognition;
using ProsimCompanion.Speech.Tts;

namespace ProsimCompanion.Speech;

/// <summary>
/// <see cref="ISpeechDiagnostics"/>: the /speech page's component test buttons. Providers are
/// exercised directly — deliberately outside <c>TtsRouter</c>, so a test never trips the
/// router's failure cooldown and the fallback chain can't mask a broken provider. Results are
/// sentences, not exceptions: a failing dependency is exactly what the user asked about.
/// </summary>
public sealed class SpeechDiagnosticsService : ISpeechDiagnostics
{
    private const int MicSampleRate = 16_000; // same format the recognizer captures
    private static readonly TimeSpan MicCaptureWindow = TimeSpan.FromSeconds(2);

    private readonly IEnumerable<ITtsProvider> _providers;
    private readonly ISpeechPlayback _playback;
    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly IOptionsMonitor<BriefingOptions> _briefingOptions;
    private readonly DfdNavDataProvider _navData;
    private readonly OpenAiChatClient _llm;
    private readonly ILogger<SpeechDiagnosticsService> _logger;
    private readonly TtsRouter? _router;
    private readonly RecognitionController? _recognition;
    private readonly IWakeOnLanControl? _wakeOnLan;

    /// <param name="router">The TTS chain, for the reconnect probe; optional so a
    /// diagnostics-only composition still works.</param>
    /// <param name="recognition">The recognition controller, for the reconnect probe;
    /// optional for the same reason.</param>
    public SpeechDiagnosticsService(
        IEnumerable<ITtsProvider> providers,
        ISpeechPlayback playback,
        IOptionsMonitor<SpeechOptions> options,
        IOptionsMonitor<BriefingOptions> briefingOptions,
        DfdNavDataProvider navData,
        ILogger<SpeechDiagnosticsService> logger,
        OpenAiChatClient? llm = null,
        TtsRouter? router = null,
        RecognitionController? recognition = null,
        IWakeOnLanControl? wakeOnLan = null)
    {
        _router = router;
        _recognition = recognition;
        _wakeOnLan = wakeOnLan;
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(briefingOptions);
        ArgumentNullException.ThrowIfNull(navData);
        ArgumentNullException.ThrowIfNull(logger);

        _providers = providers;
        _playback = playback;
        _options = options;
        _briefingOptions = briefingOptions;
        _navData = navData;
        _logger = logger;
        _llm = llm ?? new OpenAiChatClient(briefingOptions);
    }

    public async Task<string> ReconnectVoiceServicesAsync(CancellationToken cancellationToken)
    {
        var asr = _recognition is null
            ? "Speech recognition: not running."
            : await _recognition.ReprobeNowAsync(cancellationToken).ConfigureAwait(false);
        var tts = _router is null
            ? "Voice: TTS chain not running."
            : await _router.ProbeNetworkProvidersAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Voice services reconnect: {Asr} {Tts}", asr, tts);
        return $"{asr} {tts}";
    }

    /// <summary>Since 2026-10-08 this wakes every PC on the <c>wakeOnLan.targets</c> list (and
    /// the legacy single-PC block), not only the LLM host — the panel's button reads "Wake PCs".</summary>
    public Task<string> WakeLlmServerAsync(CancellationToken cancellationToken)
        => Task.FromResult(_wakeOnLan is null
            ? "Wake-on-LAN is not available in this build."
            : _wakeOnLan.SendAll());

    public Task<string> TestNavDataAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Always echo the exact path the app resolved — "set but not working" is nearly
            // always a path the app can't see (typo, unsaved edit, quotes, network drive).
            var configured = _navData.ConfiguredPath;
            var resolved = _navData.ResolvedPath;
            if (resolved is null)
            {
                return Task.FromResult(configured.Length == 0
                    ? "No DFD database found — set a file OR folder path on Settings → Setup → Connections → Nav Data "
                        + "and SAVE (a folder is searched for the DFD database, e.g. ProSim's Navdata "
                        + "directory with ng_jeppesen_prosim.s3db)."
                    : $"No DFD database found at \"{configured}\" — a file must exist, or a folder "
                        + "must contain a DFD-schema database (ProSim's own nd.db3 is not one).");
            }

            var cycle = _navData.AiracCycle;
            return Task.FromResult(cycle is null
                ? $"Database found at \"{resolved}\" but the AIRAC header could not be read — wrong file or an unsupported schema."
                : $"DFD readable — \"{resolved}\", AIRAC cycle {cycle}.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nav-data test failed");
            return Task.FromResult($"Nav-data test failed: {ex.Message}");
        }
    }

    public async Task<string> TestTtsProviderAsync(
        string providerName, string sampleText, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleText);

        var provider = _providers.FirstOrDefault(
            p => p.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            return $"Unknown provider \"{providerName}\".";
        }

        if (!provider.IsConfigured)
        {
            return $"{provider.Name} is not configured — nothing to test.";
        }

        if (_options.CurrentValue.LocalOnly && provider.IsNetworkProvider)
        {
            return $"{provider.Name} is excluded by local-only mode.";
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var audio = await provider.SynthesizeAsync(sampleText, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            await _playback.PlayAsync(audio.WavBytes, cancellationToken).ConfigureAwait(false);
            _router?.RecordDirectResult(provider.Name, succeeded: true);
            return $"{provider.Name}: synthesized in {stopwatch.ElapsedMilliseconds} ms and played.";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TTS provider test failed for {Provider}", provider.Name);
            _router?.RecordDirectResult(provider.Name, succeeded: false);
            return $"{provider.Name} failed: {ex.Message}";
        }
    }

    public async Task<string> TestLlmAsync(CancellationToken cancellationToken)
    {
        if (!_llm.IsConfigured)
        {
            return "LLM styling is disabled or no model is named (briefing.llmEnabled / llmModel) "
                + "— briefings and debriefs use the built-in templates.";
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var reply = await _llm.CompleteAsync(
                "You are a connectivity test. Reply with the single word OK.",
                "ping",
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (string.IsNullOrWhiteSpace(reply))
            {
                return $"Connected in {stopwatch.ElapsedMilliseconds} ms, but the model returned no content.";
            }

            var shown = reply.Trim();
            if (shown.Length > 80)
            {
                shown = shown[..80] + "…";
            }

            return $"Connected — replied \"{shown}\" in {stopwatch.ElapsedMilliseconds} ms.";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LLM connectivity test failed");
            return $"LLM test failed: {ex.Message}";
        }
    }

    public async Task<string> TestMicrophoneAsync(CancellationToken cancellationToken)
    {
        var configured = _options.CurrentValue.InputDevice;
        float peak = 0;
        string deviceName;
        try
        {
            var deviceNumber = LanAsrRecognizer.ResolveDevice(configured);
            deviceName = WaveInEvent.GetCapabilities(deviceNumber).ProductName;
            using var waveIn = new WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = new WaveFormat(MicSampleRate, 16, 1),
                BufferMilliseconds = 50,
            };
            waveIn.DataAvailable += (_, e) =>
            {
                for (var i = 0; i + 1 < e.BytesRecorded; i += 2)
                {
                    var sample = Math.Abs((int)BitConverter.ToInt16(e.Buffer, i)) / 32768f;
                    if (sample > peak)
                    {
                        peak = sample;
                    }
                }
            };

            waveIn.StartRecording();
            try
            {
                await Task.Delay(MicCaptureWindow, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                waveIn.StopRecording();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Microphone test failed (configured device: {Device})", configured);
            return $"Microphone test failed: {ex.Message}";
        }

        if (peak < 0.01f)
        {
            return $"Captured {MicCaptureWindow.TotalSeconds:F0} s of silence on \"{deviceName}\" "
                + "— check the input device and its Windows level.";
        }

        var peakDb = 20 * Math.Log10(peak);
        return string.Create(CultureInfo.InvariantCulture,
            $"Heard you on \"{deviceName}\" — peak {peakDb:F0} dBFS over {MicCaptureWindow.TotalSeconds:F0} s.");
    }
}
