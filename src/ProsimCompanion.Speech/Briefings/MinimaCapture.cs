using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Briefings;

/// <summary>Parses a spoken minima statement ("decision altitude three two zero",
/// "DH 200", "minimums six five zero feet") into the crew-entered minima model, and
/// recognizes the explicit "not briefed" refusal. Pure and deterministic.
/// <para>Since 2026-12-12 (LGTS-EFHK on rc.16, CAT II: "One zero five feet." was stored as a
/// decision altitude 29 ft below the runway): the radio-altimeter and category words name a
/// decision height, <see cref="NamesKind"/> says whether the utterance named a kind at all
/// (a bare figure defaults to a decision altitude, and the dialogue asks when that cannot be
/// right), and a category number is never part of the value ("cat two one zero five" is 105,
/// not 2105).</para></summary>
public static partial class MinimaParser
{
    // "cat two", "category three", "CAT II", "cat 2", "CAT3" - on the text as heard.
    [GeneratedRegex(@"\b(?:category|cat)[\s.\-]*(?:three|two|iii|ii|3|2)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CategoryWords();

    // Whole words only, on the normalized text: "r a" inside "our approach" is not a kind.
    [GeneratedRegex(@"\b(?:radio altimeter|rad alt|radalt|r a|ra)\b", RegexOptions.CultureInvariant)]
    private static partial Regex HeightWords();

    [GeneratedRegex(@"\b(?:d a|da|baro|barometric)\b", RegexOptions.CultureInvariant)]
    private static partial Regex AltitudeWords();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NotWord();

    private static readonly string[] NotBriefedPhrases =
        ["not briefed", "no minimums", "no minima", "standby"];

    /// <summary>Phrases the capture grammar should accept beside the digit words.</summary>
    public static IReadOnlyList<string> GrammarPhrases { get; } =
    [
        "decision altitude", "decision height", "minimum descent altitude", "minimums",
        "minima", "feet", "radio altimeter", "rad alt", "cat two", "category two", "cat three",
        "category three", .. NotBriefedPhrases,
    ];

    public static bool IsNotBriefed(string utterance)
        => NotBriefedPhrases.Any(p => utterance.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static ArrivalMinima? TryParse(string utterance)
    {
        // The category number is not the value: "cat two one zero five" read 2105, and
        // "category two decision height one zero five" read 2.
        if (string.IsNullOrWhiteSpace(utterance)
            || !NumberExtractor.TryExtract(CategoryWords().Replace(utterance, " "), out var value)
            || value is <= 0 or > 20_000)
        {
            return null;
        }

        var kind = Kind(utterance);
        return new ArrivalMinima(kind, Math.Round(value));
    }

    /// <summary>True when the utterance says which kind of minimum it is - a decision
    /// height (also by "radio altimeter", "rad alt", "R A", "cat two", "category three"), an
    /// MDA or a decision altitude. False for a bare figure ("one zero five feet").</summary>
    public static bool NamesKind(string utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance))
        {
            return false;
        }

        return NamesHeight(utterance) || NamesMda(utterance)
            || utterance.Contains("altitude", StringComparison.OrdinalIgnoreCase)
            || AltitudeWords().IsMatch(Normalized(utterance));
    }

    private static ArrivalMinimumKind Kind(string utterance)
    {
        if (NamesHeight(utterance))
        {
            return ArrivalMinimumKind.DecisionHeight;
        }

        return NamesMda(utterance) ? ArrivalMinimumKind.MinimumDescentAltitude : ArrivalMinimumKind.DecisionAltitude;
    }

    private static bool Has(string utterance, params string[] words)
        => words.Any(w => utterance.Contains(w, StringComparison.OrdinalIgnoreCase));

    // The first four as before 2026-12-12 (anywhere in the text); the new words whole only.
    private static bool NamesHeight(string utterance)
        => Has(utterance, "decision height", "d h", "dh", "radio")
            || CategoryWords().IsMatch(utterance)
            || HeightWords().IsMatch(Normalized(utterance));

    private static bool NamesMda(string utterance) => Has(utterance, "minimum descent", "m d a", "mda");

    private static string Normalized(string utterance)
        => NotWord().Replace(utterance.ToLowerInvariant(), " ").Trim();
}

/// <summary>The kind question for a bare figure that cannot be a decision altitude
/// (2026-12-12). Pure.</summary>
public static class MinimaKindQuestion
{
    /// <summary>The figure is at or below the runway: only a decision height is left, so
    /// "yes" answers it.</summary>
    public static string BelowRunway(ArrivalMinima minima)
        => $"{Digits(minima)} feet is below the runway — decision height on the radio altimeter?";

