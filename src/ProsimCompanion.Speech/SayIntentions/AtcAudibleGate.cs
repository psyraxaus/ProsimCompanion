using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Radios;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>
/// "Don't wait for ATC when VHF1 is not audible" (rc.21, DB; option
/// <c>sayIntentions.doNotWaitWhenAtcNotAudible</c>, off by default). A pilot who has VHF1
/// switched off or turned down does not hear the controller, so no spoken line has a reason
/// to wait for the radio: the speech queue's rule, the gate of the First Officer's advisory
/// lines and the cabin chime ask here. The answer comes from the Audio project through
/// <see cref="IAtcAudibilitySource"/>; without it (a build with no audio pillar) every line
/// waits as before. Owner rule: this never answers "is ATC talking?".
/// </summary>
public sealed class AtcAudibleGate
{
    public const string EventName = "speech.atc-audible";

    private readonly IOptionsMonitor<SayIntentionsOptions> _options;
    private readonly IAtcAudibilitySource? _source;
    private readonly JsonlEventLog? _eventLog;
    private readonly ILogger<AtcAudibleGate> _logger;
    private readonly object _gate = new();
    private bool _lastAudible = true;

    public AtcAudibleGate(
        IOptionsMonitor<SayIntentionsOptions> options,
        ILogger<AtcAudibleGate> logger,
        IAtcAudibilitySource? source = null,
        JsonlEventLog? eventLog = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _logger = logger;
        _source = source;
        _eventLog = eventLog;
    }

    /// <summary>The source the settings name; anything unknown is the ACP.</summary>
    public static AtcAudibleSource SourceOf(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        "voicemeeter" => AtcAudibleSource.VoiceMeeter,
        "both" => AtcAudibleSource.Both,
        _ => AtcAudibleSource.Acp,
    };

    /// <summary>Can the pilot hear ATC now? True with the option off, with no source, and
    /// with no reading. Each change between "audible" and "not audible" is one
    /// <c>speech.atc-audible</c> event and one log line.</summary>
    public AtcAudibility Read()
    {
        var options = _options.CurrentValue;
        if (!options.Enabled || !options.DoNotWaitWhenAtcNotAudible)
        {
            Note(AtcAudibility.Assumed(AtcAudibility.OptionOff), options.AtcAudibleSource);
            return AtcAudibility.Assumed(AtcAudibility.OptionOff);
        }

        if (_source is null)
        {
            return AtcAudibility.Assumed(AtcAudibility.NoSource);
        }

        AtcAudibility answer;
        try
        {
            answer = _source.Read(SourceOf(options.AtcAudibleSource));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ATC audible check failed");
            answer = AtcAudibility.Assumed(AtcAudibility.Unknown);
        }

        Note(answer, options.AtcAudibleSource);
        return answer;
    }

    private void Note(AtcAudibility answer, string? source)
    {
        lock (_gate)
        {
            if (answer.Audible == _lastAudible)
            {
                return;
            }

            _lastAudible = answer.Audible;
        }

        if (answer.Audible)
        {
            _logger.LogInformation("ATC is audible again ({Basis}) - spoken lines wait for ATC as set", answer.Basis);
        }
        else
        {
            _logger.LogInformation("ATC is not audible ({Basis}) - spoken lines do not wait for ATC", answer.Basis);
        }

        try
        {
            _eventLog?.Record(EventName, new
            {
                atcAudible = answer.Audible,
                audibleBasis = answer.Basis,
                source = SourceOf(source).ToString().ToLowerInvariant(),
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ATC audible event failed");
        }
    }
}
