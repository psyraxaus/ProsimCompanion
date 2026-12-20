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
    /// "Remove MSFS nosewheel steering above 130 kt" (rc.21, DE; off by default). MSFS still
    /// steers the nose wheel about 1.5 degrees from the rudder channel above 130 kt. With this
    /// on the app writes the MSFS SimVar <c>NOSEWHEEL MAX STEERING ANGLE</c> to 0 above 130 kt
    /// on the ground and in the air, and writes the value it read at the start of the session
    /// back below 120 kt and on each stop path (<see cref="Steering.SteeringCapCore"/>). Never
    /// in a pushback or a tow. It stops when another program writes that SimVar.
    /// </summary>
    [OptionField(FieldKind.Bool, "flightDeck.steering.removeHighSpeed")]
    public bool RemoveHighSpeedNosewheelSteering { get; set; }
}
