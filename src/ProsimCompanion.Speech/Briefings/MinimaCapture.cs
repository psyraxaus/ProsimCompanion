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
/// recognizes the explicit "not briefed" refusal. Pure and deterministic.</summary>
public static class MinimaParser
{
    private static readonly string[] NotBriefedPhrases =
        ["not briefed", "no minimums", "no minima", "standby"];

    /// <summary>Phrases the capture grammar should accept beside the digit words.</summary>
    public static IReadOnlyList<string> GrammarPhrases { get; } =
    [
        "decision altitude", "decision height", "minimum descent altitude", "minimums",
        "minima", "feet", .. NotBriefedPhrases,
    ];

    public static bool IsNotBriefed(string utterance)
        => NotBriefedPhrases.Any(p => utterance.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static ArrivalMinima? TryParse(string utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)
            || !NumberExtractor.TryExtract(utterance, out var value)
            || value is <= 0 or > 20_000)
        {
            return null;
        }

        var kind = Kind(utterance);
        return new ArrivalMinima(kind, Math.Round(value));
    }

    private static ArrivalMinimumKind Kind(string utterance)
    {
        bool Has(params string[] words)
            => words.Any(w => utterance.Contains(w, StringComparison.OrdinalIgnoreCase));

        if (Has("decision height", "d h", "dh", "radio"))
        {
            return ArrivalMinimumKind.DecisionHeight;
        }

        if (Has("minimum descent", "m d a", "mda"))
        {
            return ArrivalMinimumKind.MinimumDescentAltitude;
        }

        return ArrivalMinimumKind.DecisionAltitude;
    }
}

/// <summary>The outcome of <see cref="MinimaHeightCheck.Check"/>.</summary>
/// <param name="InRange">False when the value is not plausible for this runway.</param>
/// <param name="HeightAboveRunwayFt">The DA/MDA minus the runway elevation; null for a decision
/// height and when the elevation is not known.</param>
public sealed record MinimaHeightCheckResult(bool InRange, double? HeightAboveRunwayFt);

/// <summary>
/// Is a captured minimum plausible for the runway? Pure. 2026-12-10, EFHK ILS 15 on rc.13: the
/// chart DA is 363 ft (DH 200), the FO captured 263 ft, read it back, heard "confirmed", and
/// "minimums" came about 100 ft above the runway (elevation 163 ft). Nothing compared the
/// value with the runway. A decision altitude or MDA is out of range when it is less than
/// <see cref="MinHeightFt"/> or more than <see cref="MaxHeightFt"/> above the runway; a
/// decision height when it is more than <see cref="MaxDecisionHeightFt"/>. Out of range is a
/// second question, never a refusal: a CAT II/III crew may mean a low value.
/// </summary>
public static class MinimaHeightCheck
{
    public const double MinHeightFt = 200;
    public const double MaxHeightFt = 1500;
    public const double MaxDecisionHeightFt = 1000;

    /// <summary>How the capture event names a value confirmed after the second question.</summary>
    public const string ConfirmedAfterCheck = "confirmed after height check";

    public static MinimaHeightCheckResult Check(ArrivalMinima minima, double? runwayElevationFt)
    {
        ArgumentNullException.ThrowIfNull(minima);
        if (minima.Kind == ArrivalMinimumKind.DecisionHeight)
        {
            return new MinimaHeightCheckResult(minima.AltitudeFt <= MaxDecisionHeightFt, null);
        }

        if (runwayElevationFt is not { } elevation)
        {
            return new MinimaHeightCheckResult(true, null);
        }

        var height = Math.Round(minima.AltitudeFt - elevation);
        return new MinimaHeightCheckResult(height is >= MinHeightFt and <= MaxHeightFt, height);
    }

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

    public MinimaCaptureDialogue(
        IOptionsMonitor<BriefingOptions> options,
        IMicOwnership mic,
        ArrivalMinimaStore minima,
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<MinimaCaptureDialogue> logger)
    {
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

    /// <summary>Runs the sub-dialogue with no runway elevation: the height check can only
    /// judge a decision height.</summary>
    public Task<ArrivalMinima?> RunAsync(CancellationToken cancellationToken)
        => RunAsync(null, cancellationToken);

    /// <summary>Runs the sub-dialogue and returns the confirmed minima (also stored), the
    /// pre-existing crew entry, or null for "not briefed". Skips silently when capture is
    /// disabled or the mic is already borrowed by another dialogue.</summary>
    /// <param name="runwayElevationFt">The arrival runway's elevation for the height check;
    /// null when it is not known.</param>
    public async Task<ArrivalMinima?> RunAsync(double? runwayElevationFt, CancellationToken cancellationToken)
    {
        // A crew entry from the web page (or an earlier capture) already counts as briefed.
        if (_minima.Current is { } existing)
        {
            return existing;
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

                readBack = parsed;
                readBackHeard = heard;
                var check = options.MinimaHeightCheckEnabled
                    ? MinimaHeightCheck.Check(parsed, runwayElevationFt)
                    : null;
                readBackChallenged = check is { InRange: false };
                if (check is { InRange: false })
                {
                    await _arbiter.SpeakAsync(MinimaHeightCheck.Challenge(parsed, check), SpeechPriority.Normal, cancellationToken)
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
        });
    }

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

    private static bool IsAffirm(string heard)
        => ConfirmVocabulary.Affirm.Any(a => heard.Contains(a, StringComparison.OrdinalIgnoreCase));

    private static string Capitalize(string text)
        => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
