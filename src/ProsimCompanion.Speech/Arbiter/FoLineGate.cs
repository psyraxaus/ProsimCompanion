using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using ProsimCompanion.Speech.SayIntentions;

namespace ProsimCompanion.Speech.Arbiter;

/// <summary>Why an FO line cannot be said now.</summary>
/// <param name="Reason">"checklist", "microphone", "fo-away", "radio", "takeoff-roll",
/// "landing-rollout" or "below-1000ft".</param>
/// <param name="Critical">True for the three flight states in which the FO never says an
/// advisory line: a caller that cannot wait drops the line.</param>
public sealed record FoLineHold(string Reason, bool Critical);

/// <summary>How a wait at the gate ended.</summary>
/// <param name="Clear">True: say the line now.</param>
/// <param name="Reason">The first thing the line waited for; null when it did not wait.</param>
public sealed record FoLineGateResult(bool Clear, string? Reason, TimeSpan Waited);

/// <summary>
/// When an advisory line of the First Officer may be said (2026-12-13, for the taxi lines):
/// not while a spoken checklist runs, not while a dialogue has the microphone, not
/// while the FO is on the walkaround, not while somebody is on COM1 - and never in the
/// takeoff roll, in the landing rollout or below 1,000 ft in the air. The first four are the
/// rules of the captain's questions since 2026-12-12 (CaptainsQuestionDialogue and
/// ChecklistFileErrorAnnouncer hold their own copies; those are not changed here). Every
/// collaborator is optional: one that is absent never holds a line. Since rc.21 (DB) the
/// radio does not hold a line while the pilot cannot hear it
/// (<c>sayIntentions.doNotWaitWhenAtcNotAudible</c>, off by default).
/// </summary>
public sealed class FoLineGate : IDisposable
{
    /// <summary>Below this height in the air the FO says no advisory line.</summary>
    public const double QuietBelowFt = 1000;

    internal static readonly TimeSpan WaitSlice = TimeSpan.FromSeconds(1);

    private readonly IMicOwnership? _mic;
    private readonly ChecklistActivity? _checklist;
    private readonly FoAvailabilityStore? _foAvailability;
    private readonly IFlightPhaseSource? _phase;
    private readonly IFlightDataSource? _flightData;
    private readonly RadioClearGate _radio;
    private readonly AtcAudibleGate? _atcAudible;

    public FoLineGate(
        ILogger<FoLineGate> logger,
        IMicOwnership? mic = null,
        ChecklistActivity? checklist = null,
        FoAvailabilityStore? foAvailability = null,
        IFlightPhaseSource? phase = null,
        IFlightDataSource? flightData = null,
        ISimVars? simVars = null,
        AtcAudibleGate? atcAudible = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _atcAudible = atcAudible;
        _mic = mic;
        _checklist = checklist;
        _foAvailability = foAvailability;
        _phase = phase;
        _flightData = flightData;
        _radio = new RadioClearGate(simVars, logger);
    }

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>What holds a line right now; null when it can be said.</summary>
    public FoLineHold? Hold()
    {
        var phase = _phase?.CurrentPhase ?? FlightPhase.Unknown;
        if (phase == FlightPhase.TakeoffRoll)
        {
            return new FoLineHold("takeoff-roll", Critical: true);
        }

        if (phase == FlightPhase.LandingRollout)
        {
            return new FoLineHold("landing-rollout", Critical: true);
        }

        var data = _flightData?.Sample();
        if (data is { IsValid: true, OnGround: false } && data.RadioAltitudeFt < QuietBelowFt)
        {
            return new FoLineHold("below-1000ft", Critical: true);
        }

        return _checklist?.Busy == true ? new FoLineHold("checklist", false)
            : _mic?.IsBorrowed == true ? new FoLineHold("microphone", false)
            : _foAvailability?.IsAway == true ? new FoLineHold("fo-away", false)
            // Not while the pilot cannot hear COM1 (rc.21, DB): asked only with a busy radio.
            : _radio.IsBusy && _atcAudible?.Read().Audible != false ? new FoLineHold("radio", false)
            : null;
    }

    /// <summary>Waits until nothing holds the line, at most <paramref name="maxWait"/>.</summary>
    /// <param name="dropWhenCritical">True: a critical hold ends the wait at once, not clear
    /// (an answer to a question is worth nothing a minute later).</param>
    public async Task<FoLineGateResult> WaitAsync(TimeSpan maxWait, bool dropWhenCritical, CancellationToken cancellationToken = default)
    {
        string? reason = null;
        var waited = TimeSpan.Zero;
        while (Hold() is { } hold)
        {
            reason ??= hold.Reason;
            if ((hold.Critical && dropWhenCritical) || waited >= maxWait)
            {
                return new FoLineGateResult(false, reason, waited);
            }

            await Delay(WaitSlice, cancellationToken).ConfigureAwait(false);
            waited += WaitSlice;
        }

        return new FoLineGateResult(true, reason, waited);
    }

    public void Dispose() => _radio.Dispose();
}
