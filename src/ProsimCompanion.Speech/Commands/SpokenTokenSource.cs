using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Speech.Briefings;

namespace ProsimCompanion.Speech.Commands;

/// <summary>
/// The single source for spoken-value tokens ({altimeter}/{qnh}/{v1}/{vr}/{v2}/{flex}/{runway}/
/// {flightLevel}/{takeoffConfig}/{fuelQuantity}),
/// shared by voice-command confirm callouts and checklist confirm callouts (issue #39: the
/// checklist path spoke the raw brace tokens because it had no expansion of its own). Owns the
/// cached dataref subscriptions; the formatting stays pure in <see cref="SpokenValueFormatting"/>.
/// </summary>
public sealed class SpokenTokenSource : IDisposable
{
    private readonly IProsimDataRefs _dataRefs;
    private readonly IOptionsMonitor<BriefingOptions> _briefingOptions;
    private readonly ILogger<SpokenTokenSource> _logger;
    private readonly IOptionsMonitor<SpeechOptions>? _speech;
    private readonly Dictionary<string, IDataRefSubscription> _reads = new(StringComparer.Ordinal);

    public SpokenTokenSource(
        IProsimDataRefs dataRefs,
        IOptionsMonitor<BriefingOptions> briefingOptions,
        ILogger<SpokenTokenSource> logger,
        IOptionsMonitor<SpeechOptions>? speech = null)
    {
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(briefingOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _dataRefs = dataRefs;
        _briefingOptions = briefingOptions;
        _logger = logger;
        _speech = speech;
    }

    /// <summary>Expands the brace tokens in <paramref name="text"/> from the current cached
    /// values; pass-through when the text carries no tokens.</summary>
    public string Apply(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('{'))
        {
            return text;
        }

        var spoken = SpokenValueFormatting.ApplyTokens(text, Snapshot(), out var strippedUnknown);
        // A brace word nobody expands was stripped (issue #129 — the FO once read "{fuel}"
        // aloud). Name it once per text so the author can fix the checklist or command file.
        if (strippedUnknown && _warnedTexts.Add(text))
        {
            _logger.LogWarning(
                "Spoken text carries an unknown token and it was left out: \"{Text}\" (known: {Known})",
                text, KnownTokens);
        }

        return spoken;
    }

    private const string KnownTokens =
        "{fuel} {fuelQuantity} {altimeter} {qnh} {v1} {vr} {v2} {flex} {runway} {flightLevel} {takeoffConfig}";

    private readonly HashSet<string> _warnedTexts = new(StringComparer.Ordinal);

    /// <summary>Registers the token subscriptions ahead of first use so ProSim has pushed values
    /// before the first spoken query fires — a lazy first subscribe would answer "unavailable"
    /// once.</summary>
    public void Prime()
    {
        try
        {
            // The EFIS2 (F/O-side) baro refs are seat-relative — Sub flips them via
            // PilotSeatMap when the human flies the right seat, so "the FO's altimeter"
            // always means the virtual FO's side. The STD read is deliberately the effective
            // GATE, not the push-pull switch (see Efis2BaroStdGate, #83).
            Sub(ProsimDataRefNames.Efis2BaroStdGate);
            Sub(ProsimDataRefNames.Efis2BaroMode); // 0:inHg 1:hPa
            Sub(ProsimDataRefNames.Efis2BaroHpa);
            Sub(ProsimDataRefNames.Efis2BaroInch);
            Sub(ProsimDataRefNames.FmsPerfTakeoffV1);
            Sub(ProsimDataRefNames.FmsPerfTakeoffVr);
            Sub(ProsimDataRefNames.FmsPerfTakeoffV2);
            Sub(ProsimDataRefNames.FmsPerfTakeoffFlexTemp);
            Sub(ProsimDataRefNames.FmsPerfTakeoffFlaps); // {takeoffConfig} (issue #125)
            Sub(ProsimDataRefNames.FcFlaps); // {takeoffConfig} lever fallback
            Sub(ProsimDataRefNames.Altitude); // {flightLevel} (issue #49)
            Sub(ProsimDataRefNames.FuelTotal); // {fuelQuantity} (issue #129)
            Sub(ProsimDataRefNames.ConfigWeightUnit); // {fuelQuantity} kg/lb
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Priming token subscriptions failed");
        }
    }

