using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Sim;

/// <summary>
/// Code-level allow-list for SimVar/LVAR writes — the sim-side twin of the ProSim write gate.
/// Doubly important here because MSFS silently auto-creates unknown LVAR names as 0: an
/// unlisted (possibly misspelled) name must fail loudly at the gate, not vanish into the sim.
/// Seeded with the GSX control surface Phase 2 needs; extend deliberately per feature.
/// </summary>
public static class SimWriteGate
{
    private static readonly string[] AllowedPrefixes =
    [
        // GSX menu interaction and external-control flags (docs/integrations/gsx.md,
        // gsx-remote-api.md §8 — the write LVARs deliberately kept alongside the Remote API).
        "L:FSDT_GSX_",
        // The companion's own turnaround-progress tracking LVARs (issue #30).
        CompanionLvarNames.Prefix,
    ];

    /// <summary>Exact names (no wildcard, owner rule 2026-10-10): the SayIntentions PTT control
    /// LVARs the SI client lists under Controls → "Map PTT inside the sim" — 1 to talk, 0 to
    /// stop. Keyed from a ProSim PTT switch by the SayIntentions PTT relay.</summary>
    private static readonly string[] AllowedExact =
    [
        // GSX's "aircraft held by the tug" flag, cleared (0 only, by the pushback tick's
        // steering-release rule) when GSX leaves it set after the tug has gone — 2026-11-14,
        // GSX 4.0.23: ProSim kept the nose wheel steering disconnected for the whole taxi.
        "L:FSDT_VAR_Frozen",
        "L:SIAI_CONTROL_PTT_COM",
        "L:SIAI_CONTROL_PTT_COM1",
        "L:SIAI_CONTROL_PTT_COM2",
        "L:SIAI_CONTROL_PTT_INTERCOM1",
        "L:SIAI_CONTROL_PTT_INTERCOM2",
        "L:SIAI_CONTROL_PTT_INTERCOM3",
        "L:SIAI_CONTROL_PTT_GROUP",
        // Display & FOV page (2026-10-28, docs/plans/2026-10-28-fov-tool-design.md): after rewriting the
        // saved pilot view's InitialZoom in cameras.cfg the page nudges the sim so the new
        // zoom shows without an aircraft reload — zoom slider back to 50 %, then a cockpit
        // view reset. Camera state only; nothing that touches the aircraft.
        // The MSFS high-speed steering cap (rc.21, DE; rc.22, EC: steering.msfsNosewheelSteering,
        // Off by default): the largest nose-wheel angle, written by Core's SteeringCapService
        // only - 0 above 130 kt and in the air; in follow mode ProSim's own nose-wheel angle
        // plus a margin from 40 kt; the value read at the session start below 120 kt (35 kt
        // in follow mode) and on each stop path. A limit, NOT an axis: RUDDER POSITION and every
        // steering input stay ProSim's and are on no allow-list.
        "NOSEWHEEL MAX STEERING ANGLE",
        "COCKPIT CAMERA ZOOM",
        "CAMERA ACTION COCKPIT VIEW RESET",
    ];

    /// <summary>True when the name may be written by this application.</summary>
    public static bool IsAllowed(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (var exact in AllowedExact)
        {
            if (name.Equals(exact, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var prefix in AllowedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Throws when the name is not allow-listed for writing.</summary>
    public static void EnsureAllowed(string name)
    {
        if (!IsAllowed(name))
        {
            throw new InvalidOperationException(
                $"SimVar '{name}' is not on the sim write allow-list. Writes are gated by design — " +
                "add the name/prefix to SimWriteGate deliberately if this write is intended.");
        }
    }
}
