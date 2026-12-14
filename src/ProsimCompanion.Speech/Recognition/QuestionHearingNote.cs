using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// "Can the FO hear the answer to the question just asked?" (rc.19, 2026-12-15;
/// <c>speech.questionHearingNote</c>, off by default). 2026-12-14: the de-icing question was
/// asked at 20:51:39Z with listening paused since 20:40:39Z, and the walkaround "Confirm?"
/// one second after a pause; both went unanswered with no word why.
/// <para>Every FO question asks <see cref="Take"/> after its prompt and says the line it
/// returns: <see cref="NoInputLine"/> while the microphone gives no input (the
/// <c>asr.no-input</c> episode of the LAN recognizer, mirrored on
/// <see cref="SpeechStatusSnapshot.MicNoInput"/>) - once per episode; else
/// <see cref="PausedLine"/> while recognition is paused; else nothing.</para>
/// </summary>
public sealed class QuestionHearingNote : IDisposable
{
    public const string PausedLine = "Listening is paused.";
    public const string NoInputLine = "I can't hear you — check the microphone.";

    private readonly SpeechStatusStore _status;
    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly IDisposable _watch;
    private int _saidThisEpisode;

    public QuestionHearingNote(SpeechStatusStore status, IOptionsMonitor<SpeechOptions> options, JsonlEventLog eventLog)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        _status = status;
        _options = options;
        _eventLog = eventLog;

        // The episode ends when the input is back: the next episode gets its own line.
        _watch = status.Observe(s =>
        {
            if (!s.MicNoInput)
            {
                Volatile.Write(ref _saidThisEpisode, 0);
            }
        });
    }

    public void Dispose() => _watch.Dispose();

    /// <summary>Why the FO cannot hear right now: "no-input", "paused", or null. Pure over
    /// the snapshot; the web card reads the same rule.</summary>
    public static string? Reason(SpeechStatusSnapshot status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.MicNoInput ? "no-input" : status.ListeningPaused ? "paused" : null;
    }

    /// <summary>The line to say after the question with this topic, or null. Records one
    /// <c>voice.question-unheard</c> event per question asked while the FO cannot hear.</summary>
    public string? Take(string topic)
    {
        if (!_options.CurrentValue.QuestionHearingNote)
        {
            return null;
        }

        var status = _status.Snapshot();
        var reason = Reason(status);
        if (reason is null)
        {
            return null;
        }

        string? line;
        if (reason == "no-input")
        {
            // Once per episode; a later question in the same episode still gets the paused
            // line when listening is paused too, else nothing more.
            line = Interlocked.Exchange(ref _saidThisEpisode, 1) == 0 ? NoInputLine
                : status.ListeningPaused ? PausedLine
                : null;
        }
        else
        {
            line = PausedLine;
        }

        _eventLog.Record("voice.question-unheard", new { topic, reason, said = line });
        return line;
    }
}