    /// <summary>The fuel on board in kilograms from the cached subscription, or null when no
    /// value has arrived (2026-12-12, the spoken fuel figure at "Fuel Quantity").</summary>
    public double? FuelOnBoardKg()
    {
        try
        {
            return Sub(ProsimDataRefNames.FuelTotal) is { RawValue: not null } fuel && double.IsFinite(fuel.Value) && fuel.Value > 0
                ? fuel.Value
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Fuel on board read failed");
            return null;
        }
    }

    /// <summary>The First Officer's altimeter from the cached subscriptions (2026-12-14, the
    /// Approach "Baro Reference" line): the same STD gate and hPa reading as {altimeter}.
    /// <c>Std</c> null = no value has arrived yet.</summary>
    public (bool? Std, double Hpa) FoAltimeter()
    {
        try
        {
            var std = Sub(ProsimDataRefNames.Efis2BaroStdGate);
            return (std.RawValue is null ? null : std.Value, Sub(ProsimDataRefNames.Efis2BaroHpa).Value);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FO altimeter read failed");
            return (null, 0);
        }
    }

    /// <summary>Snapshots the token values from the cached subscriptions (registered once on
    /// first use — never a per-read round-trip).</summary>
    public CommandTokenValues Snapshot()
    {
        try
        {
            var std = Sub(ProsimDataRefNames.Efis2BaroStdGate);
            bool? stdState = std.RawValue is null ? null : std.Value;
            var hpaMode = Sub(ProsimDataRefNames.Efis2BaroMode).Value == 1;
            var hpa = Sub(ProsimDataRefNames.Efis2BaroHpa).Value;
            var inches = Sub(ProsimDataRefNames.Efis2BaroInch).Value;

            var runway = FlightJsonRouteReader.Read().DepartureRunway;
            if (string.IsNullOrWhiteSpace(runway))
            {
                runway = _briefingOptions.CurrentValue.DepartureRunway;
            }

            return new CommandTokenValues(
                Altimeter: SpokenValueFormatting.Altimeter(stdState, hpaMode, hpa, inches),
                Qnh: SpokenValueFormatting.Altimeter(stdState, hpaMode: true, hpa, inches),
                V1: SpokenValueFormatting.Speed(Perf(ProsimDataRefNames.FmsPerfTakeoffV1)),
                Vr: SpokenValueFormatting.Speed(Perf(ProsimDataRefNames.FmsPerfTakeoffVr)),
                V2: SpokenValueFormatting.Speed(Perf(ProsimDataRefNames.FmsPerfTakeoffV2)),
                Flex: SpokenValueFormatting.Speed(Perf(ProsimDataRefNames.FmsPerfTakeoffFlexTemp)),
                Runway: SpokenValueFormatting.Runway(runway),
                FlightLevel: SpokenValueFormatting.FlightLevel(
                    Sub(ProsimDataRefNames.Altitude) is { RawValue: not null } altitude ? altitude.Value : null),
                TakeoffConfig: Checklists.FlapConfigAnswer.Spoken(
                    // PERF TO entry first ("look at the performance", #125); an unfilled page
                    // (0/null) falls back to the actual lever so a verified answer never
                    // reads back "not set".
                    Perf(ProsimDataRefNames.FmsPerfTakeoffFlaps) is > 0 and var perfConfig
                        ? perfConfig
                        : Perf(ProsimDataRefNames.FcFlaps)),
                FuelQuantity: SpokenValueFormatting.FuelQuantity(
                    Sub(ProsimDataRefNames.FuelTotal) is { RawValue: not null } fuel ? fuel.Value : null,
                    Sub(ProsimDataRefNames.ConfigWeightUnit).Value));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Token value snapshot failed");
            return CommandTokenValues.Unavailable;
        }
    }

    public void Dispose()
    {
        lock (_reads)
        {
            foreach (var read in _reads.Values)
            {
                read.Dispose();
            }
            _reads.Clear();
        }
    }

    private int? Perf(DataRef<int> dataref)
    {
        var sub = Sub(dataref);
        return sub.RawValue is null ? null : sub.Value;
    }

    private IDataRefSubscription<T> Sub<T>(DataRef<T> dataref)
    {
        lock (_reads)
        {
            // Seat-relative reads (EFIS baro etc.); cached under the MAPPED name so a seat
            // change picks up the other side on the next new subscription.
            var mapped = Recognition.PilotSeatMap.Map(dataref,
                _speech is not null && Recognition.PilotSeatMap.HumanIsRightSeat(_speech.CurrentValue));
            if (!_reads.TryGetValue(mapped.Name, out var read))
            {
                read = _dataRefs.Subscribe(mapped);
                _reads[mapped.Name] = read;
            }

            return (IDataRefSubscription<T>)read;
        }
    }
}
