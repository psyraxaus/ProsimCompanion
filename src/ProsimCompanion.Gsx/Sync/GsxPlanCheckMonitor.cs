using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Compares the flight plan GSX has loaded (<c>handlerData.simbrief</c>, GSX manual 4.1.2
/// p.275-276 §8.13) with ours (<see cref="OfpStore.Current"/>) and publishes the result to the
/// GSX status card (2026-12-08, GSX feature F02): the "GSX plan" row always, a warning row with
/// <c>gsx.warnOnPlanMismatch</c>. Re-evaluated when GSX patches <c>handlerData</c>, when our
/// OFP changes and when the option changes. The session event <c>gsx-plan-check</c> is written
/// only when the RESULT changes (the result, or the list of differing fields) — never per
/// patch. A plan GSX takes away is not "Unknown" at once (2026-12-09: Mismatch → Unknown →
/// Mismatch within 4 s while GSX reloaded SimBrief): the last result stands for
/// <see cref="DefaultSettle"/>, and Unknown is published only if the plan is still gone then.
/// Display only: nothing is spoken, nothing is sent to GSX. The rule itself is the pure
/// <see cref="GsxPlanCheck.Compare"/> in Core. Startup module: construction wires nothing; the
/// host calls <see cref="Start"/>.
/// </summary>
public sealed class GsxPlanCheckMonitor : Core.Hosting.IStartupModule, IDisposable
{
    private readonly IGsxRemoteApi _api;
    private readonly OfpStore _ofpStore;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GsxPlanCheckMonitor> _logger;
    private readonly TimeSpan _settle;
    private readonly object _gate = new();
    private Timer? _settleTimer;
    private bool _hadPlan;
    private bool _holding;
    private bool _disposed;
    private IDisposable? _optionsSubscription;
    private string? _lastResult;
    private string? _lastView;

    /// <summary>How long the last result stands after GSX's plan went away. A SimBrief
    /// reload leaves <c>handlerData</c> without its <c>simbrief</c> object for about 3 s.</summary>
    internal static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(5);

    public GsxPlanCheckMonitor(
        IGsxRemoteApi api,
        OfpStore ofpStore,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        JsonlEventLog eventLog,
        ILogger<GsxPlanCheckMonitor> logger)
        : this(api, ofpStore, options, diagnostics, eventLog, logger, DefaultSettle)
    {
    }

    internal GsxPlanCheckMonitor(
        IGsxRemoteApi api,
        OfpStore ofpStore,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        JsonlEventLog eventLog,
        ILogger<GsxPlanCheckMonitor> logger,
        TimeSpan settle)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(ofpStore);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _api = api;
        _ofpStore = ofpStore;
        _options = options;
        _diagnostics = diagnostics;
        _eventLog = eventLog;
        _logger = logger;
        _settle = settle;
    }

    public void Start()
    {
        _api.Mirror.Updated += OnMirrorUpdated;
        _ofpStore.Changed += OnOfpChanged;
        _optionsSubscription = _options.OnChange(_ => Evaluate());
        Evaluate();
    }

    public void Dispose()
    {
        _api.Mirror.Updated -= OnMirrorUpdated;
        _ofpStore.Changed -= OnOfpChanged;
        _optionsSubscription?.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _settleTimer?.Dispose();
        }
    }

    private void OnMirrorUpdated(string stateEntry)
    {
        if (string.Equals(stateEntry, "handlerData", StringComparison.OrdinalIgnoreCase))
        {
            Evaluate();
        }
    }

    private void OnOfpChanged(object? sender, EventArgs e) => Evaluate();

    private void Evaluate() => Evaluate(settled: false);

    /// <summary>The settle window's end, as its timer calls it. The seam for the tests (rc.19,
    /// commit BI): a test with a real 50 ms timer raced its own assertions under load and
    /// failed once without a code cause. A test now gives a long window and ends it here.</summary>
    internal void SettleElapsed() => Evaluate(settled: true);

    /// <summary>True when this evaluation must not publish: GSX's plan has just gone away and
    /// the settle window is running (it is started here). The window's own call
    /// (<paramref name="settled"/>) ends the hold; a plan that came back ends it too.</summary>
    private bool HoldForSettle(bool planPresent, bool settled)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return true;
            }

            if (planPresent)
            {
                _hadPlan = true;
                _holding = false;
                _settleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                return false;
            }

            if (settled)
            {
                _holding = false;
                _hadPlan = false;
                return false;
            }

            if (!_hadPlan || _settle <= TimeSpan.Zero)
            {
                return false;
            }

            if (!_holding)
            {
                _holding = true;
                _settleTimer ??= new Timer(_ => SettleElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _settleTimer.Change(_settle, Timeout.InfiniteTimeSpan);
            }

            return true;
        }
    }

    private void Evaluate(bool settled)
    {
        try
        {
            var plan = _api.Mirror.Plan;
            if (HoldForSettle(plan is not null, settled))
            {
                return; // the last result stands while GSX may be reloading its plan
            }

            var ofp = _ofpStore.Current;
            var outcome = GsxPlanCheck.Compare(plan, ofp);
            var warn = _options.CurrentValue.WarnOnPlanMismatch;
            var fields = string.Join(",", outcome.Fields);
            var result = $"{outcome.Result}|{fields}";
            var view = $"{result}|{warn}|{plan}";

            bool resultChanged;
            lock (_gate)
            {
                if (string.Equals(view, _lastView, StringComparison.Ordinal))
                {
                    return; // the same plan, the same verdict, the same setting: nothing to say
                }

                _lastView = view;
                resultChanged = !string.Equals(result, _lastResult, StringComparison.Ordinal);
                _lastResult = result;
            }

            _diagnostics.UpdatePlanCheck(new GsxPlanCheckView(plan, outcome.Result, outcome.Fields, warn));
            if (!resultChanged)
            {
                return; // GSX's plan changed within the same verdict: the row follows, no event
            }

            _logger.LogInformation(
                "GSX plan check: {Result}{Fields} — GSX {GsxFlight} {GsxOrigin}→{GsxDestination} {GsxPax} pax, ours {OurFlight} {OurOrigin}→{OurDestination} {OurPax} pax",
                outcome.Result,
                outcome.Fields.Count == 0 ? "" : $" ({string.Join(", ", outcome.Fields)})",
                plan?.FlightIdent ?? "-",
                plan?.OriginIcao ?? "-",
                plan?.DestinationIcao ?? "-",
                plan?.Passengers?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-",
                ofp is null ? "-" : string.IsNullOrWhiteSpace(ofp.Callsign) ? ofp.FlightNumber : ofp.Callsign,
                ofp?.OriginIcao ?? "-",
                ofp?.DestinationIcao ?? "-",
                ofp is null ? "-" : ofp.PlannedPaxCount.ToString(System.Globalization.CultureInfo.InvariantCulture));

            _eventLog.Record("gsx-plan-check", new
            {
                result = outcome.Result.ToString(),
                fields = outcome.Fields,
                gsx = plan is null
                    ? null
                    : new
                    {
                        callsign = plan.Callsign,
                        airlineIcao = plan.AirlineIcao,
                        flightNumber = plan.FlightNumber,
                        origin = plan.OriginIcao,
                        destination = plan.DestinationIcao,
                        passengers = plan.Passengers,
                    },
                ofp = ofp is null
                    ? null
                    : new
                    {
                        callsign = ofp.Callsign,
                        airlineIcao = ofp.AirlineIcao,
                        flightNumber = ofp.FlightNumber,
                        origin = ofp.OriginIcao,
                        destination = ofp.DestinationIcao,
                        // The compared figure (SimBrief's own), then the one we board.
                        passengers = ofp.PlannedPaxCount,
                        boardingPassengers = ofp.PaxCount,
                        requestId = ofp.RequestId,
                    },
                warn,
            });
        }
        catch (Exception ex)
        {
            // Display only: a failure here must never reach the mirror's receive path.
            _logger.LogError(ex, "GSX plan check failed");
        }
    }
}
