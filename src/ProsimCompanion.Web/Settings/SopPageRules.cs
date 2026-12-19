using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Web.Settings;

/// <summary>
/// The rules of the Flight Deck tables that the pilot can take lines out of (rc.20, B4).
/// <para>
/// A list of an option section is never saved empty. An empty list in settings.json has no
/// entries for the binder, and <c>AddOptionSection</c> then puts the shipped default lines back
/// (<see cref="OptionsListBinding.RestoreEmptyLists"/>): the pilot removes every line, saves,
/// and after the next reload the defaults are there again. So the last line of a table stays:
/// the page disables its Remove button and says "switch a line off to silence it". Each line
/// has its own switch for that.
/// </para>
/// The flap placard table has no Remove and no Add: it cannot be emptied.
/// </summary>
public static class SopPageRules
{
    /// <summary>True while <paramref name="lines"/> has more than one line: the last one stays.</summary>
    public static bool CanRemove<TLine>(IReadOnlyCollection<TLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Count > 1;
    }

    /// <summary>Takes <paramref name="callout"/> out of the altitude callouts, but never the last line.</summary>
    public static bool RemoveAltitudeCallout(SopOptions sop, AltitudeCallout callout)
    {
        ArgumentNullException.ThrowIfNull(sop);
        return CanRemove(sop.AltitudeCallouts) && sop.AltitudeCallouts.Remove(callout);
    }

    /// <summary>Takes <paramref name="gate"/> out of the approach gates, but never the last one.</summary>
    public static bool RemoveApproachGate(SopOptions sop, ApproachGate gate)
    {
        ArgumentNullException.ThrowIfNull(sop);
        return CanRemove(sop.ApproachGates) && sop.ApproachGates.Remove(gate);
    }
}
