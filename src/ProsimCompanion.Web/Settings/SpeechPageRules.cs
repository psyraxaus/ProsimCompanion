using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.State;
using ProsimCompanion.Web.Components;

namespace ProsimCompanion.Web.Settings;

/// <summary>
/// The logic of the Voice First Officer settings page that is genuinely page-level — rules
/// between two properties, a one-way migration, the lists only this page can build — kept
/// as plain C# so xunit reaches it (candidate C3, 2026-10-19). Per-property trims and case
/// folds are NOT here: they are declared on each property's <see cref="OptionFieldAttribute"/>
/// and applied by the draft on save. The page itself is left with ordered grouping and the
/// capture / listing calls that need its services.
/// </summary>
public static class SpeechPageRules
{
    /// <summary>What the page does to its drafts after their declared normalisation and before
    /// the diff: the FO voice fills its provider's empty fallback field, and the approach
    /// gates keep unique names.</summary>
    public static void BeforeSave(SpeechOptions speech, SopOptions sop)
    {
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(sop);
        FillProviderFallbackFromFoVoice(speech);
        // The monitor latches fired gates by name — keep names unique and in step with heights.
        SopOptions.SyncApproachGateNames(sop.ApproachGates);
    }

    /// <summary>The note under "Where the app reads it" (rc.21, DB) when the pilot picked
    /// VoiceMeeter as a source and the Audio Control settings cannot answer: the text id, or
    /// null when there is nothing to say. <c>…audibleSource.noBackend</c> = the VoiceMeeter
    /// backend is not the one in use; <c>…audibleSource.noVhf1</c> = no VoiceMeeter mapping
    /// names VHF1 of the pilot's panel (or that panel is not active). With the source "both"
    /// the ACP still answers, and the note says only what the VoiceMeeter part cannot do.</summary>
    public static string? AtcAudibleSourceNote(SayIntentionsOptions sayIntentions, AudioOptions audio, SpeechOptions speech)
    {
        ArgumentNullException.ThrowIfNull(sayIntentions);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(speech);
        var source = sayIntentions.AtcAudibleSource?.Trim().ToLowerInvariant();
        if (!sayIntentions.DoNotWaitWhenAtcNotAudible || source is not ("voicemeeter" or "both"))
        {
            return null;
        }

        if (!audio.Enabled || audio.Backend != AudioBackend.VoiceMeeter)
        {
            return "speechSettings.sayIntentions.audibleSource.noBackend";
        }

        var side = string.Equals(speech.PilotSeat?.Trim(), "right", StringComparison.OrdinalIgnoreCase)
            ? AcpSide.FirstOfficer
            : AcpSide.Captain;
        var named = audio.ActiveAcps.Contains(side)
            && audio.VoiceMeeterMappings.Any(pair =>
                Enum.TryParse<AcpSide>(pair.Key, ignoreCase: true, out var acp) && acp == side
                && pair.Value.Any(mapping => mapping.Channel == AudioChannel.Vhf1));
        return named ? null : "speechSettings.sayIntentions.audibleSource.noVhf1";
    }

    /// <summary>The FO voice names a provider: that provider must read "configured" (ElevenLabs
    /// and Google need a voice for that), so an empty fallback field takes the same id.</summary>
    public static void FillProviderFallbackFromFoVoice(SpeechOptions speech)
    {
        ArgumentNullException.ThrowIfNull(speech);
        var fo = VoiceRef.Parse(speech.FoVoice);
        if (!fo.HasProvider || fo.IsEmpty)
        {
            return;
        }

        switch (fo.Provider)
        {
            case "kokoro" when string.IsNullOrWhiteSpace(speech.KokoroVoice):
                speech.KokoroVoice = fo.Id;
                break;
            case "elevenlabs" when string.IsNullOrWhiteSpace(speech.ElevenLabsVoiceId):
                speech.ElevenLabsVoiceId = fo.Id;
                break;
            case "google" when string.IsNullOrWhiteSpace(speech.GoogleVoice):
                speech.GoogleVoice = fo.Id;
                break;
            case "winrt" when string.IsNullOrWhiteSpace(speech.WinRtVoice):
                speech.WinRtVoice = fo.Id;
                break;
            case "sapi" when string.IsNullOrWhiteSpace(speech.SapiVoice):
                speech.SapiVoice = fo.Id;
                break;
        }
    }

    /// <summary>Picking a SayIntentions PTT switch also sets the ATC mute to the same switch
    /// while that is still Off — the FO must not listen while the pilot talks to ATC. Both
    /// drafts save in the one Save.</summary>
    public static void CoupleAtcMuteToSiPtt(SayIntentionsOptions sayIntentions, SpeechOptions speech)
    {
        ArgumentNullException.ThrowIfNull(sayIntentions);
        ArgumentNullException.ThrowIfNull(speech);
        if (sayIntentions.PttSource != "none" && speech.AtcMuteSource == "none")
        {
            speech.AtcMuteSource = sayIntentions.PttSource;
        }
    }

    /// <summary>True for a binding on a joystick button.</summary>
    public static bool IsJoystick(PttBindingOptions binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return binding.IsSet && binding.Kind.Equals("joystickButton", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The rows of an audio-device dropdown: the empty-value default first, then every
    /// detected device; a saved device that is not currently detected (unplugged, renamed)
    /// stays selectable so opening the page never silently rewrites the setting.</summary>
    /// <param name="defaultLabel">The row for the empty value ("System default").</param>
    /// <param name="devices">The detected device names.</param>
    /// <param name="current">The saved value.</param>
    /// <param name="notDetected">Builds the label of a saved device that is not in the list.</param>
    public static IReadOnlyList<(string Value, string Label)> DeviceChoices(
        string defaultLabel, IReadOnlyList<string> devices, string current, Func<string, string> notDetected)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(notDetected);
        var options = new List<(string, string)> { ("", defaultLabel) };
        foreach (var name in devices)
        {
            options.Add((name, name));
        }

        if (!string.IsNullOrWhiteSpace(current)
            && !devices.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            options.Add((current, notDetected(current)));
        }

        return options;
    }

    /// <summary>The voice picker's groups: provider order = chain order; regions with "English"
    /// first (the only ones that make a usable First Officer), then alphabetical; rows as the
    /// provider listed them. A provider with no list (not configured, not answered) has no group.</summary>
    public static IReadOnlyList<VoiceGroup> BuildVoiceGroups(
        IEnumerable<string> providers, IReadOnlyDictionary<string, IReadOnlyList<VoiceEntry>> lists)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(lists);
        var groups = new List<VoiceGroup>();
        foreach (var provider in providers)
        {
            if (!lists.TryGetValue(provider, out var voices) || voices.Count == 0)
            {
                continue;
            }

            var byRegion = voices
                .GroupBy(v => v.Region, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key.Contains("English", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var region in byRegion)
            {
                groups.Add(new VoiceGroup($"{VoiceRef.DisplayName(provider)} · {region.Key}", region.ToArray()));
            }
        }

        return groups;
    }
}