    /// <summary>No runway elevation and a figure under 200 ft: either kind is possible.</summary>
    public static string ElevationUnknown(ArrivalMinima minima)
        => $"{Digits(minima)} feet — decision height on the radio altimeter, or decision altitude?";

    /// <summary>A named decision altitude or MDA at or below the runway is refused.</summary>
    public static string Refusal(ArrivalMinima minima)
    {
        var callout = BriefingComposer.MinimaCallout(minima);
        return $"{char.ToUpperInvariant(callout[0])}{callout[1..]} is below the runway. Say the minimums again.";
    }

    public const string SayAgain = "Say the minimums again.";

    public const string StoredBelowRunway = "The stored minimum is below the runway.";

    // The digits of BriefingComposer.MinimaCallout, first letter in upper case.
    private static string Digits(ArrivalMinima minima)
    {
        ArgumentNullException.ThrowIfNull(minima);
        var digits = Callouts.Aviation.ToDigits(minima.AltitudeFt.ToString("F0", CultureInfo.InvariantCulture));
        return char.ToUpperInvariant(digits[0]) + digits[1..];
    }
}

/// <summary>The spoken second question of the minima height check
/// (<see cref="MinimaHeightCheck"/>, Core).</summary>
public static class MinimaHeightChallenge
{
    /// <summary>The second question for a value out of range: the normal read-back, then the
    /// height it gives above the runway ("Decision altitude two six three feet — that is one
    /// zero zero feet above the runway. Confirm, or say the minimums again."). Digits as in
    /// <see cref="BriefingComposer.MinimaCallout"/>.</summary>
    public static string Challenge(ArrivalMinima minima, MinimaHeightCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(minima);
        ArgumentNullException.ThrowIfNull(result);
        var callout = BriefingComposer.MinimaCallout(minima);
        callout = char.ToUpperInvariant(callout[0]) + callout[1..];
        var why = result.HeightAboveRunwayFt is { } height
            ? $"that is {Callouts.Aviation.ToDigits(Math.Abs(height).ToString("F0", System.Globalization.CultureInfo.InvariantCulture))} feet {(height < 0 ? "below" : "above")} the runway"
            : "that is high for a decision height";
        return $"{callout} — {why}. Confirm, or say the minimums again.";
    }
}

/// <summary>
/// The interactive minima sub-dialogue of the arrival brief (Prosim2FO parity): prompt →
/// capture → read back → confirm, over the exclusive-mic seam so normal routing (and a
/// running checklist) holds untouched. Never proceed past minima on an unconfirmed value —
/// confirmed or "not briefed" only; retries per settings, then the briefing speaks
/// "Minimums not briefed.". A confirmed value lands in the shared
/// <see cref="ArrivalMinimaStore"/>, arming the minimums callouts exactly like the web entry.
/// Free-form capture works best with the LAN transcription engine; the closed-grammar
/// offline engine falls back to the digit-word grammar and may time out to "not briefed".
/// What recognition heard on every turn is logged (<c>minima.heard</c>, and <c>heard</c> on
/// <c>minima.captured</c>) since 2026-12-10: at EFHK a 263 was captured for a chart 363 and
/// the session could not say whether the pilot or the recognition said it. With
/// <see cref="BriefingOptions.MinimaHeightCheckEnabled"/> a value that is not plausible for
/// the runway (<see cref="MinimaHeightCheck"/>) gets a second question before it is used.
/// <para>With no switch since 2026-12-12 (<see cref="MinimaHeightCheck.BelowRunway"/>): a
/// decision altitude or MDA at or below the runway elevation is never stored. A bare figure
/// that would be one - or a bare figure under 200 ft with no elevation - gets the kind
/// question (<see cref="MinimaKindQuestion"/>); a named one is refused; a stored one is
/// dropped and captured again.</para>
/// </summary>
public sealed class MinimaCaptureDialogue
{
    private static readonly IReadOnlyList<string> CaptureGrammar =
        [.. NumberExtractor.GrammarWords, .. MinimaParser.GrammarPhrases];

