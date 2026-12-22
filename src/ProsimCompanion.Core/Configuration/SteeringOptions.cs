namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// The app's own nose-wheel steering work (Flight Deck, Steering). One function in rc.21: the
/// MSFS high-speed steering cap. The fields of the planned steering function are not options
/// yet (the page shows them greyed out).
/// </summary>
public sealed class SteeringOptions : IOptionSection
{
    public static string SectionName => "steering";

    /// <summary>
    /// "MSFS nose-wheel steering" (rc.22, EC; Off by default). It replaces the switch
    /// <c>removeHighSpeedNosewheelSteering</c> of rc.21 (settings version 6 moves it). MSFS
    /// turns the nose wheel from RUDDER POSITION at any speed; the A320 does not. The app
    /// writes one MSFS SimVar, <c>NOSEWHEEL MAX STEERING ANGLE</c>, and never a rudder or
    /// steering axis (<see cref="Steering.SteeringCapCore"/>). Never in a pushback or a tow.
    /// It stops when another program writes that SimVar.
    /// </summary>
    [OptionField(FieldKind.Select, "flightDeck.steering.mode", Choices = "msfsNosewheelSteering")]
    public MsfsNosewheelSteeringMode MsfsNosewheelSteering { get; set; }

    /// <summary>"Follow ProSim's nose wheel": the MSFS limit is ProSim's nose-wheel angle
    /// plus this, degrees. 0.1 to 5; a value out of that range is taken as the nearest end.</summary>
    [OptionField(FieldKind.Number, "flightDeck.steering.followMargin", Suffix = "°", Min = "0.1", Max = "5", Step = "0.1", Advanced = true)]
    public double FollowMarginDegrees { get; set; } = DefaultFollowMarginDegrees;

    public const double DefaultFollowMarginDegrees = 0.5;
    public const double MinFollowMarginDegrees = 0.1;
    public const double MaxFollowMarginDegrees = 5;

    /// <summary>The margin the cap works with: inside its range, the default for no number.
    /// Not a setting: it is never written to settings.json (rc.22, EH - the first start of
    /// the release build wrote "effectiveFollowMarginDegrees" when it added the new option
    /// defaults; SettingsFileComputedValuesRc22Tests holds this for each options class).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double EffectiveFollowMarginDegrees
        => double.IsFinite(FollowMarginDegrees)
            ? Math.Clamp(FollowMarginDegrees, MinFollowMarginDegrees, MaxFollowMarginDegrees)
            : DefaultFollowMarginDegrees;
}

/// <summary>What the app does with the MSFS nose-wheel angle limit (rc.22, EC).</summary>
public enum MsfsNosewheelSteeringMode
{
    /// <summary>Nothing is written.</summary>
    Off,

    /// <summary>The limit is 0 above 130 kt on the ground and in the air (the switch of rc.21).</summary>
    RemoveAbove130,

    /// <summary>From 40 kt the limit is ProSim's own nose-wheel angle plus a margin; 0 from
    /// 130 kt and in the air; the MSFS value below 35 kt.</summary>
    FollowProsim,
}
