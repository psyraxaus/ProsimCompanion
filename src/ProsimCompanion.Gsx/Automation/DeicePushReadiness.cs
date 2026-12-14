using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;

namespace ProsimCompanion.Gsx.Automation;

/// <summary>
/// "Is the aircraft ready for pushback?" as the de-icing policy asks it with
/// <c>gsx.deice.askWhen = readyForPushback</c> (rc.19, owner rule 2026-12-15: de-icing is
/// requested only when the doors are closed and the aircraft is ready for pushback).
/// </summary>
/// <param name="OpenDoors">The doors that read open in ProSim, as labels ("1L", "FWD CGO");
/// empty when all are closed.</param>
/// <param name="DoorsKnown">False while ProSim does not report every door (no feed, stale):
/// a door that cannot be read is not a closed door.</param>
/// <param name="BridgeGone">The GSX jetway and stairs both read disconnected (not docked,
/// not moving).</param>
/// <param name="FinalLoadsheetSent">The final loadsheet is sent.</param>
public sealed record DeicePushReadiness(
    IReadOnlyList<string> OpenDoors,
    bool DoorsKnown,
    bool BridgeGone,
    bool FinalLoadsheetSent)
{
    /// <summary>True when all three hold — the policy may decide now.</summary>
    public bool Ready => DoorsKnown && OpenDoors.Count == 0 && BridgeGone && FinalLoadsheetSent;

    /// <summary>What is still missing, for the decision log; empty when ready.</summary>
    public string Missing()
    {
        var missing = new List<string>(3);
        if (!DoorsKnown)
        {
            missing.Add("door state not known");
        }
        else if (OpenDoors.Count > 0)
        {
            missing.Add("door open: " + string.Join(" ", OpenDoors));
        }

        if (!BridgeGone)
        {
            missing.Add("jetway or stairs connected");
        }

        if (!FinalLoadsheetSent)
        {
            missing.Add("final loadsheet not sent");
        }

        return string.Join("; ", missing);
    }
}

/// <summary>Reads <see cref="DeicePushReadiness"/>; an interface so the policy shell is
/// tested without a sim.</summary>
public interface IDeicePushReadinessSource
{
    DeicePushReadiness Read();
}

/// <summary>
/// The live reading. Doors: the eleven ProSim door datarefs (<see cref="DoorStateReader"/>) —
/// the real state, not "the sequence closed them" (2026-12-14: door 1L reopened after the
/// pushback sequence had closed it). Without the reader (ProSim services not composed) the
/// seven doors the GSX door service tracks answer. Jetway and stairs: the GSX mirror — a
/// docked one reads Active or Completed, a moving one Requested.
/// </summary>
public sealed class DeicePushReadinessSource : IDeicePushReadinessSource
{
    private readonly IGsxRemoteApi _api;
    private readonly LoadsheetStore _loadsheets;
    private readonly IPushbackGroundActions _ground;
    private readonly DoorStateReader? _doors;

    public DeicePushReadinessSource(
        IGsxRemoteApi api,
        LoadsheetStore loadsheets,
        IPushbackGroundActions ground,
        DoorStateReader? doors = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(loadsheets);
        ArgumentNullException.ThrowIfNull(ground);
        _api = api;
        _loadsheets = loadsheets;
        _ground = ground;
        _doors = doors;
    }

    public DeicePushReadiness Read()
    {
        IReadOnlyList<string> open;
        bool known;
        if (_doors is not null)
        {
            var doors = _doors.Read();
            known = doors.All(d => d.Known);
            open = [.. doors.Where(d => d.Open).Select(d => d.Label)];
        }
        else
        {
            known = true;
            open = _ground.AnyDoorOpen ? ["door"] : [];
        }

        var services = _api.Mirror.Services;
        return new DeicePushReadiness(
            open,
            known,
            BridgeGone(services.GetValueOrDefault(GsxServiceIds.OperateJetways)?.State, services.GetValueOrDefault(GsxServiceIds.OperateStairs)?.State),
            _loadsheets.Snapshot().Final.Status == LoadsheetSlotStatus.Sent);
    }

    /// <summary>True when neither the jetway nor the stairs are docked or moving. Pure.</summary>
    public static bool BridgeGone(GsxServiceState? jetway, GsxServiceState? stairs)
        => !Attached(jetway) && !Attached(stairs);

    private static bool Attached(GsxServiceState? state)
        => state is GsxServiceState.Active or GsxServiceState.Completed or GsxServiceState.Requested;
}