    /// <summary>The answer to the height question is "confirmed" or the minimums again.</summary>
    private static readonly IReadOnlyList<string> ChallengeGrammar =
        [.. CaptureGrammar, .. ConfirmVocabulary.All];

    private readonly IOptionsMonitor<BriefingOptions> _options;
    private readonly IMicOwnership _mic;
    private readonly ArrivalMinimaStore _minima;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<MinimaCaptureDialogue> _logger;

    /// <summary>The topic of the hearing note for the minima confirm.</summary>
    public const string HearingTopic = "minima.confirm";

    private readonly Recognition.QuestionHearingNote? _hearingNote;

    public MinimaCaptureDialogue(
        IOptionsMonitor<BriefingOptions> options,
        IMicOwnership mic,
        ArrivalMinimaStore minima,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<MinimaCaptureDialogue> logger,
        Recognition.QuestionHearingNote? hearingNote = null)
    {
        _hearingNote = hearingNote;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(minima);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _mic = mic;
        _minima = minima;
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
    }

    /// <summary>The answer to the kind question: yes / no, a kind, or the minimums again.</summary>
    private static readonly IReadOnlyList<string> KindGrammar = ChallengeGrammar;

    /// <summary>The crew entry or capture in the store, if any - for the Approach checklist's
    /// "Minimum" line, which says a value that was already there.</summary>
    public ArrivalMinima? Stored => _minima.Current;

    /// <summary>Runs the sub-dialogue with no runway elevation: the height check can only
    /// judge a decision height.</summary>
    public Task<ArrivalMinima?> RunAsync(CancellationToken cancellationToken)
        => RunAsync(null, cancellationToken);

