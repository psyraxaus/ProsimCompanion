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
/// patch. Display only: nothing is spoken, nothing is sent to GSX. The rule itself is the pure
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
    private readonly object _gate = new();
    private IDisposable? _optionsSubscription;
    private string? _lastResult;
    private string? _lastView;

    public GsxPlanCheckMonitor(
        IGsxRemoteApi api,
        OfpStore ofpStore,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        JsonlEventLog eventLog,
        ILogger<GsxPlanCheckMonitor> logger)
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
    }

    private void OnMirrorUpdated(string stateEntry)
    {
        if (string.Equals(stateEntry, "handlerData", StringComparison.OrdinalIgnoreCase))
        {
            Evaluate();
        }
    }

    private void OnOfpChanged(object? sender, EventArgs e) => Evaluate();

    private void Evaluate()
    {
        try
        {
            var plan = _api.Mirror.Plan;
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
                ofp is null ? "-" : ofp.PaxCount.ToString(System.Globalization.CultureInfo.InvariantCulture));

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
                        passengers = ofp.PaxCount,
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
