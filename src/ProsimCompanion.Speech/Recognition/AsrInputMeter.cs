namespace ProsimCompanion.Speech.Recognition;

/// <summary>One minute of captured audio, summed up.</summary>
/// <param name="RmsDb">RMS level in dBFS (0 = full scale), -90 for silence or no frames.</param>
/// <param name="PeakDb">Peak level in dBFS, -90 for silence or no frames.</param>
/// <param name="Frames">Capture callbacks received in the window.</param>
/// <param name="Seconds">Length of the window.</param>
public sealed record AsrInputLevel(double RmsDb, double PeakDb, int Frames, double Seconds);

/// <summary>One edge of the no-input episode.</summary>
/// <param name="Raised">True on the raise, false on the cleared edge.</param>
/// <param name="Reason"><c>no-frames</c> (the device delivered nothing) or
/// <c>digital-silence</c> (frames arrived, every sample zero).</param>
/// <param name="Seconds">Time without sound at the raise; length of the episode at the clear.</param>
public sealed record AsrNoInputEdge(bool Raised, string Reason, double Seconds);

/// <summary>What one <see cref="AsrInputMeter.Tick"/> has to report.</summary>
public sealed record AsrInputReport(AsrInputLevel? Level, AsrNoInputEdge? NoInput);

/// <summary>
/// Pure core of the microphone telemetry (2026-12-14, EFRO: the audio interface on the cockpit
/// PC dropped out for 25 minutes and the session showed only an absence of utterances). Fed
/// with every capture buffer and ticked on a clock; it reports the level once a minute while
/// the engine listens, and one <c>asr.no-input</c> episode when the engine has listened for a
/// minute and heard nothing at all — no frames, or frames of pure zeros. The episode clears
/// when a frame with any signal arrives. Not thread-safe: the caller serialises.
/// </summary>
public sealed class AsrInputMeter
{
    public const string NoFrames = "no-frames";
    public const string DigitalSilence = "digital-silence";

    public static readonly TimeSpan LevelPeriod = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan NoInputAfter = TimeSpan.FromSeconds(60);

    private double _sumSquares;
    private long _samples;
    private int _peak;
    private int _frames;
    private DateTimeOffset? _windowStart;

    private DateTimeOffset? _quietSince;
    private int _framesSinceQuiet;
    private DateTimeOffset? _raisedAt;
    private string _raisedReason = NoFrames;
    private bool _soundArrived;

    /// <summary>One capture buffer (PCM16 mono).</summary>
    public void Push(byte[] buffer, int bytes)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var count = Math.Min(bytes, buffer.Length) / 2;
        var framePeak = 0;
        for (var i = 0; i < count; i++)
        {
            int sample = BitConverter.ToInt16(buffer, i * 2);
            _sumSquares += (double)sample * sample;
            var magnitude = Math.Abs(sample);
            if (magnitude > framePeak)
            {
                framePeak = magnitude;
            }
        }

        _samples += count;
        _frames++;
        _framesSinceQuiet++;
        if (framePeak > _peak)
        {
            _peak = framePeak;
        }

        if (framePeak > 0)
        {
            _soundArrived = true;
        }
    }

    /// <summary>One clock tick. <paramref name="listening"/> false (capture closed: paused,
    /// push-to-talk released, window shut) restarts both windows — a closed microphone is not
    /// a silent one — but leaves a raised episode standing until sound returns.</summary>
    public AsrInputReport Tick(DateTimeOffset now, bool listening)
    {
        AsrNoInputEdge? edge = null;
        if (_soundArrived)
        {
            _soundArrived = false;
            _quietSince = now;
            _framesSinceQuiet = 0;
            if (_raisedAt is { } raisedAt)
            {
                edge = new AsrNoInputEdge(false, _raisedReason, (now - raisedAt).TotalSeconds);
                _raisedAt = null;
            }
        }

        if (!listening)
        {
            ResetLevel();
            _windowStart = null;
            _quietSince = null;
            _framesSinceQuiet = 0;
            return new AsrInputReport(null, edge);
        }

        _windowStart ??= now;
        _quietSince ??= now;

        if (edge is null && _raisedAt is null && now - _quietSince.Value >= NoInputAfter)
        {
            _raisedAt = now;
            _raisedReason = _framesSinceQuiet == 0 ? NoFrames : DigitalSilence;
            edge = new AsrNoInputEdge(true, _raisedReason, (now - _quietSince.Value).TotalSeconds);
        }

        AsrInputLevel? level = null;
        if (now - _windowStart.Value >= LevelPeriod)
        {
            level = new AsrInputLevel(
                Db(_samples == 0 ? 0 : Math.Sqrt(_sumSquares / _samples)),
                Db(_peak),
                _frames,
                Math.Round((now - _windowStart.Value).TotalSeconds));
            ResetLevel();
            _windowStart = now;
        }

        return new AsrInputReport(level, edge);
    }

    private void ResetLevel()
    {
        _sumSquares = 0;
        _samples = 0;
        _peak = 0;
        _frames = 0;
    }

    private static double Db(double amplitude)
        => amplitude <= 0 ? -90 : Math.Round(Math.Max(-90, 20 * Math.Log10(amplitude / 32768.0)), 1);
}
