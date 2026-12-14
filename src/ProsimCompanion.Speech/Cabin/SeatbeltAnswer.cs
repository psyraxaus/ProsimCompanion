using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Cabin;

/// <summary>What the captain's words about the seat belt signs are. Pure.</summary>
public enum SeatbeltWordsKind
{
    /// <summary>Not about the seat belt signs: route as usual.</summary>
    None,

    /// <summary>"Not yet." - the advice is declined.</summary>
    NotYet,

    /// <summary>"Seat belts on." - the captain states the signs are on.</summary>
    StatedOn,
}

/// <summary>
/// The words of the two answers that were rejected on 2026-12-14 (rc.19, W11): "Not yet."
/// to "Seat belt signs, captain?" at 02:09:33Z ("Repeat please") and the statement "Seat
/// belts on." at 02:11:23Z ("Say again?"). Whole utterances only: after the courtesy words
/// are taken from the edges (<see cref="CourtesyWords.Strip"/>) nothing may be left but one
/// of these phrases - "not yet, gear down" and "seat belts on and landing lights on" are not
/// answers and go to the commands (the decline-matcher rule of the review of 2026-12-11).
/// </summary>
public static class SeatbeltWords
{
    private static readonly string[] NotYet =
    [
        "not yet", "negative not yet", "no not yet", "not just yet", "not yet captain",
    ];

    private static readonly string[] StatedOn =
    [
        "seat belts on", "seat belt signs on", "seat belt sign on", "seat belts are on", "seat belt signs are on",
        "seatbelts on", "seatbelt signs on", "seatbelt sign on", "seatbelts are on", "seatbelt signs are on",
    ];

    /// <summary>Classifies an utterance in <see cref="CommandMatcher.Normalize"/> form.</summary>
    public static SeatbeltWordsKind Classify(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var text = CourtesyWords.Strip(normalized.Trim());
        return NotYet.Contains(text, StringComparer.Ordinal) ? SeatbeltWordsKind.NotYet
            : StatedOn.Contains(text, StringComparer.Ordinal) ? SeatbeltWordsKind.StatedOn
            : SeatbeltWordsKind.None;
    }
}

/// <summary>The captain's words about the seat belt signs, for the utterance router.</summary>
public interface ISeatbeltAnswer
{
    /// <summary>True when <paramref name="heard"/> was taken (and answered). False: route it
    /// as usual.</summary>
    bool TryTake(string heard);
}

/// <summary>
/// Answers the captain's seat-belt words (rc.19, W11). "Not yet" is an answer only inside
/// <see cref="AnswerWindow"/> after the advice "Seat belt signs, captain?" - at any other
/// time it is not about the signs. "Seat belts on" is a statement the FO repeats only while
/// the SIGNS switch really reads ON; with the signs off the words go the ordinary way, so the
/// FO never confirms a state that is not there. Speak-only: nothing is written.
/// </summary>
public sealed class SeatbeltAnswerService : ISeatbeltAnswer
{
    /// <summary>How long after the advice "not yet" is its answer.</summary>
    public static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(90);

    public const string DeclineAcknowledgement = "Copied.";
    public const string StatementReadback = "Seat belts on.";

    private readonly IFlightDataSource _flightData;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SeatbeltAnswerService> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private DateTimeOffset? _adviceAt;

    public SeatbeltAnswerService(
        IFlightDataSource flightData,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<SeatbeltAnswerService> logger,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(flightData);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _flightData = flightData;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The advice was just queued (the turbulence cabin service).</summary>
    public void NoteAdvice()
    {
        lock (_gate)
        {
            _adviceAt = _time.GetUtcNow();
        }
    }

    public bool TryTake(string heard)
    {
        ArgumentNullException.ThrowIfNull(heard);
        var kind = SeatbeltWords.Classify(CommandMatcher.Normalize(heard));
        switch (kind)
        {
            case SeatbeltWordsKind.NotYet:
                double sinceAdvice;
                lock (_gate)
                {
                    if (_adviceAt is not { } at || _time.GetUtcNow() - at > AnswerWindow)
                    {
                        return false; // no advice to answer
                    }

                    sinceAdvice = (_time.GetUtcNow() - at).TotalSeconds;
                    _adviceAt = null; // answered once
                }

                Answer(heard, "declined", DeclineAcknowledgement, Math.Round(sinceAdvice));
                return true;

            case SeatbeltWordsKind.StatedOn:
                if (_flightData.Sample().SeatbeltSignsMode != 1)
                {
                    return false; // the signs are not on: not confirmed
                }

                lock (_gate)
                {
                    _adviceAt = null; // the advice is settled
                }

                Answer(heard, "stated-on", StatementReadback, null);
                return true;

            default:
                return false;
        }
    }

    private void Answer(string heard, string kind, string line, double? sinceAdviceSec)
    {
        _logger.LogInformation("\"{Heard}\" taken as a seat-belt answer ({SeatbeltAnswer})", heard, kind);
        _eventLog.Record("cabin.seatbelt-answer", new { kind, heard, said = line, sinceAdviceSec });
        _ = SayAsync(line);
    }

    private async Task SayAsync(string line)
    {
        try
        {
            await _arbiter.EnqueueAsync(new SpeechRequest(line, SpeechPriority.Normal, Tag: "cabin.seatbelts.answer", Ttl: TimeSpan.FromSeconds(15)))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Seat-belt answer line failed");
        }
    }
}
