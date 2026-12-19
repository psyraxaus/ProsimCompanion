using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Radios;
using ProsimCompanion.Core.VoiceReference;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// "Set the correct frequency" / "tune it" / "tune ground" as an idle command (flight of
/// 2026-12-15: 24 minutes after the "Shall I tune it?" question had timed out, "Please set
/// the correct ATC frequency." got a did-not-catch). Tunes COM1 to the frequency
/// SayIntentions ATC assigned — the one the Radios tile shows and the wrong-frequency
/// question is about (<see cref="RadioStore"/>) — through the same <see cref="IRadioTuner"/>
/// and with the same confirm line as a yes to that question. A named station must be the
/// assigned one: the First Officer never picks a frequency ATC did not give. With no
/// assignment it says so in one line.
/// </summary>
public sealed class CorrectFrequencyVoiceFeature : IVoiceFeature
{
    /// <summary>The <see cref="IRadioTuner"/> reason of a tune asked for by voice.</summary>
    public const string TuneReason = "fo-voice";

    public const string EventName = "fo.tune-correct-frequency";

    public const string NoAssignmentLine = "No frequency is assigned yet, Captain.";

    private const string SpeechTag = "fo.wrong-frequency";

    // The station words a captain says, with the words an assignment may carry for them.
    private static readonly (string Said, string[] Matches)[] Stations =
    [
        ("ground", ["ground"]),
        ("tower", ["tower"]),
        ("approach", ["approach", "arrival", "director"]),
        ("departure", ["departure"]),
        ("delivery", ["delivery", "clearance"]),
        ("clearance", ["delivery", "clearance"]),
        ("center", ["center", "centre", "control", "radar"]),
        ("centre", ["center", "centre", "control", "radar"]),
    ];

    private static readonly string[] AssignedPhrases =
    [
        "set the correct frequency", "set the correct atc frequency", "tune the correct frequency",
        "tune the correct atc frequency", "set correct frequency", "tune correct frequency",
        "set the assigned frequency", "tune the assigned frequency", "tune it",
    ];

    private static readonly string[] StationPhrases = [.. Stations.Select(s => "tune " + s.Said)];

    private static readonly string[] AllPhrases = [.. AssignedPhrases, .. StationPhrases];

    private static readonly HashSet<string> Normalized =
        new(AllPhrases.Select(CommandMatcher.Normalize), StringComparer.Ordinal);

    private readonly IOptionsMonitor<SayIntentionsOptions> _options;
    private readonly RadioStore _radios;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<CorrectFrequencyVoiceFeature> _logger;
    private readonly IRadioTuner? _tuner;

    public CorrectFrequencyVoiceFeature(
        IOptionsMonitor<SayIntentionsOptions> options,
        RadioStore radios,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<CorrectFrequencyVoiceFeature> logger,
        IRadioTuner? tuner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(radios);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _radios = radios;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _tuner = tuner;
    }

    /// <summary>Roster declaration: right after the ATC requests, with their gate.</summary>
    public static VoiceFeatureDeclaration Declared { get; } = new()
    {
        Precedence = 205,
        // The captain's own radio: "tune ground" works with the FO on the walkaround, as the
        // Radios tile does (rc.20, CF; ESSA 2026-12-18: "Tune ground." got "The First
        // Officer is on the walkaround, captain." and the captain used the tile).
        AvailableWhileFoAway = true,
        Gate = VoiceFeatureGate.ByOption("sayIntentions.enabled", VoiceReferenceTextIds.OffSayIntentions),
        Description = new DescribedVoiceReference(
            "correctFrequency", "voiceReference.group.correctFrequency.title", VoiceReferenceTab.FirstOfficer, VoiceSpeaker.FirstOfficer,
            [
                new(["set the correct frequency", "tune the correct frequency", "tune it"], "voiceReference.group.correctFrequency.assigned", "Ground tuned."),
                new(["tune ground", "tune tower", "tune approach"], "voiceReference.group.correctFrequency.station", "Tower tuned."),
            ]),
    };

    VoiceFeatureDeclaration IVoiceFeature.Declaration => Declared;

    public bool Enabled => _options.CurrentValue.Enabled;

    public IEnumerable<string> Phrases => AllPhrases;

    public bool ValueParse => false;

    /// <summary>True when the words (in <see cref="CommandMatcher.Normalize"/> form, with or
    /// without courtesy words around them) ask for the assigned frequency or a station by
    /// name and carry no frequency of their own. The radio parser reads this and leaves such
    /// words alone — it would answer "Say again the frequency".</summary>
    public static bool IsRequest(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var text = CourtesyWords.Strip(normalized.Trim());
        return Normalized.Contains(text);
    }

    public bool TryHandle(string utterance)
    {
        var text = CommandMatcher.Normalize(utterance);
        if (!Normalized.Contains(text))
        {
            return false;
        }

        _ = HandleAsync(utterance, text);
        return true;
    }

    /// <summary>The whole command; internal for tests (awaited there).</summary>
    internal async Task HandleAsync(string heard, string normalized)
    {
        var radio = _radios.Snapshot();
        var assigned = radio.Assigned;
        var named = Stations.FirstOrDefault(s => normalized == "tune " + s.Said);
        if (assigned is null)
        {
            Finish(heard, named.Said, null, radio.Com1ActiveKhz, "no-assignment", NoAssignmentLine);
            return;
        }

        if (named.Said is not null && !NamesStation(assigned.Station, named.Matches))
        {
            var want = SayIntentionsFrequencyMonitor.SpeakableStation(named.Said.ToUpperInvariant());
            var have = SayIntentionsFrequencyMonitor.SpeakableStation(assigned.Station);
            var line = have.Length > 0
                ? $"No {want} frequency is assigned, Captain. ATC assigned {have}."
                : $"No {want} frequency is assigned, Captain.";
            Finish(heard, named.Said, assigned, radio.Com1ActiveKhz, "station-not-assigned", line);
            return;
        }

        var outcome = RadioTuneOutcome.NotConnected;
        try
        {
            if (_tuner is not null)
            {
                outcome = await _tuner.TuneCom1Async(assigned.Khz, TuneReason).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tune the correct frequency: COM1 tune to {Khz} kHz failed", assigned.Khz);
            outcome = RadioTuneOutcome.Failed;
        }

        Finish(heard, named.Said, assigned, radio.Com1ActiveKhz, outcome.ToString(),
            Com1TuneOfferPhrases.TuneResult(assigned.Station, outcome));
    }

    private static bool NamesStation(string station, string[] matches)
    {
        var words = CommandMatcher.Normalize(station).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return matches.Any(m => words.Contains(m, StringComparer.Ordinal));
    }

    private void Finish(string heard, string? named, RadioAssignment? assigned, int com1Khz, string outcome, string said)
    {
        _logger.LogInformation(
            "Tune the correct frequency: \"{Heard}\" -> {Outcome} (assigned {Station} {Khz} kHz)",
            heard, outcome, assigned?.Station ?? "none", assigned?.Khz ?? 0);
        _eventLog.Record(EventName, new
        {
            heard,
            namedStation = named,
            station = assigned?.Station,
            assignedKhz = assigned?.Khz,
            com1Khz,
            outcome,
            said,
        });
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            said, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(30), Tag: SpeechTag));
    }
}
