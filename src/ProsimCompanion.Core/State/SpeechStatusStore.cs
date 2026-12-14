namespace ProsimCompanion.Core.State;

/// <summary>Health of one TTS provider in the router chain.</summary>
public enum TtsProviderHealth
{
    /// <summary>Not configured (or excluded by local-only mode) — never attempted.</summary>
    Disabled,

    /// <summary>Configured but not yet exercised.</summary>
    Unknown,

    /// <summary>Last synthesis attempt succeeded.</summary>
    Healthy,

    /// <summary>Cooling down after a failure — skipped until the retry window elapses.</summary>
    Failed,
}

/// <summary>Point-in-time view of one TTS provider.</summary>
public sealed record TtsProviderView(string Name, TtsProviderHealth Health, string Detail);

/// <summary>One utterance as the arbiter disposed of it (spoken, dropped or deferred).</summary>
public sealed record UtteranceView(
    DateTimeOffset TimestampUtc,
    string Text,
    string Priority,
    string Source,
    string Outcome);

/// <summary>Where the cabin stands on the pre-takeoff "cabin secure" report (issue #134):
/// the timer is running (the purser answers a hail with "still securing"), or the report
/// has been given for this flight. Reset with the cabin re-arm (cold-and-dark / turnaround).</summary>
public enum CabinSecureState
{
    /// <summary>Not started — doors not yet closed with the beacon on this flight.</summary>
    None,

    /// <summary>Doors closed + beacon on; the crew's securing timer is running.</summary>
    Securing,

    /// <summary>The "cabin secure" report has been given.</summary>
    Secure,
}

/// <summary>Everything the web Speech page renders.</summary>
public sealed record SpeechStatusSnapshot(
    bool Enabled,
    bool SterileCockpit,
    int QueueDepth,
    string? NowPlaying,
    IReadOnlyList<TtsProviderView> Providers,
    IReadOnlyList<UtteranceView> RecentUtterances,
    bool Listening = false,
    string LastHeard = "",
    string SpokenChecklist = "",
    string SpokenChecklistItem = "",
    bool CabinCalling = false,
    string ActiveAbnormal = "",
    CabinSecureState CabinSecure = CabinSecureState.None,
    bool ListeningPaused = false,
    string RecognizerEngine = "",
    string RecognizerDetail = "",
    bool MicNoInput = false)
{
    public static SpeechStatusSnapshot Empty { get; } = new(
        Enabled: false,
        SterileCockpit: false,
        QueueDepth: 0,
        NowPlaying: null,
        Providers: [],
        RecentUtterances: []);
}

/// <summary>
/// Live status of the speech pillar. Kept in Core so the Web project (which references only
/// Core) can render it. Written by ProsimCompanion.Speech.
/// </summary>
public sealed class SpeechStatusStore : SnapshotStore<SpeechStatusSnapshot>
{
    public SpeechStatusStore()
        : base(SpeechStatusSnapshot.Empty)
    {
    }
}

/// <summary>Commands the web UI can issue to the speech pillar (implemented by
/// ProsimCompanion.Speech; registered only when the pillar is).</summary>
public interface ISpeechControl
{
    /// <summary>Speaks a test phrase through the full arbiter/router/playback path at Normal
    /// priority — the /speech page's "say something" button.</summary>
    void SpeakTest(string text);
}

/// <summary>
/// Pilot-side "ear off" latch for voice recognition — the Stream Deck / web toggle that mutes
/// the FO's listening while the pilot talks to a real person. Sits below every other listen
/// input (window, PTT, mic borrow) in the recognition controller's decision, so a paused mic
/// stays paused whatever the dialogues do. Runtime state only: never persisted, cleared by an
/// app restart. Implemented by ProsimCompanion.Speech; absent when the pillar is.
/// </summary>
public interface IVoiceListeningControl
{
    /// <summary>True while the pilot has paused recognition.</summary>
    bool Paused { get; }

    /// <summary>Sets the pause latch. Returns true when the state actually changed, so the
    /// command surface can answer <c>alreadySatisfied</c> instead of flapping the engine.</summary>
    bool SetPaused(bool paused);

    /// <summary>The same latch, with the surface that asked (<c>streamdeck</c>, <c>web</c>,
    /// <c>api</c>, <c>voice-reset</c>, …) for the <c>voice.listening</c> telemetry
    /// (2026-12-15). The default drops the source, so an implementation without telemetry
    /// needs no change.</summary>
    bool SetPaused(bool paused, string? source) => SetPaused(paused);
}

/// <summary>
/// The pilot's "Reset voice" (2026-12-12, LGTS on rc.16: recognition went dead in a checklist
/// and only an app restart brought it back): drops a microphone borrow that never came back,
/// clears the pause latch and opens the listening window that should be open now. Not a
/// setting - a button and a command. Implemented by ProsimCompanion.Speech; absent when the
/// pillar is.
/// </summary>
public interface IVoiceResetControl
{
    /// <summary>Resets the listening state. <paramref name="by"/> names who asked ("web",
    /// "command"), for the event log. Returns one sentence for the pilot.</summary>
    string Reset(string by);
}

/// <summary>Web-side escape hatch for the interactive ECAM abnormal dialogue (issue #56:
/// voice must never be the ONLY way out of a dialogue that holds the mic). Implemented by
/// the speech pillar's FailureMonitor; the running dialogue's title is on
/// <see cref="SpeechStatusSnapshot.ActiveAbnormal"/>.</summary>
public interface IAbnormalDialogueControl
{
    /// <summary>Cancels the running ECAM dialogue, if any; returns whether one was active.
    /// The FO acknowledges the cancellation aloud and normal voice routing resumes.</summary>
    bool CancelActiveDialogue();
}
