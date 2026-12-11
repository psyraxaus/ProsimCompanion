using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Speech.Monitoring;

namespace ProsimCompanion.Speech.SayIntentions;

/// <summary>Reads "line up" and "cleared for takeoff" out of an ATC line. Pure.</summary>
public static partial class TakeoffClearanceLine
{
    [GeneratedRegex(@"\bline[- ]?up\b|\bcleared\s+(?:for\s+)?(?:an?\s+)?(?:immediate\s+)?take[- ]?off\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Clearance();

    // "Expect line up after the landing traffic", "not cleared for takeoff", "cancel takeoff
    // clearance", "unable line up" are not the clearance.
    [GeneratedRegex(@"\b(?:expect|not|cancel|cancelled|canceled|unable|negative)\b[^.]*\b(?:line[- ]?up|take[- ]?off)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotYet();

    /// <summary>True when ATC told us to line up or cleared us for takeoff.</summary>
    public static bool IsLineUpOrTakeoff(string? atcText)
        => !string.IsNullOrWhiteSpace(atcText) && Clearance().IsMatch(atcText) && !NotYet().IsMatch(atcText);
}

/// <summary>
/// Tells the flow monitor when ATC lines us up or clears us for takeoff (EFHK 2026-12-11 on
/// rc.15: takeoff clearance 03:04:49Z, engine anti-ice off in snow, the icing advisory of
/// 02:58:32Z never raised again). The monitor decides whether there is anything to say
/// (<see cref="FlowMonitor.RaiseIcingBeforeTakeoff"/>, behind sop.weather.icingBeforeTakeoff);
/// this only listens. Without the frequency monitor it does nothing.
/// </summary>
public sealed class TakeoffClearanceWatch : Core.Hosting.IStartupModule, IDisposable
{
    private readonly FlowMonitor _flow;
    private readonly ILogger<TakeoffClearanceWatch> _logger;
    private readonly SayIntentionsFrequencyMonitor? _monitor;

    public TakeoffClearanceWatch(
        FlowMonitor flow,
        ILogger<TakeoffClearanceWatch> logger,
        SayIntentionsFrequencyMonitor? monitor = null)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(logger);
        _flow = flow;
        _logger = logger;
        _monitor = monitor;
    }

    public void Start()
    {
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved += OnAtcTransmission;
        }
    }

    public void Dispose()
    {
        if (_monitor is not null)
        {
            _monitor.AtcTransmissionObserved -= OnAtcTransmission;
        }
    }

    private void OnAtcTransmission(SayIntentionsFrequencyMonitor.AtcTransmission tx)
    {
        try
        {
            if (TakeoffClearanceLine.IsLineUpOrTakeoff(tx.Text))
            {
                _flow.RaiseIcingBeforeTakeoff("atc");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Takeoff clearance watch failed");
        }
    }
}
