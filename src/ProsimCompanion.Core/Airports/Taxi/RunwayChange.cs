using System.Text.RegularExpressions;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Airports.Taxi;

public enum RunwayChangeAction
{
    /// <summary>Say nothing.</summary>
    Nothing,

    /// <summary>The FMS still has the planned runway and another one is in use: offer the change.</summary>
    Offer,

    /// <summary>The FMS has neither the planned runway nor the one in use: somebody changed
    /// it already. State the two runways once; no offer.</summary>
    Statement,
}

/// <param name="Reason">"unknown", "fms-has-runway-in-use", "fms-is-planned", "fms-already-changed"
/// or "planned-unknown" - for the log and the event.</param>
public sealed record RunwayChangeDecision(RunwayChangeAction Action, string Reason);

/// <summary>
/// Owner rule (2026-12-13): the First Officer offers to change the runway only when the FMS
/// has not already been changed. Pure. Runways are compared as designators - 34 and 16 are
/// two runways here, since a departure uses one end.
/// </summary>
public static partial class RunwayChangeRule
{
    /// <param name="inUse">The runway(s) in use; several when an ATIS names more than one.</param>
    /// <param name="fms">The runway the FMS has; null when the FMS has none or cannot be read.</param>
    /// <param name="planned">The OFP's planned runway; null or empty when the OFP has none.</param>
    public static RunwayChangeDecision Decide(IReadOnlyList<string> inUse, string? fms, string? planned)
    {
        ArgumentNullException.ThrowIfNull(inUse);
        var fmsRunway = RunwayLocator.NormalizeIdent(fms);
        var runways = inUse.Select(RunwayLocator.NormalizeIdent).Where(r => r is not null).ToList();
        if (fmsRunway is null || runways.Count == 0)
        {
            return new(RunwayChangeAction.Nothing, "unknown");
        }

        if (runways.Contains(fmsRunway))
        {
            return new(RunwayChangeAction.Nothing, "fms-has-runway-in-use");
        }

        // Without a planned runway nobody can tell whether the FMS was changed: no offer.
        return RunwayLocator.NormalizeIdent(planned) is not { } plannedRunway ? new(RunwayChangeAction.Statement, "planned-unknown")
            : plannedRunway == fmsRunway ? new(RunwayChangeAction.Offer, "fms-is-planned")
            : new(RunwayChangeAction.Statement, "fms-already-changed");
    }

    /// <summary>The runway designators in an ATIS "active runway" text ("34", "04L, 04R",
    /// "RWY 22R"), normalised, in order.</summary>
    public static IReadOnlyList<string> RunwaysIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var found = new List<string>();
        foreach (Match match in Designator().Matches(text))
        {
            if (RunwayLocator.NormalizeIdent(match.Value) is { } runway
                && int.Parse(runway.AsSpan(0, 2), System.Globalization.CultureInfo.InvariantCulture) is >= 1 and <= 36
                && !found.Contains(runway))
            {
                found.Add(runway);
            }
        }

        return found;
    }

    /// <summary>The departure runway a taxi clearance names: "Taxi to holding point runway 34
    /// via ..." is 34. Not the runway of a hold-short or a crossing; null when the line names
    /// no holding point.</summary>
    public static string? HoldingPointRunway(string? atcText)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return null;
        }

        var match = HoldingPoint().Match(atcText);
        if (!match.Success)
        {
            return null;
        }

        var end = HoldShort().Match(atcText, match.Index);
        var part = end.Success ? atcText[match.Index..end.Index] : atcText[match.Index..];
        return TaxiRunwayNames.InAtcLine(part) is { Count: > 0 } named ? named[0] : null;
    }

    [GeneratedRegex(@"(?<![A-Z0-9])\d{1,2}[LRC]?(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Designator();

    [GeneratedRegex(@"\bholding[\s-]+point\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HoldingPoint();

    [GeneratedRegex(@"\bhold(?:ing)?[\s-]+short\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HoldShort();
}

/// <summary>What one runway offer is about; travels as the question's subject.</summary>
/// <param name="Source">"atc", "sayintentions" or "atis".</param>
public sealed record RunwayChangeOffer(string InUse, string Fms, string Planned, string Source)
{
    public string Subject => $"{InUse}|{Fms}|{Planned}|{Source}";

    public static RunwayChangeOffer? Parse(string? subject)
        => subject?.Split('|') is { Length: 4 } parts ? new RunwayChangeOffer(parts[0], parts[1], parts[2], parts[3]) : null;
}

/// <summary>
/// "Shall I set three four in the MCDU?" - the First Officer's offer when the runway in use
/// is not the planned one the FMS still has (2026-12-13). Yes or no, one minute, asked once;
/// no answer counts as no. The FO dialogue or the open-questions card answers.
/// </summary>
public sealed class RunwayChangeOfferStore : CaptainsQuestionStore<CaptainsQuestionState>
{
    public static CaptainsQuestionDefinition QuestionDefinition { get; } = new(
        "runwayChangeOffer",
        CaptainsQuestionShape.YesNo,
        TimeSpan.FromSeconds(60),
        CaptainsQuestionExpiry.CountsAsNo,
        MaxAsks: 1,
        AnswerIsFinalForCycle: false);

    public RunwayChangeOfferStore(GroundOpsSignals signals)
        : base(QuestionDefinition, CaptainsQuestionState.Empty, signals)
    {
    }

    /// <summary>Raises the question; false when one already stands.</summary>
    public bool Ask(string prompt, RunwayChangeOffer offer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentNullException.ThrowIfNull(offer);
        return !Asking.QuestionStands && Raise(prompt, subject: offer.Subject) is not null;
    }
}
