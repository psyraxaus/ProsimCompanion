using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;

namespace ProsimCompanion.Speech.Checklists;

/// <summary>
/// The ECAM F/CTL page for the spoken Flight Control Check (owner request, rc.19 2026-12-15;
/// <c>speech.fctlPageForControlCheck</c>, off by default). At the start of the check the FO
/// presses the F/CTL button unless its light is already on; at the end the FO presses it
/// again, only when this class selected the page and the light is still on - so the SD is
/// back on its normal page and a page the pilot selected is left alone.
/// <para>The button is a momentary press through <see cref="IProsimDataRefs.PressMomentaryAsync"/>
/// (ProSim's own press-and-release): the switch is never left at 1. The light is one cached
/// subscription, never polled on the wire.</para>
/// </summary>
public sealed class FctlPageSelector : IDisposable
{
    /// <summary>How long the light is given to follow a press before the result is logged.</summary>
    internal static readonly TimeSpan ConfirmWait = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long the first read waits for ProSim's first value of the light.</summary>
    internal static readonly TimeSpan FirstValueWait = TimeSpan.FromMilliseconds(1000);

    private static readonly TimeSpan FirstValuePoll = TimeSpan.FromMilliseconds(100);

    private readonly IProsimDataRefs _dataRefs;
    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FctlPageSelector> _logger;
    private readonly object _gate = new();
    private IDataRefSubscription<double>? _light;
    private bool _selectedByUs;

    public FctlPageSelector(
        IProsimDataRefs dataRefs,
        IOptionsMonitor<SpeechOptions> options,
        JsonlEventLog eventLog,
        ILogger<FctlPageSelector> logger)
    {
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _dataRefs = dataRefs;
        _options = options;
        _eventLog = eventLog;
        _logger = logger;
    }

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public void Dispose()
    {
        lock (_gate)
        {
            _light?.Dispose();
            _light = null;
        }
    }

    /// <summary>The light as ProSim reports it: true = on, false = off, null = no value yet
    /// or a stale one.</summary>
    internal bool? Lit()
    {
        IDataRefSubscription<double> light;
        lock (_gate)
        {
            light = _light ??= _dataRefs.Subscribe(ProsimDataRefNames.EcamFctlIndicator);
        }

        if (light.LastUpdatedUtc is null || light.IsStale || light.RawValue is null)
        {
            return null;
        }

        return light.Value != 0;
    }

    /// <summary>The light, with a short wait for its first value: the subscription is made on
    /// the first read (a constructor must not touch the feed), and a light that is ON must
    /// not be read as "not known" and pressed off.</summary>
    internal async Task<bool?> LitWhenKnownAsync(CancellationToken cancellationToken)
    {
        for (var waited = TimeSpan.Zero; ; waited += FirstValuePoll)
        {
            if (Lit() is { } lit)
            {
                return lit;
            }

            if (waited >= FirstValueWait)
            {
                return null;
            }

            await Delay(FirstValuePoll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The start of the check. Never throws: the check goes on without the page.</summary>
    public async Task SelectAsync(CancellationToken cancellationToken)
    {
        _selectedByUs = false;
        if (!_options.CurrentValue.FctlPageForControlCheck)
        {
            return;
        }

        try
        {
            var before = await LitWhenKnownAsync(cancellationToken).ConfigureAwait(false);
            if (before == true)
            {
                Record("start", "already-lit", before, before);
                return;
            }

            await _dataRefs.PressMomentaryAsync(ProsimDataRefNames.EcamFctl, cancellationToken).ConfigureAwait(false);
            _selectedByUs = true;
            await Delay(ConfirmWait, cancellationToken).ConfigureAwait(false);
            Record("start", "pressed", before, Lit());
        }
        catch (OperationCanceledException)
        {
            // The checklist was cancelled; RestoreAsync still runs from the caller's finally.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ECAM F/CTL page select failed");
            Record("start", "failed", null, null);
        }
    }

    /// <summary>The end of the check (completed, skipped or aborted). Runs on its own token:
    /// a cancelled checklist must still give the SD back.</summary>
    public async Task RestoreAsync()
    {
        if (!_selectedByUs)
        {
            return;
        }

        _selectedByUs = false;
        try
        {
            var before = Lit();
            if (before != true)
            {
                // Not lit (the pilot changed the page) or not readable: a press now could
                // SELECT the page instead of leaving it.
                Record("end", before == false ? "not-lit" : "light-unknown", before, before);
                return;
            }

            await _dataRefs.PressMomentaryAsync(ProsimDataRefNames.EcamFctl, CancellationToken.None).ConfigureAwait(false);
            await Delay(ConfirmWait, CancellationToken.None).ConfigureAwait(false);
            Record("end", "pressed", before, Lit());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ECAM F/CTL page return failed");
            Record("end", "failed", null, null);
        }
    }

    private void Record(string moment, string action, bool? litBefore, bool? litAfter)
    {
        _logger.LogInformation(
            "Flight control check: ECAM F/CTL page at {Moment}: {FctlAction} (light {LitBefore} → {LitAfter})",
            moment, action, litBefore, litAfter);
        _eventLog.Record("controlcheck.fctl-page", new { moment, action, litBefore, litAfter });
    }
}
