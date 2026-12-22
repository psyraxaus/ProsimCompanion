namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// The de-icing auto-request policy (<c>gsx.deice.*</c>, 2026-10-09). Until now only GSX could
/// start a de-ice (its "Ice warning" offer, answered per <see cref="GsxOptions.AutoDeIce"/>) or
/// the crew (voice / <c>gsx.requestDeice</c>). This policy lets the app decide from the
/// outside air temperature and the departure METAR whether THIS departure needs it, and either
/// put de-icing on the departure sequence itself or ask the captain first. Pure decision in
/// <c>DeiceRequestPolicy</c>; every verdict is decision-logged.
/// </summary>
public sealed class GsxDeiceOptions
{
    /// <summary><c>"off"</c> (default) never requests; <c>"ask"</c> raises a crew question
    /// ("Captain, conditions call for de-icing — request it?") the FO voices and the Status
    /// board shows; <c>"auto"</c> puts the DeIce step on the departure sequence for this cycle
    /// without asking. Unknown values read as off.</summary>
    [OptionField(FieldKind.Select, "gsxSettings.deice.autoRequest", Choices = "deiceAutoRequest")]
    public string AutoRequest { get; set; } = AutoRequestOff;

    /// <summary>De-icing is considered at or below this outside air temperature (°C). The
    /// ProSim OAT dataref is used when ProSim reports one, else the METAR temperature.</summary>
    [OptionField(FieldKind.Number, "gsxSettings.deice.oat", Suffix = "°C", Step = "0.5", Min = "-20", Max = "15", DependsOn = "AutoRequest=ask | AutoRequest=auto")]
    public double OatThresholdC { get; set; } = 3;

    /// <summary>With this on (default), a cold OAT alone is not enough: the departure METAR
    /// must also show precipitation (snow, freezing precipitation, ice pellets, rain at or
    /// below the threshold), freezing fog, or a frost-likely dew-point spread (≤ 3 °C). Off
    /// requests on the temperature alone — the "cold-soaked wing" rule some operators use.
    /// With no METAR for the departure the policy makes no request at all (no data, no call).</summary>
    [OptionField(FieldKind.Bool, "gsxSettings.deice.precipitation", DependsOn = "AutoRequest=ask | AutoRequest=auto")]
    public bool RequirePrecipitation { get; set; } = true;

    /// <summary>When the policy runs and the captain is asked (issue #166, EFHK 2026-10-10:
    /// the question fired one millisecond after "departure sequence started" — before ground
    /// prep, before the OFP, sixteen minutes before boarding — and nobody was ready for it).
    /// <c>"whenStepIsNext"</c> (default): when the DeIce step's turn comes on the departure
    /// sequence — every earlier service done, the OFP loaded, the weather known.
    /// <c>"afterBoardingComplete"</c>: on the boarding-completed edge, so the captain decides
    /// while the last services finish; the question is re-asked once when the step's turn
    /// comes if it is still unanswered.
    /// <c>"readyForPushback"</c> (rc.19, owner rule 2026-12-15: de-icing is requested only
    /// when the doors are closed and the aircraft is ready for pushback): when every
    /// passenger, service and cargo door reads closed in ProSim, the jetway and stairs are
    /// disconnected and the final loadsheet is sent — also after the departure sequence
    /// completed. The beacon pushback sequence then waits at ready-for-push until the
    /// de-icing is complete or declined.</summary>
    [OptionField(FieldKind.Select, "gsxSettings.deice.askWhen", Choices = "deiceAskWhen", DependsOn = "AutoRequest=ask | AutoRequest=auto")]
    public string AskWhen { get; set; } = AskWhenStepIsNext;

