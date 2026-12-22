using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Steering;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Crew;

/// <summary>
/// The First Officer's one line when the steering limit of MSFS is not normal (rc.22, EB; the
/// flight of 2026-12-22: the limit was 3 degrees after the landing and nobody said so). Said
/// one time in a run of the app, at the first fault. A safety line: it has no switch and the
/// ground-voices switch does not silence it - with this fault the aircraft does not steer.
/// </summary>
public sealed class SteeringLimitAdvisoryService : Core.Hosting.IStartupModule, IDisposable
{
    public const string Text = "Nose-wheel steering limit is not normal \u2014 check steering.";
    public const string Tag = "fo.steering-limit";
    public const string AdvisoryEvent = "fo.steering-limit-advisory";

    private readonly ISteeringCapStatus? _cap;
    private readonly ISpeechArbiter _arbiter;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SteeringLimitAdvisoryService> _logger;
    private int _said;

    public SteeringLimitAdvisoryService(
        ISpeechArbiter arbiter,
        JsonlEventLog eventLog,
        ILogger<SteeringLimitAdvisoryService> logger,
        ISteeringCapStatus? cap = null)
    {
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _arbiter = arbiter;
        _eventLog = eventLog;
        _logger = logger;
        _cap = cap;
    }

    public void Start()
    {
        if (_cap is not null)
        {
            _cap.LimitNotNormalChanged += OnChanged;
        }
    }

    public void Dispose()
    {
        if (_cap is not null)
        {
            _cap.LimitNotNormalChanged -= OnChanged;
        }
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        try
        {
            if (_cap?.LimitNotNormal != true || Interlocked.Exchange(ref _said, 1) == 1)
            {
                return;
            }

            _eventLog.Record(AdvisoryEvent, new { text = Text });
            _logger.LogInformation("First Officer: \"{Text}\"", Text);
            // No shelf life and High: late is better than not said.
            _ = _arbiter.EnqueueAsync(new SpeechRequest(Text, SpeechPriority.High, Tag: Tag));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Steering limit advisory failed");
        }
    }
}
