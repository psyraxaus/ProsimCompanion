using System.Text.Json;
using System.Text.Json.Serialization;
using ProsimCompanion.Core.Debrief;

namespace ProsimCompanion.Reduce;

/// <summary>The report document: <c>{ bundle, sessions, probes, forLlm }</c>. Every type here
/// is a plain record so the JSON shape IS the schema documented in docs/agents/support-bundle.md.</summary>
public sealed record ReduceReport(
    BundleSummary Bundle,
    IReadOnlyList<SessionReport> Sessions,
    IReadOnlyList<RestartReport> Restarts,
    IReadOnlyList<LogCluster> UnattributedLogClusters,
    IReadOnlyDictionary<string, ProbeResult> Probes,
    IReadOnlyList<ProbeForLlm> ForLlm)
{
    /// <summary>The ECAM diagnostics state at export time (0.8.0-rc.10+): null when the bundle
    /// predates the pages, which the LLM step must read as "unknown", not "healthy".</summary>
    public HealthSummary? Health { get; init; }

    /// <summary>The GSX channel of the wire trace, reduced; null when the bundle carries no
    /// wire trace (it is off by default) or the trace has no GSX frame.</summary>
    public GsxWireReport? Gsx { get; init; }

    /// <summary>Compact on purpose: the document is LLM input under a size budget, and
    /// indentation would spend a third of it on whitespace.</summary>
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

public sealed record BundleSummary(
    string Source,
    string? Folder,
    DateTimeOffset? CreatedUtc,
    string? AppVersion,
    string? Commit,
    int FileCount,
    int SessionFileCount,
    int LogFileCount,
    bool HashesVerified,
    IReadOnlyList<string> Truncated,
    IReadOnlyList<string> Notes);

/// <summary>The first line's payload (session-started / session-rotated) or "unversioned".</summary>
public sealed record SessionHeaderReport(
    string Status,
    string? AppVersion,
    string? Commit,
    string? Runtime,
    string? Os,
    string? Architecture,
    double? SampleIntervalSeconds,
    string? ActiveProfile);

public sealed record PhaseEdge(DateTimeOffset At, string From, string To, string? Rule, string? Reason);

public sealed record SamplePoint(DateTimeOffset T, string Ph, double Alt, double Ias, double Vs, double Ra, double Gs);

public sealed record Extreme(double Min, DateTimeOffset? MinAt, double Max, DateTimeOffset? MaxAt);

public sealed record SampleSummary(
    int RawSamples,
    IReadOnlyList<SamplePoint> Points,
    Extreme? Alt,
    Extreme? Ias,
    Extreme? Vs,
    Extreme? Ra);

public sealed record LogCluster(
    string Level,
    string Component,
    string Pattern,
    int Count,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    string? Phase,
    string Example,
    string? ExceptionType);

public sealed record GapReport(DateTimeOffset From, DateTimeOffset To, double Seconds, string BeforeType, string AfterType);

/// <summary>One command candidate from the <c>voice.unmatched</c> events (issue #112): a
/// phrase the pilot said that nothing acted on, with how often and where.</summary>
public sealed record VoiceCandidate(string Text, int Count, IReadOnlyList<string> Contexts, DateTimeOffset? LastHeard);

/// <summary>The heard-but-not-understood summary of a session: totals and the repeated
/// phrases (count ≥ 2, most frequent first, at most <see cref="SessionReducer.MaxVoiceCandidates"/>).
/// Sterile-phase absorptions are counted in <see cref="Suppressed"/> and never listed.</summary>
public sealed record VoiceUnmatchedReport(int Total, int Suppressed, IReadOnlyList<VoiceCandidate> Candidates);

public sealed record SessionReport(
    string File,
    DateTimeOffset? FirstEvent,
    DateTimeOffset? LastEvent,
    int EventCount,
    bool EndedCleanly,
    SessionHeaderReport Header,
    DebriefFacts Facts,
    IReadOnlyList<PhaseEdge> PhaseTimeline,
    SampleSummary Samples,
    IReadOnlyDictionary<string, int> EventsByType,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> EventsByTypePerPhase,
    IReadOnlyList<LogCluster> LogEvents,
    IReadOnlyList<LogCluster> CmTraceEvents,
    IReadOnlyList<GapReport> Gaps,
    VoiceUnmatchedReport VoiceUnmatched)
{
    /// <summary>Which stream <see cref="LogEvents"/>/<see cref="CmTraceEvents"/> came from, so the
    /// LLM step knows whether an empty list means "clean" or "not mirrored".</summary>
    public string LogSource => LogEvents.Count > 0 ? "session" : CmTraceEvents.Count > 0 ? "cmtrace" : "none";
}

public sealed record RestartReport(
    string PreviousFile,
    string File,
    DateTimeOffset? PreviousLastEvent,
    string? PreviousLastType,
    DateTimeOffset? StartedAt);

public sealed record ProbeResult(
    string Kind,
    int Issue,
    string State,
    string Verdict,
    IReadOnlyList<string> Evidence)
{
    /// <summary>Further GitHub issues this probe decides (the catalog's <c>alsoIssues</c>).
    /// Null — omitted from the JSON — when the probe names one issue only.</summary>
    public IReadOnlyList<int>? AlsoIssues { get; init; }

    /// <summary>Watch probes only (issue #235): how many session events or log hits the machine
    /// block selected. Null — omitted from the JSON — on pass/fail probes.</summary>
    public int? Matches { get; init; }

    /// <summary>Watch probes only: the selected events that missed a required field or repeated
    /// within the window — what the evidence quotes. Null on pass/fail probes.</summary>
    public int? Violations { get; init; }
}

/// <summary>A probe the reducer could not evaluate; its text is passed through untouched.</summary>
public sealed record ProbeForLlm(
    string Id,
    int Issue,
    string State,
    string Kind,
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> Checks,
    string? Notes)
{
    /// <summary>Further GitHub issues this probe decides; null when it names one issue only.</summary>
    public IReadOnlyList<int>? AlsoIssues { get; init; }
}

/// <summary>One STATUS-page caution as the bundle carried it.</summary>
public sealed record HealthCaution(string System, string Title, string Severity, IReadOnlyList<string> Actions, DateTimeOffset RaisedUtc);

/// <summary>One RECENT line from <c>diagnostics-events.jsonl</c>.</summary>
public sealed record HealthEvent(DateTimeOffset AtUtc, string Text, string State);

/// <summary>
/// The <c>health</c> section: what the diagnostics pages showed when the user exported the
/// bundle. <see cref="Cautions"/>, <see cref="Inop"/> and <see cref="Degraded"/> are the STATUS
/// page's three lists; <see cref="Recent"/> is its change log (oldest first); the node table
/// lists every non-green node by page so "which box was amber" is one lookup.
/// </summary>
public sealed record HealthSummary(
    IReadOnlyList<HealthCaution> Cautions,
    IReadOnlyList<string> Inop,
    IReadOnlyList<string> Degraded,
    DateTimeOffset? LastSnapshotUtc,
    IReadOnlyDictionary<string, string> AbnormalNodes,
    IReadOnlyList<HealthEvent> Recent,
    IReadOnlyList<string> Notes);

/// <summary>The GSX channel of the wire trace, reduced (<see cref="GsxWireReducer"/>). Absent
/// from the report when the bundle has no wire trace or the trace has no GSX line — "no
/// evidence", not "nothing happened". Shapes per GSX manual 4.1.2 pp. 269-282.</summary>
public sealed record GsxWireReport(
    DateTimeOffset? FirstFrame,
    DateTimeOffset? LastFrame,
    int FramesSent,
    int FramesReceived,
    int RepeatedFramesFolded,
    IReadOnlyList<GsxHelloSeen> Hellos,
    IReadOnlyDictionary<string, GsxVerbCount> Verbs,
    IReadOnlyList<GsxUnansweredCommand> CommandsWithoutResult,
    int Snapshots,
    IReadOnlyDictionary<string, int> PatchesByStateEntry,
    IReadOnlyDictionary<string, int> UnknownStateEntries,
    IReadOnlyList<GsxEngineEventSeen> EngineEvents,
    int StartupEvents,
    IReadOnlyDictionary<string, int> OtherEvents,
    IReadOnlyList<GsxSidSeen> StartupSids,
    IReadOnlyList<GsxGateWarning> GateSelectWarnings,
    IReadOnlyList<string> Notes);

/// <summary>One hello = one connection (p.270 §6).</summary>
public sealed record GsxHelloSeen(DateTimeOffset At, int? Protocol, bool? GsxRunning, bool? AuthRequired, IReadOnlyList<string> Capabilities);

/// <summary>How often a verb was sent, and its answers by result code (<c>ok</c>, or the
/// error code of p.281-282 §11). Sent minus the sum of the results = still unanswered.</summary>
public sealed record GsxVerbCount(int Sent, IReadOnlyDictionary<string, int> Results);

/// <summary>A command the trace never shows a result for (the client timed out, the socket
/// dropped, or the trace ended first).</summary>
public sealed record GsxUnansweredCommand(DateTimeOffset At, string Id, string Verb, string? Args);

/// <summary>An engine event (p.280 §9); <c>restarting</c> is the pre-restart heads-up.</summary>
public sealed record GsxEngineEventSeen(DateTimeOffset At, bool? GsxRunning, bool Restarting);

/// <summary><c>startup.sid</c> as GSX sent it, with its JSON type — <c>number</c> or
/// <c>string</c> (audit finding GSX-A01). One row per change; <c>source</c> is snapshot,
/// patch or event.</summary>
public sealed record GsxSidSeen(DateTimeOffset At, string Value, string JsonType, string Source);

/// <summary>An accepted <c>gate.select</c> that carried warnings (p.276 §8.14).</summary>
public sealed record GsxGateWarning(DateTimeOffset At, string? Args, string? Gate, IReadOnlyList<string> Warnings);
