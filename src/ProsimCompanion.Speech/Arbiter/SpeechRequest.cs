namespace ProsimCompanion.Speech.Arbiter;

/// <summary>Priority bands of the single speech queue (semantics carried from Prosim2FO's
/// proven arbiter). Order matters — comparisons like <c>&gt;= High</c> are used directly.</summary>
public enum SpeechPriority
{
    /// <summary>Advisories, fuel-check prompts, debrief chatter — anything deferrable.</summary>
    Low = 0,

    /// <summary>Checklist items, briefing content, replies to user queries — the default.</summary>
    Normal = 1,

    /// <summary>Standard flight-deck callouts (positive climb, stabilization gates). Jumps
    /// the queue but never pre-empts in-flight speech.</summary>
    High = 2,

    /// <summary>Safety callouts (minimums, V1, go around). Pre-empts anything speaking.</summary>
    Critical = 3,
}

/// <summary>Who is speaking. Governs the TTS voice and the intercom-filter decision (via
/// <c>VoicesOptions</c>) — not queue behaviour; priority/suppression are role-blind.</summary>
public enum SpeechRole
{
    /// <summary>The First Officer — the default; uses each provider's configured voice and
    /// the options-driven intercom filter.</summary>
    FirstOfficer = 0,

    /// <summary>The cabin purser (interphone reports).</summary>
    Purser,

    /// <summary>Company / dispatch (ACARS-style readouts).</summary>
    Company,

    /// <summary>The ground crew on the INT interphone (hail replies, upcalls) — ADR-0006.
    /// The only role whose voice may be accent-localized by airport (issue #53).</summary>
    GroundCrew,

    /// <summary>The First Officer on the interphone from outside the aircraft (the walkaround
    /// report, issue #196): the FO's own voice through the ground intercom filter. Appended
    /// last so the earlier roles keep their values.</summary>
    FirstOfficerOnInterphone,
}

/// <summary>
/// One utterance submitted to the arbiter. Features never call TTS directly — this is the only
/// way speech happens. There is deliberately no dedup here: repeat-prone callers own their own
/// latches/cooldowns, and a TTL + validity predicate lets a stale duplicate cancel itself.
/// </summary>
/// <param name="Text">What to say.</param>
/// <param name="Priority">Queue band; see <see cref="SpeechPriority"/>.</param>
/// <param name="Ttl">Optional shelf life measured from submission — an expired item is
/// discarded at dequeue instead of spoken late.</param>
/// <param name="IsStillValid">Optional re-check evaluated at dequeue and when leaving
/// deferral; false discards the item ("gear down" must not play after gear up).</param>
/// <param name="Tag">Short label for logs/events, and a semantic key for suppression rules
/// (the sterile rule exempts <c>cabin.*</c> tags).</param>
/// <param name="Chime">Optional cue-chime id ("cabin", "company") played back-to-back before
/// the utterance in the same arbiter slot — pre-emption cancels both. Unknown ids no-op.</param>
/// <param name="Role">Speaker role; selects the TTS voice and intercom filtering. Defaults to
/// <see cref="SpeechRole.FirstOfficer"/> so existing callers are unchanged.</param>
/// <param name="Stream">When set, the utterance arrives in segments (issue #147): the item
/// speaks them in order and <paramref name="Text"/> is only its label for logs and events.
/// A streamed item is never restarted after a pre-emption — it ends.</param>
/// <param name="Kind">What the line is, for the rule "wait for ATC" (rc.21). Null = taken
/// from the tag (<see cref="SpeechLineKinds.Of"/>); set it only where a tag is shared by a
/// reply and an advisory.</param>
public sealed record SpeechRequest(
    string Text,
    SpeechPriority Priority = SpeechPriority.Normal,
    TimeSpan? Ttl = null,
    Func<bool>? IsStillValid = null,
    string? Tag = null,
    string? Chime = null,
    SpeechRole Role = SpeechRole.FirstOfficer,
    StreamedUtterance? Stream = null,
    SpeechLineKind? Kind = null);

/// <summary>Terminal fate of a submitted request — what the caller's awaited task resolves to.
/// Arbitration never throws at callers; it reports one of these instead.</summary>
public enum SpeechOutcome
{
    /// <summary>Played to completion (or synthesis produced silence — still "done").</summary>
    Spoken,

    /// <summary>Discarded: empty text, shutdown, validity predicate false, or caller cancel.</summary>
    Dropped,

    /// <summary>TTL elapsed before it could be spoken.</summary>
    Expired,

    /// <summary>A suppression rule vetoed it outright.</summary>
    Suppressed,

    /// <summary>Pre-empted by a Critical and not eligible for restart.</summary>
    Superseded,

    /// <summary>Synthesis/playback threw — logged, queue moves on.</summary>
    Failed,
}

/// <summary>Kinds of arbiter lifecycle events published for diagnostics/the event log.</summary>
public enum SpeechEventKind
{
    Enqueued,
    Dequeued,
    Spoken,
    Preempted,
    Requeued,

    /// <summary>One segment of a streamed item was spoken to its end.</summary>
    Segment,
    Deferred,
    Dropped,
    Expired,
    Suppressed,
    Failed,
}

/// <summary>One observable arbiter event (fed to the JSONL event log and the /speech page).</summary>
public sealed record SpeechArbiterEvent(
    SpeechEventKind Kind,
    SpeechPriority Priority,
    string? Tag,
    string Text,
    string? Reason);
