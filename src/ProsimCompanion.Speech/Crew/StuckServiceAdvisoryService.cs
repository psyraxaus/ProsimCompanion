using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Crew;

/// <summary>
/// Speaks a GSX departure service that is stuck "on its way" (rc.20, CD; ESSA 2026-12-18:
/// catering stayed requested for 19 minutes, refuelling for 11, and the vehicles never came).
/// The departure pump decides (option <c>gsx.stuckServiceNotice</c>, off by default) and
/// publishes the notices on the diagnostics store; this service says each request once. The
/// ground-voices master switches the line off; the board row and the Skip button stay.
/// </summary>
public sealed class StuckServiceAdvisoryService : Core.Hosting.IStartupModule, IDisposable
{
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly ISpeechArbiter _arbiter;
    private readonly ILogger<StuckServiceAdvisoryService> _logger;
    private readonly SpokenAdvisories? _advisories;
    private readonly IOptionsMonitor<GsxOptions>? _gsxOptions;
    private readonly object _gate = new();
    private IReadOnlyList<GsxStuckServiceView> _spoken = [];
    private IDisposable? _subscription;
    private readonly BoardingShortfallStore? _boardingShortfall;
    private IDisposable? _boardingSubscription;
    private bool _boardingSpoken;

    public StuckServiceAdvisoryService(
        GsxDiagnosticsStore diagnostics,
        ISpeechArbiter arbiter,
        ILogger<StuckServiceAdvisoryService> logger,
        SpokenAdvisories? advisories = null,
        IOptionsMonitor<GsxOptions>? gsxOptions = null,
        BoardingShortfallStore? boardingShortfall = null)
    {
        _boardingShortfall = boardingShortfall;
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(logger);
        _diagnostics = diagnostics;
        _arbiter = arbiter;
        _logger = logger;
        _advisories = advisories;
        _gsxOptions = gsxOptions;
    }

    public void Start()
    {
        _subscription = _diagnostics.Observe(OnDiagnosticsChanged);
        _boardingSubscription = _boardingShortfall?.Observe(OnBoardingShortfallChanged);
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _boardingSubscription?.Dispose();
    }

    /// <summary>GSX shows the boarding complete with nobody on board (rc.21, DH): said once
    /// for each such report. The ground-voices master switches the line off; the board row
    /// and the Skip button stay.</summary>
    private void OnBoardingShortfallChanged(BoardingShortfall? shortfall)
    {
        try
        {
            lock (_gate)
            {
                if (shortfall is null)
                {
                    _boardingSpoken = false;
                    return;
                }

                if (_boardingSpoken)
                {
                    return;
                }

                _boardingSpoken = true;
            }

            if (_gsxOptions?.CurrentValue is { GroundVoicesEnabled: false })
            {
                _logger.LogDebug("Boarding no-passengers advisory not spoken — gsx.groundVoicesEnabled is off");
                return;
            }

            _ = SpeakAsync(BoardingPaxRule.SpokenLine, "fo.boarding-empty");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Boarding no-passengers advisory handling failed");
        }
    }

    /// <summary>The spoken line: "Catering has been on its way for 8 minutes — GSX may be stuck."</summary>
    public static string ComposeAdvisory(string serviceId, int minutes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        return $"{SpokenService(serviceId)} has been on its way for {minutes} minutes — GSX may be stuck.";
    }

    /// <summary>The service as the FO names it at the start of a sentence.</summary>
    internal static string SpokenService(string serviceId) => serviceId.ToUpperInvariant() switch
    {
        "REFUELING" => "The fuel truck",
        "CATERING" => "Catering",
        "BOARDING" => "Boarding",
        "DEICE" => "De-icing",
        "WATER" => "The water service",
        "LAVATORY" => "The lavatory service",
        "CLEANING" => "Cleaning",
        _ => Capitalised(DroppedCallAdvisoryService.SpeakableService(serviceId)),
    };

    private static string Capitalised(string text)
        => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private void OnDiagnosticsChanged(GsxDiagnosticsSnapshot snapshot)
    {
        try
        {
            IReadOnlyList<GsxStuckServiceView> fresh;
            lock (_gate)
            {
                fresh = GsxStuckServiceRule.NewNotices(_spoken, snapshot.StuckServices);
                // Requests that ended are forgotten; a new request of the same service is new.
                _spoken = snapshot.StuckServices;
            }

            if (fresh.Count == 0)
            {
                return;
            }

            if (_gsxOptions?.CurrentValue is { GroundVoicesEnabled: false })
            {
                _logger.LogDebug("Stuck-service advisory not spoken — gsx.groundVoicesEnabled is off");
                return;
            }

            foreach (var notice in fresh)
            {
                _ = SpeakAsync(ComposeAdvisory(notice.ServiceId, notice.Minutes));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stuck-service advisory handling failed");
        }
    }

    private async Task SpeakAsync(string text, string tag = "fo.service-stuck")
    {
        var token = _advisories?.Begin(tag) ?? CancellationToken.None; // "disregard" (#168)
        try
        {
            await _arbiter.EnqueueAsync(new SpeechRequest(
                text, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(60),
                Tag: tag), token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stuck-service advisory speech failed");
        }
        finally
        {
            _advisories?.End(token);
        }
    }
}
