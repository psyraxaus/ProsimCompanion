namespace ProsimCompanion.Core.State;

/// <summary>The set-up warnings that are active (2026-12-19). Both are off while the option
/// <c>prosim.warnMissingSetup</c> is off.</summary>
/// <param name="NoSimbriefPilotId">ProSim is connected and its EFB has no SimBrief pilot ID:
/// no OFP can be loaded (2026-12-15: a ProSim reinstall cleared the ID and the ground
/// services ran from the MCDU plan with no OFP).</param>
/// <param name="NoDutyDay">An OFP is loaded or the boarding runs and no duty day is open: the
/// leg is not in the logbook (2026-12-18: a whole leg flown like that).</param>
public sealed record SetupWarningsSnapshot(bool NoSimbriefPilotId, bool NoDutyDay)
{
    public static SetupWarningsSnapshot None { get; } = new(false, false);

    public bool Any => NoSimbriefPilotId || NoDutyDay;
}

/// <summary>Read model of the set-up warnings for the web banner. Written by the Speech
/// pillar's set-up warning service.</summary>
public sealed class SetupWarningStore : SnapshotStore<SetupWarningsSnapshot>
{
    public SetupWarningStore()
        : base(SetupWarningsSnapshot.None)
    {
    }
}

/// <summary>Everything one evaluation of the set-up warnings reads.</summary>
/// <param name="Enabled">The option <c>prosim.warnMissingSetup</c>.</param>
/// <param name="PilotId">ProSim's <c>efb.simbrief.id</c>; empty, null or "0" = not set.</param>
/// <param name="AfterDutyQuiet">The duty day was ended and no other plan came: the plan that
/// is still loaded is the flown one, not a leg without a day.</param>
public sealed record SetupWarningInputs(
    bool Enabled,
    bool ProsimConnected,
    string? PilotId,
    bool FmsPlanPresent,
    bool OfpLoaded,
    bool BoardingUnderway,
    bool DayOpen,
    bool AfterDutyQuiet);

/// <summary>What one evaluation gives: the flags, and the two one-time spoken moments.</summary>
public sealed record SetupWarningResult(SetupWarningsSnapshot Flags, bool SpeakNoPilotId, bool OfferDutyDay);

/// <summary>
/// The pure rules of the set-up warnings, clock passed in. A condition must hold for
/// <see cref="Settle"/> before it counts: at start-up ProSim has not pushed the pilot ID yet
/// and the duty day is not restored yet, and a new plan opens the day a moment after it loads.
/// </summary>
public sealed class SetupWarningCore
{
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(20);

    private DateTimeOffset? _noIdSince;
    private DateTimeOffset? _noDaySince;
    private bool _idSpoken;
    private bool _dayOffered;

    /// <summary>True when the ID text is no ID (the importer's own test).</summary>
    public static bool IsNoPilotId(string? pilotId)
        => string.IsNullOrWhiteSpace(pilotId) || pilotId.Trim() == "0";

    public SetupWarningResult ProcessTick(SetupWarningInputs inputs, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var noId = Held(inputs.Enabled && inputs.ProsimConnected && IsNoPilotId(inputs.PilotId), ref _noIdSince, nowUtc);
        // Once by voice, when a plan is in the MCDU and no OFP came for it. Another plan
        // after this one (the MCDU was cleared between) is another once.
        var planWithoutOfp = noId && inputs.FmsPlanPresent && !inputs.OfpLoaded;
        if (!noId || !inputs.FmsPlanPresent)
        {
            _idSpoken = false;
        }

        var speakId = planWithoutOfp && !_idSpoken;
        _idSpoken |= speakId;

        var noDay = Held(
            inputs.Enabled && !inputs.DayOpen && !inputs.AfterDutyQuiet && (inputs.OfpLoaded || inputs.BoardingUnderway),
            ref _noDaySince, nowUtc);
        if (!noDay && _noDaySince is null)
        {
            _dayOffered = false;
        }

        var offer = noDay && !_dayOffered;
        _dayOffered |= offer;

        return new SetupWarningResult(new SetupWarningsSnapshot(noId, noDay), speakId, offer);
    }

    private static bool Held(bool condition, ref DateTimeOffset? since, DateTimeOffset nowUtc)
    {
        if (!condition)
        {
            since = null;
            return false;
        }

        since ??= nowUtc;
        return nowUtc - since.Value >= Settle;
    }
}
