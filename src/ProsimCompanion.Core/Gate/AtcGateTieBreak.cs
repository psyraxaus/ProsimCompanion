using ProsimCompanion.Core.Airports.Parking;

namespace ProsimCompanion.Core.Gate;

/// <summary>What the gate ATC named is, beside the gate the pilot queued.</summary>
public enum AtcGateTie
{
    /// <summary>No help: the pilot's gate is not in doubt, or ATC's gate is none of its stands.</summary>
    None,

    /// <summary>ATC named the stand the pilot's gate already resolves to.</summary>
    SameStand,

    /// <summary>The pilot's gate has more than one stand and ATC named one of the others.</summary>
    AtcNamesTheAlternative,
}

/// <summary>
/// The tie-break for an arrival gate with more than one stand (2026-12-19). ESSA 2026-12-18:
/// the pilot's "38" resolved Ambiguous ("Gate 38", alternative "Gate F38"), SayIntentions
/// assigned "TERMINAL 5 GATE F38" and the rule "the pilot's gate wins" discarded the one
/// source that could decide. Pure, for tests.
/// </summary>
public static class AtcGateTieBreak
{
    public static AtcGateTie Decide(ParkingMatch? pilot, ParkingMatch? atc)
    {
        if (pilot is null || atc is null || pilot.Confidence != ParkingMatchConfidence.Ambiguous)
        {
            return AtcGateTie.None;
        }

        if (atc.Parking.Identity == pilot.Parking.Identity)
        {
            return AtcGateTie.SameStand;
        }

        return pilot.Alternatives.Any(a => a.Identity == atc.Parking.Identity)
            ? AtcGateTie.AtcNamesTheAlternative
            : AtcGateTie.None;
    }
}