    /// <summary>Runs the sub-dialogue and returns the confirmed minima (also stored), the
    /// pre-existing crew entry, or null for "not briefed". Skips silently when capture is
    /// disabled or the mic is already borrowed by another dialogue.</summary>
    /// <param name="runwayElevationFt">The arrival runway's elevation whenever it is known
    /// (<see cref="IArrivalRunwayElevation.ElevationFt"/>), null when it is not: the
    /// below-runway rule always uses it, the plausibility band only with
    /// <see cref="BriefingOptions.MinimaHeightCheckEnabled"/>.</param>
    public async Task<ArrivalMinima?> RunAsync(double? runwayElevationFt, CancellationToken cancellationToken)
    {
        // A crew entry from the web page (or an earlier capture) already counts as briefed -
        // unless it is a DA/MDA at or below the runway (typed, or stored before the rule):
        // that one is dropped, said, and captured again.
        if (_minima.Current is { } existing)
        {
            if (!MinimaHeightCheck.BelowRunway(existing, runwayElevationFt))
            {
                return existing;
            }

            _logger.LogWarning(
                "Stored minimum {Kind} {AltitudeFt} ft is at or below the runway ({ElevationFt} ft) - dropped",
                existing.Kind, existing.AltitudeFt, runwayElevationFt);
            RecordRejected(existing, runwayElevationFt, null, "stored-below-runway");
            _minima.Clear();
            await _arbiter.SpeakAsync(MinimaKindQuestion.StoredBelowRunway, SpeechPriority.Normal, cancellationToken)
                .ConfigureAwait(false);
        }

        var options = _options.CurrentValue;
        if (!options.MinimaCaptureEnabled)
        {
            return null;
        }

        IDisposable scope;
        try
        {
            scope = _mic.Borrow("minimaCapture");
        }
        catch (InvalidOperationException)
        {
            _logger.LogDebug("Minima capture skipped — microphone already borrowed");
            return null;
        }

        using (scope)
        {
            var timeout = TimeSpan.FromSeconds(Math.Max(5, options.MinimaListenTimeoutSeconds));
            await _arbiter.SpeakAsync("Confirm the approach minimums.", SpeechPriority.Normal, cancellationToken)
                .ConfigureAwait(false);

            // The value last read back: on any later turn a bare "confirmed" closes on it, so
            // the captain never repeats the number after an interruption (owner request
            // 2026-11-01, issue #201: the FO asked for the number twice).
            ArrivalMinima? readBack = null;
            string? readBackHeard = null;
            var readBackChallenged = false;

            // Minimums said in answer to the height question: taken as the next value without
            // another listen, and without using up a retry.
            string? carried = null;
            var attempt = 0;
            while (carried is not null || attempt <= options.MinimaMaxRetries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? heard;
                if (carried is not null)
                {
                    heard = carried;
                    carried = null;
                }
                else
                {
                    attempt++;
                    heard = await _mic.ListenAsync(CaptureGrammar, timeout, cancellationToken)
                        .ConfigureAwait(false);
                    RecordHeard("value", heard);
                }

                if (heard is null)
                {
                    continue; // timeout consumes an attempt
                }

                if (MinimaParser.IsNotBriefed(heard))
                {
                    _eventLog.Record("minima.notBriefed", new { heard });
                    return null;
                }

                var parsed = MinimaParser.TryParse(heard);
                if (parsed is null && readBack is not null && IsAffirm(heard))
                {
                    return Capture(
                        readBack, readBackChallenged ? MinimaHeightCheck.ConfirmedAfterCheck : "confirmed on the retry",
                        readBackHeard, runwayElevationFt);
                }

                if (parsed is null)
                {
                    await _arbiter.SpeakAsync("Say again the minimums.", SpeechPriority.Normal, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                // The rule with no switch: a DA/MDA at or below the runway is never stored. A
                // bare figure is asked for its kind (a CAT II decision height is said that
                // way); a named decision altitude or MDA is refused.
                var kindNamed = MinimaParser.NamesKind(heard);
                var below = MinimaHeightCheck.BelowRunway(parsed, runwayElevationFt);
                var askKind = !kindNamed && parsed.AltitudeFt <= MinimaHeightCheck.MaxDecisionHeightFt
                    && (below || (runwayElevationFt is null && parsed.AltitudeFt < MinimaHeightCheck.MinHeightFt));
                if (askKind)
                {
                    var asHeight = new ArrivalMinima(ArrivalMinimumKind.DecisionHeight, parsed.AltitudeFt);
                    readBack = null;
                    readBackHeard = null;
                    readBackChallenged = false;
                    await _arbiter.SpeakAsync(
                        below ? MinimaKindQuestion.BelowRunway(parsed) : MinimaKindQuestion.ElevationUnknown(parsed),
                        SpeechPriority.Normal, cancellationToken).ConfigureAwait(false);
                    var kindReply = await _mic.ListenAsync(KindGrammar, timeout, cancellationToken)
                        .ConfigureAwait(false);
                    RecordHeard("kind", kindReply);
                    if (kindReply is null)
                    {
                        // Below the runway only a decision height is left: a late "confirmed"
                        // closes on it.
                        if (below)
                        {
                            readBack = asHeight;
                            readBackHeard = heard;
                        }

                        continue;
                    }

                    if (MinimaParser.TryParse(kindReply) is not null || MinimaParser.IsNotBriefed(kindReply))
                    {
                        carried = kindReply;
                        continue;
                    }

                    if (MinimaParser.NamesKind(kindReply))
                    {
                        // "Decision height." / "Radio altimeter." / "Decision altitude.": the
                        // kind for the figure just said.
                        carried = $"{kindReply} {parsed.AltitudeFt.ToString("F0", CultureInfo.InvariantCulture)}";
                        continue;
                    }

                    if (below && !IsNegative(kindReply) && IsAffirm(kindReply))
                    {
                        return Capture(asHeight, MinimaHeightCheck.KindConfirmed, heard, runwayElevationFt);
                    }

                    await _arbiter.SpeakAsync(MinimaKindQuestion.SayAgain, SpeechPriority.Normal, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (below)
                {
                    RecordRejected(parsed, runwayElevationFt, heard, "below-runway");
                    readBack = null;
                    readBackHeard = null;
                    readBackChallenged = false;
                    await _arbiter.SpeakAsync(MinimaKindQuestion.Refusal(parsed), SpeechPriority.Normal, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                readBack = parsed;
                readBackHeard = heard;
                var check = options.MinimaHeightCheckEnabled
                    ? MinimaHeightCheck.Check(parsed, runwayElevationFt)
                    : null;
                readBackChallenged = check is { InRange: false };
                if (check is { InRange: false })
                {
                    await _arbiter.SpeakAsync(MinimaHeightChallenge.Challenge(parsed, check), SpeechPriority.Normal, cancellationToken)
                        .ConfigureAwait(false);
                    var reply = await _mic.ListenAsync(ChallengeGrammar, timeout, cancellationToken)
                        .ConfigureAwait(false);
                    RecordHeard("height check", reply);
                    if (reply is null)
                    {
                        continue;
                    }

                    if (MinimaParser.TryParse(reply) is not null || MinimaParser.IsNotBriefed(reply))
                    {
                        carried = reply;
                        continue;
                    }

                    if (IsAffirm(reply))
                    {
                        return Capture(parsed, MinimaHeightCheck.ConfirmedAfterCheck, heard, runwayElevationFt);
                    }
                }
                else
                {
                    await _arbiter.SpeakAsync(
                        $"{Capitalize(BriefingComposer.MinimaCallout(parsed))}, confirm?", SpeechPriority.Normal, cancellationToken)
                        .ConfigureAwait(false);
                    if (_hearingNote?.Take(HearingTopic) is { } unheard)
                    {
                        await _arbiter.SpeakAsync(unheard, SpeechPriority.Normal, cancellationToken).ConfigureAwait(false);
                    }

                    var answer = await _mic.ListenAsync(ConfirmVocabulary.All, timeout, cancellationToken)
                        .ConfigureAwait(false);
                    RecordHeard("confirm", answer);
                    if (answer is not null && IsAffirm(answer))
                    {
                        return Capture(parsed, null, heard, runwayElevationFt);
                    }
                }

                await _arbiter.SpeakAsync(
                    $"{Capitalize(BriefingComposer.MinimaCallout(parsed))} — say confirmed, or say the minimums again.",
                    SpeechPriority.Normal, cancellationToken).ConfigureAwait(false);
            }

            _eventLog.Record("minima.notBriefed", new { heard = (string?)null });
            return null;
        }
    }

    /// <summary>One listen turn of the dialogue as recognition returned it (null = nothing
    /// heard in the window), with the minimum it parses to, if any.</summary>
    private void RecordHeard(string turn, string? heard)
    {
        var parsed = heard is null ? null : MinimaParser.TryParse(heard);
        _eventLog.Record("minima.heard", new
        {
            turn,
            heard,
            kind = parsed?.Kind.ToString(),
            altitudeFt = parsed?.AltitudeFt,
            kindNamed = parsed is null ? (bool?)null : MinimaParser.NamesKind(heard!),
        });
    }

    private void RecordRejected(ArrivalMinima minima, double? runwayElevationFt, string? heard, string reason)
        => _eventLog.Record("minima.rejected", new
        {
            kind = minima.Kind.ToString(),
            altitudeFt = minima.AltitudeFt,
            runwayElevationFt,
            heard,
            reason,
        });

    private ArrivalMinima Capture(ArrivalMinima minima, string? how, string? heard, double? runwayElevationFt)
    {
        _minima.Set(minima);
        _eventLog.Record("minima.captured", new
        {
            kind = minima.Kind.ToString(),
            altitudeFt = minima.AltitudeFt,
            how,
            heard,
            runwayElevationFt,
            heightCheck = _options.CurrentValue.MinimaHeightCheckEnabled,
        });
        return minima;
    }

    private static bool IsNegative(string heard)
    {
        var words = heard.ToLowerInvariant().Split([' ', ',', '.', '!', '?'], StringSplitOptions.RemoveEmptyEntries);
        return ConfirmVocabulary.Negative.Any(n => Array.IndexOf(words, n) >= 0);
    }

    private static bool IsAffirm(string heard)
        => ConfirmVocabulary.Affirm.Any(a => heard.Contains(a, StringComparison.OrdinalIgnoreCase));

    private static string Capitalize(string text)
        => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
