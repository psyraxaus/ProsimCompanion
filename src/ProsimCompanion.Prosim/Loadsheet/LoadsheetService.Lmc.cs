using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft.Acars;
using ProsimCompanion.Core.Aircraft.WeightAndBalance;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Prosim.Loadsheet;

/// <summary>
/// Last-minute changes on the final loadsheet (issue #181). Once per departure cycle, at the
/// first edge that finds a final in hand (<see cref="LmcAutoLatch"/>): boarding complete when
/// the final was issued by hand before boarding ended, else the first pushback stage before
/// the engines run (doors closed … pushing) — the standard order, where the final only lands
/// a crew-realism delay AFTER boarding complete and is computed from the live state at that
/// instant, so nothing can differ from it until later. The load actually aboard (the live
/// W&amp;B, bit-exact) against the cached final. Within tolerance → the LMC block stands under
/// the final, the FO reads it (Speech side, off the store), an ACARS "LMC" message goes to the
/// cockpit in its own slot — never over the loadsheets in 01/02 — and the FMS is NOT re-synced
/// (SYNC TO FMS picks the figures up). Beyond tolerance → the captain's "issue a revised
/// final?" question, or the revision straight away with <c>lmcAutoRevise</c>. The on-demand
/// path (<c>loadsheet.lmc</c>, the page button, "last minute change") ignores the latch.
/// </summary>
public sealed partial class LoadsheetService
{
    /// <summary>The ACARS slot the LMC text is uplinked to — beside the loadsheets, so a
    /// revised final in 02 never overwrites it and it never overwrites a loadsheet.</summary>
    public const string LmcAcarsSlot = "03";

    /// <inheritdoc />
    public Task<bool> EvaluateLastMinuteChangeAsync(CancellationToken cancellationToken = default)
        => EvaluateLmcAsync(onDemand: true, cancellationToken);

    /// <inheritdoc />
    /// <summary>The taxi fuel a final takes off the ramp weight. A first final: the OFP
    /// figure. A revised final: what is left of the figure of the final before it
    /// (<see cref="A320WeightAndBalance.RemainingTaxiFuel"/>), so the fuel burnt at the stand
    /// is not counted twice. <paramref name="standBurnKg"/> is the part taken as burnt.
    /// Pure; internal for tests.</summary>
    internal static double FinalTaxiFuel(double ofpTaxiKg, LoadsheetData? revisedFrom, WeightAndBalanceLiveState live, out double standBurnKg)
    {
        ArgumentNullException.ThrowIfNull(live);
        standBurnKg = 0;
        if (revisedFrom is null)
        {
            return ofpTaxiKg;
        }

        var fuelNow = live.FuelCenterKg + live.FuelLeftKg + live.FuelRightKg;
        var remaining = A320WeightAndBalance.RemainingTaxiFuel(revisedFrom.TaxiFuelDeductedKg, revisedFrom.FuelWeight, fuelNow);
        standBurnKg = revisedFrom.TaxiFuelDeductedKg > 0 ? revisedFrom.TaxiFuelDeductedKg - remaining : 0;
        return remaining;
    }

    public async Task<bool> GenerateRevisedFinalAsync(CancellationToken cancellationToken = default)
    {
        LoadsheetLmc? lmc;
        lock (_stateLock)
        {
            if (_cachedFinal is null || _cachedPrelimContext is null)
            {
                RecordDecision("cannot issue a revised final: no final this cycle");
                return false;
            }

            lmc = _store.Snapshot().Lmc;
            // EDNO +1: the final inherits the prelim context's edition, so bump it there.
            _cachedPrelimContext.EditionNumber++;
            _pendingRevision = lmc is { } change ? $"LMC PAX {Signed(change.Result.DeltaPax)}" : "LMC";
        }

        RecordDecision($"revised final loadsheet after last-minute change — EDNO {_cachedPrelimContext!.EditionNumber}");
        var ok = await GenerateFinalAsync(cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            _store.SetLmcDisposition(LmcDisposition.RevisionIssued);
            _eventLog.Record("loadsheet.lmc", new { outcome = "revised", edno = _cachedPrelimContext.EditionNumber });
        }

        return ok;
    }

