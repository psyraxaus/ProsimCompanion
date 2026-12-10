namespace ProsimCompanion.Core.Debrief;

/// <summary>Debrief length: Brief speaks the highlights, Full appends the activity counts.</summary>
public enum DebriefVerbosity
{
    Brief,
    Full,
}

/// <summary>One stabilized-approach gate outcome, extracted from the session event log.</summary>
public sealed record GateFact(string Name, double AglFt, string Result, string? FailingCriterion);

/// <summary>One abnormal handled in the session. This codebase's failure monitor is
/// detect-and-report (no ECAM action tracking yet), so only the title and whether the
/// condition cleared are recoverable from the log.</summary>
public sealed record AbnormalFact(string Title, bool Cleared);

/// <summary>
/// The deterministic fact set for the post-flight debrief and the logbook fold, extracted
/// from the session event log with no model involvement. Every value traces to a logged
/// event; anything the log doesn't contain stays null/empty and is simply omitted
/// (confirmed-or-omitted).
/// </summary>
/// <summary>The cruise burn against the plan, from the flight's <c>fuel.burn-check</c>
/// events (2026-12-09: about 400 kg/h against 2,200 planned and the debrief called the burn
/// as expected): the stretch furthest outside the tolerance when there was one, else the
/// last stretch judged.</summary>
/// <param name="Outside">At least one stretch was outside the tolerance.</param>
public sealed record FuelBurnFact(bool Outside, double MeasuredKgh, double PlannedKgh, double DeviationPercent)
{
    /// <summary>The figure as the debrief says it: to the nearest hundred.</summary>
    public static double Hundreds(double kgPerHour) => Math.Round(Math.Max(0, kgPerHour) / 100.0) * 100.0;
}

public sealed record DebriefFacts(
    int? BlockMinutes,
    int? FlightMinutes,
    double? LiftoffIasKt,
    double? TouchdownGroundSpeedKt,
    IReadOnlyList<GateFact> Gates,
    int CalloutsFired,
    int SpeechSuppressed,
    int ChecklistsCompleted,
    IReadOnlyList<string> ChecklistNames,
    double? StartFobKg,
    double? FinalFobKg,
    double? FuelUsedKg,
    IReadOnlyList<string> Advisories,
    int Degradations,
    IReadOnlyList<AbnormalFact> Abnormals,
    string? Origin = null,
    string? Destination = null,
    string? DepartureRunway = null,
    string? ArrivalRunway = null,
    int CabinReports = 0,
    int DefectsRaised = 0,
    int DefectsRectified = 0,
    int DefectsCarried = 0,
    int RadioTunes = 0,
    int MemoryDrills = 0,
    double? TouchdownVerticalSpeedFpm = null,
    double? TouchdownIasKt = null,
    double? TouchdownPitchDeg = null,
    int? Bounces = null,
    DateTimeOffset? OffBlocksUtc = null,
    DateTimeOffset? TakeoffUtc = null,
    DateTimeOffset? LandingUtc = null,
    DateTimeOffset? OnBlocksUtc = null,
    bool TakeoffUnknown = false,
    bool Diverted = false,
    string? PlannedDestination = null,
    string? DiversionReason = null,
    DateTimeOffset? ScheduledOutUtc = null,
    DateTimeOffset? ScheduledInUtc = null,
    string? DelayCode = null,
    int? DelayMinutes = null,
    bool? OnTime = null,
    int RejectedTakeoffs = 0,
    string? FoName = null,
    string? Scenario = null,
    FuelBurnFact? FuelBurn = null)
{
    public static DebriefFacts Empty { get; } = new(
        null, null, null, null, [], 0, 0, 0, [],
        null, null, null, [], 0, []);

    /// <summary>True when there's enough logged to be worth speaking or folding.</summary>
    public bool HasData =>
        BlockMinutes is not null || FlightMinutes is not null || Gates.Count > 0
        || CalloutsFired > 0 || ChecklistsCompleted > 0 || FinalFobKg is not null
        || Advisories.Count > 0 || Abnormals.Count > 0
        || DefectsRaised > 0 || DefectsRectified > 0;
}
