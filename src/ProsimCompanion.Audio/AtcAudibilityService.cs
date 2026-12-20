using Microsoft.Extensions.Options;
using ProsimCompanion.Audio.Acp;
using ProsimCompanion.Audio.Backends.VoiceMeeter;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Radios;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Audio;

/// <summary>
/// "Can the pilot hear VHF1?" (rc.21, DB) from what the audio pillar reads already: the VHF1
/// receive latch and volume of the pilot's own Audio Control Panel (<c>speech.pilotSeat</c>:
/// left = captain, right = first officer), and - when the VoiceMeeter backend is in use and
/// its mapping binds VHF1 of that panel - the mute of that strip or bus. Read only. A value
/// that never arrived, a stale one, or a VoiceMeeter that is not running is "unknown", never
/// "not audible": a line then waits for ATC as before. Panel power is not read: a panel
/// with no power says nothing about what the pilot's headset plays. With the AUDIO SWITCHING
/// selector on CAPT 3 or F/O 3 the panel that is read is the observer's (ACP3); the
/// VoiceMeeter mapping that is read stays the one of the pilot's own panel.
/// </summary>
public sealed class AtcAudibilityService : IAtcAudibilitySource
{
    /// <summary>One answer serves every look at a waiting line in this time (the speech
    /// queue looks each 100 ms for each line that waits).</summary>
    internal static readonly TimeSpan CacheFor = TimeSpan.FromMilliseconds(250);

    private readonly AcpChannelFeed _feed;
    private readonly VoiceMeeterRemote _voiceMeeter;
    private readonly AudioStatusStore _status;
    private readonly IOptionsMonitor<SpeechOptions> _speech;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private (AtcAudibleSource Source, AcpSide Side, DateTimeOffset AtUtc, AtcAudibility Answer)? _last;

    public AtcAudibilityService(
        AcpChannelFeed feed,
        VoiceMeeterRemote voiceMeeter,
        AudioStatusStore status,
        IOptionsMonitor<SpeechOptions> speech)
        : this(feed, voiceMeeter, status, speech, () => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>The clock is given (tests).</summary>
    public AtcAudibilityService(
        AcpChannelFeed feed,
        VoiceMeeterRemote voiceMeeter,
        AudioStatusStore status,
        IOptionsMonitor<SpeechOptions> speech,
        Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(voiceMeeter);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(clock);
        _feed = feed;
        _voiceMeeter = voiceMeeter;
        _status = status;
        _speech = speech;
        _clock = clock;
    }

    /// <summary>The panel of the seat the pilot flies from.</summary>
    public static AcpSide PilotSide(SpeechOptions speech)
    {
        ArgumentNullException.ThrowIfNull(speech);
        return string.Equals(speech.PilotSeat?.Trim(), "right", StringComparison.OrdinalIgnoreCase)
            ? AcpSide.FirstOfficer
            : AcpSide.Captain;
    }

    /// <summary>The rule, pure for the tests.</summary>
    /// <param name="acp">The pilot's VHF1 latch and volume; null = not asked.</param>
    /// <param name="voiceMeeterMuted">The mute of the mapped strip or bus; null = not asked,
    /// no mapping for VHF1, or no reading.</param>
    public static AtcAudibility Judge(AcpChannelReading? acp, bool? voiceMeeterMuted)
    {
        if (acp is { Receiving: false })
        {
            return new AtcAudibility(false, AtcAudibility.AcpLatch);
        }

        if (acp is { Volume: { } volume } && VolumeMath.IsDialAtZero(volume))
        {
            return new AtcAudibility(false, AtcAudibility.AcpVolume);
        }

        if (voiceMeeterMuted == true)
        {
            return new AtcAudibility(false, AtcAudibility.VoiceMeeterMute);
        }

        var known = acp is { Receiving: not null } or { Volume: not null } || voiceMeeterMuted is not null;
        return AtcAudibility.Assumed(known ? AtcAudibility.Heard : AtcAudibility.Unknown);
    }

    public AtcAudibility Read(AtcAudibleSource source)
    {
        try
        {
            var side = PilotSide(_speech.CurrentValue);
            var now = _clock();
            lock (_gate)
            {
                if (_last is { } last && last.Source == source && last.Side == side
                    && now >= last.AtUtc && now - last.AtUtc < CacheFor)
                {
                    return last.Answer;
                }
            }

            AcpChannelReading? acp = source is AtcAudibleSource.Acp or AtcAudibleSource.Both
                ? _feed.Read(_feed.PanelInUse(side), AudioChannel.Vhf1)
                : null;
            var muted = source is AtcAudibleSource.VoiceMeeter or AtcAudibleSource.Both
                ? VoiceMeeterMuted(side)
                : null;
            var answer = Judge(acp, muted);
            lock (_gate)
            {
                _last = (source, side, now, answer);
            }

            return answer;
        }
        catch
        {
            // A reading that fails must never hold or drop a line.
            return AtcAudibility.Assumed(AtcAudibility.Unknown);
        }
    }

    /// <summary>The mute of the strip or bus bound to the pilot's VHF1 while the VoiceMeeter
    /// backend is active: VoiceMeeter's own value, else the one the binder wrote last.
    /// Null with another backend or with no VHF1 mapping for that panel.</summary>
    private bool? VoiceMeeterMuted(AcpSide side)
    {
        var snapshot = _status.Snapshot();
        if (snapshot.ActiveBackend != AudioBackend.VoiceMeeter)
        {
            return null;
        }

        foreach (var binding in snapshot.VoiceMeeterBindings)
        {
            if (binding.Acp == side && binding.Channel == AudioChannel.Vhf1)
            {
                return _voiceMeeter.GetMute(binding.StripIndex, binding.IsBus) ?? binding.Muted;
            }
        }

        return null;
    }
}