    /// <summary>The departure edge of the automatic check (2026-11-14): the first pushback
    /// stage before the engines run. Raised on the GSX pushback tick — the evaluation (an
    /// ACARS uplink, possibly a revised final) is taken off that thread.</summary>
    private void OnPushbackProgress(PushbackStage stage)
    {
        if (!LmcAutoLatch.IsDepartureEdge(stage))
        {
            return;
        }

        var enabled = _options.CurrentValue.LmcEnabled;
        _ = Task.Run(() => RunAutomaticLmcAsync(finalExists => _lmcLatch.OnPushbackStage(stage, enabled, finalExists)));
    }

    /// <summary>One edge of the automatic check: the latch decides under the state lock (it
    /// is what keeps "once per departure cycle" across the two edges), the evaluation runs
    /// outside it.</summary>
    private async Task RunAutomaticLmcAsync(Func<bool, LmcAutoDecision> decide)
    {
        try
        {
            LmcAutoDecision decision;
            lock (_stateLock)
            {
                decision = decide(_cachedFinal is not null);
            }

            if (decision.Reason is not null)
            {
                RecordDecision(decision.Reason);
            }

            if (decision.ShouldEvaluate)
            {
                await EvaluateLmcAsync(onDemand: false, CancellationToken.None, decision.Moment).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Last-minute change evaluation failed");
        }
    }

    private async Task<bool> EvaluateLmcAsync(bool onDemand, CancellationToken cancellationToken, string moment = "OnDemand")
    {
        LoadsheetData final;
        LoadsheetContext finalContext;
        lock (_stateLock)
        {
            if (_cachedFinal is null || _cachedFinalContext is null)
            {
                RecordDecision("last-minute change: no final loadsheet this cycle");
                return false;
            }

            final = _cachedFinal;
            finalContext = _cachedFinalContext;
        }

        LoadsheetData actual;
        try
        {
            // The same taxi fuel off as the final had (2026-12-13), so the two take-off
            // weights are on one basis and an unchanged load is no change.
            actual = A320WeightAndBalance.CalculateFinal(ReadLiveState(), final.TaxiFuelDeductedKg);
        }
        catch (InvalidOperationException ex)
        {
            RecordDecision($"last-minute change aborted: {ex.Message}");
            return false;
        }

        var options = _options.CurrentValue;
        var tolerances = new LmcTolerances(Math.Max(0, options.LmcMaxPax), Math.Max(0, options.LmcMaxWeightKg), Math.Max(0, options.LmcMaxMacShift));
        var result = LmcEvaluator.Evaluate(final, actual, tolerances);
        var disposition = result.Verdict switch
        {
            LmcVerdict.NoChange => LmcDisposition.NoChange,
            LmcVerdict.WithinTolerance => LmcDisposition.Applied,
            _ => LmcDisposition.AwaitingDecision,
        };

        // Fuel burnt at the stand since the final is taxi fuel, not a change: silent on the
        // automatic path (an on-demand check still shows what it measured).
        var groundBurnOnly = !onDemand && LmcEvaluator.IsGroundBurnOnly(result);

        _eventLog.Record("loadsheet.lmc", new
        {
            verdict = result.Verdict.ToString(),
            onDemand,
            moment,
            groundBurnOnly,
            againstEdno = finalContext.EditionNumber,
            deltaPax = result.DeltaPax,
            deltaZfwKg = Math.Round(result.DeltaZfwKg),
            deltaCargoKg = Math.Round(result.DeltaCargoKg),
            deltaFuelKg = Math.Round(result.DeltaFuelKg),
            deltaTowKg = Math.Round(result.DeltaTowKg),
            macTowShift = Math.Round(result.MacTowShift, 2),
            newZfwKg = Math.Round(result.NewZfwKg),
            newTowKg = Math.Round(result.NewTowKg),
            newLawKg = Math.Round(result.NewLawKg),
            newMacZfw = Math.Round(result.NewMacZfw, 1),
            newMacTow = Math.Round(result.NewMacTow, 1),
            fuelKg = Math.Round(actual.FuelWeight),
            taxiFuelKg = Math.Round(actual.TaxiFuelDeductedKg),
            towBasis = A320WeightAndBalance.TowBasis(actual),
            reasons = result.Reasons,
            tolerances = new { tolerances.MaxPax, tolerances.MaxWeightKg, tolerances.MaxMacShift },
        });
        RecordDecision($"last-minute change {result.Verdict}: pax {Signed(result.DeltaPax)}, ZFW {result.DeltaZfwKg:+0;-0} kg, TOW {result.DeltaTowKg:+0;-0} kg, MACTOW shift {result.MacTowShift:0.00}"
            + (result.Reasons.Count > 0 ? $" — {string.Join("; ", result.Reasons)}" : ""));

        // NoChange is silent on the automatic path; an on-demand check shows "no change" on the page.
        if (result.Verdict == LmcVerdict.NoChange && !onDemand)
        {
            return true;
        }

        if (groundBurnOnly)
        {
            RecordDecision($"last-minute change: fuel {result.DeltaFuelKg:+0;-0} kg since the final with the payload unchanged — burnt at the stand, not a change");
            return true;
        }

        _store.SetLmc(new LoadsheetLmc(result, disposition, finalContext.EditionNumber, DateTimeOffset.UtcNow));

        switch (result.Verdict)
        {
            case LmcVerdict.WithinTolerance:
                await SendLmcAcarsAsync(result, caption: null, cancellationToken).ConfigureAwait(false);
                break;

            case LmcVerdict.RevisedLoadsheetRequired when options.LmcAutoRevise:
                await GenerateRevisedFinalAsync(cancellationToken).ConfigureAwait(false);
                break;

            case LmcVerdict.RevisedLoadsheetRequired:
                if (!_lmcQuestion.Ask(LmcEvaluator.QuestionPrompt(result)))
                {
                    RecordDecision("revised-final question already stands");
                }

                break;
        }

        return true;
    }

    /// <summary>The captain answered "issue a revised final?" — by voice, on the card or by
    /// the TTL (no). Yes re-runs the final with EDNO +1; no leaves the LMC block with the
    /// "flown on captain's authority" caption and sends the LMC text to the cockpit.</summary>
    private void OnLmcRevisionAnswered(object? sender, (bool Accepted, string Source) answer)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (answer.Accepted)
                {
                    await GenerateRevisedFinalAsync().ConfigureAwait(false);
                    return;
                }

                _store.SetLmcDisposition(LmcDisposition.FlownOnCaptainsAuthority);
                RecordDecision($"revised final declined ({answer.Source}) — flown on captain's authority");
                _eventLog.Record("loadsheet.lmc", new { outcome = "captains-authority", source = answer.Source });
                if (_store.Snapshot().Lmc is { } lmc)
                {
                    await SendLmcAcarsAsync(lmc.Result, LoadsheetFormatter.FlownOnCaptainsAuthorityCaption, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Revised-final answer handling failed");
            }
        });
    }

    private async Task SendLmcAcarsAsync(LmcResult result, string? caption, CancellationToken cancellationToken)
    {
        var sent = await _acars.SendAsync(new AcarsMessage
        {
            Type = "LMC",
            Header = "LAST MINUTE CHANGE",
            Id = LmcAcarsSlot,
            Accept = false,
            Content = LoadsheetFormatter.FormatLmc(result, caption),
        }, cancellationToken).ConfigureAwait(false);
        if (!sent)
        {
            RecordDecision("LMC ACARS uplink failed (the block is still on the Loadsheet page)");
        }
    }

    private static string Signed(int value) => value >= 0 ? $"+{value}" : value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
