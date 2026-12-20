namespace ProsimCompanion.Core.Radios;

/// <summary>Where "can the pilot hear VHF1?" is read (option <c>sayIntentions.atcAudibleSource</c>).</summary>
public enum AtcAudibleSource
{
    /// <summary>The pilot's Audio Control Panel in ProSim: the VHF1 receive latch and volume.</summary>
    Acp,

    /// <summary>The mute of the VoiceMeeter strip or bus that the Audio Control mapping binds to VHF1.</summary>
    VoiceMeeter,

    /// <summary>Both: one of them that says "not audible" is enough.</summary>
    Both,
}

/// <summary>The answer to "can the pilot hear ATC on VHF1 now?".</summary>
/// <param name="Audible">False only when a source says so. With no reading the answer is
/// true: a line then waits for ATC as it did before.</param>
/// <param name="Basis">Why: <c>acp-latch</c> (the VHF1 receive latch is off),
/// <c>acp-volume</c> (the VHF1 volume is at zero), <c>voicemeeter-mute</c> (the mapped strip
/// or bus is muted), <c>audible</c> (a source was read and none says "not audible"),
/// <c>unknown</c> (no source had a reading), <c>option-off</c> or <c>no-source</c>.</param>
public readonly record struct AtcAudibility(bool Audible, string Basis)
{
    public const string AcpLatch = "acp-latch";
    public const string AcpVolume = "acp-volume";
    public const string VoiceMeeterMute = "voicemeeter-mute";
    public const string Heard = "audible";
    public const string Unknown = "unknown";
    public const string OptionOff = "option-off";
    public const string NoSource = "no-source";

    /// <summary>The answer when nothing was asked or nothing is known.</summary>
    public static AtcAudibility Assumed(string basis) => new(true, basis);
}

/// <summary>
/// "Is ATC audible?" (rc.21, DB) for the rules that make a spoken line wait for the radio.
/// The Audio project answers from the pilot's ACP and from the VoiceMeeter mapping; Speech
/// sees this interface only (feature projects do not reference each other). Read only: an
/// implementation never writes to the aircraft or to a mixer. Owner rule: this answers
/// "can the pilot hear it?" and never "is ATC talking?" - that comes from SayIntentions.
/// </summary>
public interface IAtcAudibilitySource
{
    /// <summary>The answer now. Cheap: called for each look at a waiting line. Never throws.</summary>
    AtcAudibility Read(AtcAudibleSource source);
}