    /// <summary>Where the treatment is done (rc.19). <c>"stand"</c> (default, the behaviour
    /// until now): GSX is called at the stand. <c>"remotePad"</c>: nothing is called at the
    /// stand; the request goes to GSX after the pushback, when the tug has disconnected, and
    /// GSX's own ice-warning offer at the pushback is answered No. When GSX refuses the
    /// request there, the app says so and uses <c>stand</c> at that airport for the rest of
    /// the session.</summary>
    [OptionField(FieldKind.Select, "gsxSettings.deice.location", Choices = "deiceLocation", DependsOn = "AutoRequest=ask | AutoRequest=auto")]
    public string Location { get; set; } = LocationStand;

    /// <summary>How long an unanswered question stands before it counts as declined (source
    /// <c>timeout</c>). Silence from the FO's listen never declines — only this expiry does;
    /// the Status board buttons and "request de-icing" / "no de-icing" answer it meanwhile.</summary>
    [OptionField(FieldKind.Number, "gsxSettings.deice.timeout", Suffix = "min", Min = "1", Max = "30", DependsOn = "AutoRequest=ask | AutoRequest=auto", Advanced = true)]
    public int QuestionTimeoutMinutes { get; set; } = 5;

    /// <summary>Off by default (rc.19, 2026-12-15). On: in icing conditions (the departure
    /// METAR reports precipitation or freezing fog, or frost is likely) an unanswered question
    /// is not declined by <see cref="QuestionTimeoutMinutes"/> — it stays on the Status board,
    /// stops holding the departure sequence, and the FO asks once more at the Before Start
    /// checklist and once when pushback is requested. And after a question that WAS declined
    /// by the timeout, the FO says once "De-icing was not requested." at the pushback request.
    /// The push is never blocked.</summary>
    [OptionField(FieldKind.Bool, "gsxSettings.deice.remindWhenUnanswered", DependsOn = "AutoRequest=ask")]
    public bool RemindWhenUnanswered { get; set; }

    /// <summary>Off by default. On, the FO runs the cockpit side of the treatment the way
    /// real crews do: at the de-icing crew's Requested/Active edge "De-icing starting — packs
    /// off, ditching on", twenty seconds later a read-only check of the pack OFF lights and
    /// the DITCHING ON light with one reminder if they do not agree; at the Completed edge
    /// "De-icing complete — packs on, ditching off" with the same check. The FO never moves
    /// those switches.</summary>
    [OptionField(FieldKind.Bool, "gsxSettings.deice.packs")]
    public bool PacksProcedure { get; set; }

    public const string AutoRequestOff = "off";
    public const string AutoRequestAsk = "ask";
    public const string AutoRequestAuto = "auto";

    public const string AskWhenStepIsNext = "whenStepIsNext";
    public const string AskWhenAfterBoardingComplete = "afterBoardingComplete";
    public const string AskWhenReadyForPushback = "readyForPushback";

    public const string LocationStand = "stand";
    public const string LocationRemotePad = "remotePad";

    /// <summary>True for <see cref="AskWhenReadyForPushback"/>.</summary>
    public static bool AsksAtReadyForPushback(string? askWhen)
        => string.Equals(askWhen, AskWhenReadyForPushback, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for <see cref="LocationRemotePad"/>; every other value (the default, a
    /// typo) reads as <see cref="LocationStand"/>.</summary>
    public static bool AtRemotePad(string? location)
        => string.Equals(location, LocationRemotePad, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for <see cref="AskWhenAfterBoardingComplete"/>; every other value (the
    /// default, a typo) reads as <see cref="AskWhenStepIsNext"/>.</summary>
    public static bool AsksAfterBoarding(string? askWhen)
        => string.Equals(askWhen, AskWhenAfterBoardingComplete, StringComparison.OrdinalIgnoreCase);

    /// <summary>The question TTL the options describe, floored at one minute so a zero in the
    /// file can never decline a question the moment it is asked.</summary>
    // Not a setting: never written to settings.json (rc.22, EH).
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan QuestionTtl => TimeSpan.FromMinutes(Math.Max(1, QuestionTimeoutMinutes));
}
