using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Gsx.Automation;

/// <summary>
/// Arms GSX's pax counter (L:FSDT_GSX_NUMPASSENGERS) with the booked count once per departure
/// — GSX then boards OUR manifest (incl. any no-show randomization) instead of its own
/// SimBrief figure (predecessor: SetPaxTarget before services). Optionally also writes the
/// crew/pilot skip flags so GSX never asks the crew question. One module because two paths
/// need the identical rule: the sequencer's pump and the hail/command start
/// (<see cref="IGsxDepartureStarter"/>, issue #169 — never board on a stale LVAR count).
/// <para>The figure is asserted again while Boarding has not been called (2026-12-09, LPPT
/// rc.12): GSX puts its own SimBrief passenger figure back in the LVAR when it reloads its
/// plan — our own "new OFP" reload did that 4 s after the arming, and GSX boarded 124 against
/// a manifest of 121. A later pump writes the booked count again when GSX reads another
/// number, and the Boarding call itself asserts it first.</para>
/// </summary>
public sealed class GsxPaxTargetArmer : IDisposable
{
    private readonly IDataRefSubscription<string?> _bookedSeatString;
    private readonly ISimVars _simVars;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly IGsxDecisionLog _decisions;
    private readonly ILogger<GsxAutomationService> _logger;
    private readonly IDataRefSubscription<double> _gsxTarget;
    private bool _armed;
    private int _lastWritten;
    private int _pumpsSinceWrite;
    private int _reasserts;

    /// <summary>Pumps (3 s each) a write is given to read back before the LVAR counts as
    /// changed by GSX — the cached LVAR lags our own write.</summary>
    internal const int EchoPumps = 3;

    /// <summary>Re-assertions by the pump per departure cycle. A GSX that keeps putting its
    /// own figure back is not fought for ever. The check before the Boarding call is not
    /// under this limit: it is the one write that decides what GSX boards, and a limit used
    /// up earlier (GSX resetting the figure again and again) must not silence it.</summary>
    internal const int MaxReasserts = 5;

    public GsxPaxTargetArmer(
        IProsimDataRefs prosim,
        ISimVars simVars,
        IOptionsMonitor<GsxOptions> options,
        IGsxDecisionLog decisions,
        ILogger<GsxAutomationService> logger)
    {
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(logger);
        _simVars = simVars;
        _options = options;
        _decisions = decisions;
        _logger = logger;
        _bookedSeatString = prosim.Subscribe(ProsimDataRefNames.PaxBookedString);
        _gsxTarget = simVars.Subscribe(GsxLvarNames.NumPassengers);
    }

    public void Dispose()
    {
        _bookedSeatString.Dispose();
        _gsxTarget.Dispose();
    }

    /// <summary>The booked passenger count from ProSim's seat map — 0 while the OFP has not
    /// written the manifest yet.</summary>
    public int BookedPax() => SeatMap.Parse(_bookedSeatString.Value).Count(seat => seat);

    /// <summary>A new departure cycle: the target must be armed again.</summary>
    public void Reset()
    {
        _armed = false;
        _reasserts = 0;
    }

    /// <summary>Arms the pax target once per cycle and reports whether it is armed now (already
    /// armed counts). False = the booked map is not written yet, or MSFS is not connected —
    /// the sequencer retries on a later pump; an on-demand Boarding call must not proceed.
    /// Once armed, every further call checks that GSX still holds the figure.</summary>
    public async Task<bool> TryArmAsync()
    {
        if (_armed)
        {
            await ReassertAsync(beforeBoarding: false).ConfigureAwait(false);
            return true;
        }

        var booked = BookedPax();
        if (booked <= 0)
        {
            return false; // booked map not written yet — retry on a later pump
        }

        _armed = true;
        try
        {
            await _simVars.WriteAsync(GsxLvarNames.NumPassengers.Name, booked).ConfigureAwait(false);
            _lastWritten = booked;
            _pumpsSinceWrite = 0;
            _decisions.Record("pax target", $"armed GSX with {booked} passengers (booked manifest)");

            if (_options.CurrentValue.SkipCrewBoardingQuestion)
            {
                await _simVars.WriteAsync(GsxLvarNames.CrewNotBoarding, 1).ConfigureAwait(false);
                await _simVars.WriteAsync(GsxLvarNames.PilotsNotBoarding, 1).ConfigureAwait(false);
                await _simVars.WriteAsync(GsxLvarNames.CrewNotDeboarding, 1).ConfigureAwait(false);
                await _simVars.WriteAsync(GsxLvarNames.PilotsNotDeboarding, 1).ConfigureAwait(false);
                _decisions.Record("pax target", "crew/pilot boarding questions suppressed via LVARs");
            }

            return true;
        }
        catch (InvalidOperationException ex)
        {
            _armed = false; // MSFS not connected yet — retry on a later pump
            _logger.LogDebug("Pax target arming deferred: {Reason}", ex.Message);
            return false;
        }
    }

    /// <summary>The last check before Boarding is called: GSX must hold the booked count now,
    /// whatever it read back so far. Arms first when nothing was armed yet.</summary>
    public Task AssertBeforeBoardingAsync()
        => _armed ? ReassertAsync(beforeBoarding: true) : TryArmAsync();

    /// <summary>Writes the booked count again when GSX reads another number. A pump waits
    /// <see cref="EchoPumps"/> calls for its own write to read back; a changed manifest and
    /// the Boarding call do not wait.</summary>
    private async Task ReassertAsync(bool beforeBoarding)
    {
        var booked = BookedPax();
        if (booked <= 0)
        {
            return;
        }

        var gsx = (int)Math.Round(_gsxTarget.Value);
        if (gsx == booked)
        {
            _pumpsSinceWrite = EchoPumps; // read back — the next difference is GSX's doing
            return;
        }

        if (!beforeBoarding && booked == _lastWritten && ++_pumpsSinceWrite < EchoPumps)
        {
            return; // our own write may not have read back yet
        }

        if (!beforeBoarding && _reasserts >= MaxReasserts)
        {
            _decisions.RecordOnce(
                "pax target",
                $"GSX keeps {gsx} passengers against our {booked} after {MaxReasserts} writes — not writing again until the Boarding call");
            return;
        }

        try
        {
            await _simVars.WriteAsync(GsxLvarNames.NumPassengers.Name, booked).ConfigureAwait(false);
            _reasserts++;
            _lastWritten = booked;
            _pumpsSinceWrite = 0;
            _decisions.Record(
                "pax target",
                $"re-armed GSX with {booked} passengers — GSX had {gsx}{(beforeBoarding ? " (checked before the Boarding call)" : "")}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug("Pax target re-assert deferred: {Reason}", ex.Message);
        }
    }
}
