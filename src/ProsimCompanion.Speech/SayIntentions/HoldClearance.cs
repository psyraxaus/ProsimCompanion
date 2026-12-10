using System.Text.RegularExpressions;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>What an ATC line says about a holding pattern.</summary>
public enum HoldClearanceKind
{
    None,

    /// <summary>"Hold at LAKUT as published…"</summary>
    Enter,

    /// <summary>"Cleared to leave the hold at LAKUT. Resume your arrival."</summary>
    Leave,
}

/// <summary>Reads a hold clearance out of an airborne ATC line (pure). Ground wording —
/// "hold short", "holding point", "hold position" — is not a holding pattern.</summary>
public static partial class HoldClearance
{
    public static HoldClearanceKind Classify(string? atcText)
    {
        if (string.IsNullOrWhiteSpace(atcText))
        {
            return HoldClearanceKind.None;
        }

        if (LeaveRegex().IsMatch(atcText))
        {
            return HoldClearanceKind.Leave;
        }

        var airborne = GroundRegex().Replace(atcText, " ");
        return EnterRegex().IsMatch(airborne) ? HoldClearanceKind.Enter : HoldClearanceKind.None;
    }

    [GeneratedRegex(@"\b(leave|leaving|exit|exiting|depart|cancel)\b[^.?!]*\bhold(ing)?\b|\bhold(ing)?\s+(is\s+)?cancell?ed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeaveRegex();

    [GeneratedRegex(@"\bhold(ing)?\s+(short|point|position|for\s+release)\b|\bholding\s+points?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroundRegex();

    [GeneratedRegex(@"\b(hold|holding)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnterRegex();
}

/// <summary>The hold edges the FO's radio work hears, for other voice modules (the cabin's
/// "ready for landing" report comes again after a hold). Raised on the radio thread.</summary>
public sealed class HoldSignal
{
    /// <summary>A hold clearance (<see cref="HoldClearanceKind.Enter"/>) or the clearance to
    /// leave it (<see cref="HoldClearanceKind.Leave"/>) was heard on COM1.</summary>
    public event Action<HoldClearanceKind>? Heard;

    public void Raise(HoldClearanceKind kind)
    {
        if (kind != HoldClearanceKind.None)
        {
            Heard?.Invoke(kind);
        }
    }
}
