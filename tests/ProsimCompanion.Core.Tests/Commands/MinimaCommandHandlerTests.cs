using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.Commands.Handlers;
using ProsimCompanion.Core.State;
using Xunit;

namespace ProsimCompanion.Core.Tests.Commands;

public sealed class MinimaCommandHandlerTests
{
    [Theory]
    [InlineData("da", ArrivalMinimumKind.DecisionAltitude)]
    [InlineData("DA", ArrivalMinimumKind.DecisionAltitude)]
    [InlineData("decisionAltitude", ArrivalMinimumKind.DecisionAltitude)]
    [InlineData("dh", ArrivalMinimumKind.DecisionHeight)]
    [InlineData("DecisionHeight", ArrivalMinimumKind.DecisionHeight)]
    [InlineData("mda", ArrivalMinimumKind.MinimumDescentAltitude)]
    [InlineData(" MDA ", ArrivalMinimumKind.MinimumDescentAltitude)]
    [InlineData("minimumDescentAltitude", ArrivalMinimumKind.MinimumDescentAltitude)]
    public void ParseKind_AcceptsShortAndEnumForms_CaseInsensitive(string kind, ArrivalMinimumKind expected)
        => Assert.Equal(expected, MinimaCommandHandlers.ParseKind(kind));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("qnh")]
    [InlineData("da100")]
    public void ParseKind_MissingOrUnknown_IsValidationError(string? kind)
        => Assert.Throws<CommandValidationException>(() => MinimaCommandHandlers.ParseKind(kind));

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(740.5)]
    [InlineData(20_000)]
    public void ValidateAltitude_InRange_ReturnsValue(double altitudeFt)
        => Assert.Equal(altitudeFt, MinimaCommandHandlers.ValidateAltitude(altitudeFt));

    [Theory]
    [InlineData(-1)]
    [InlineData(20_001)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ValidateAltitude_OutOfRange_IsValidationError(double altitudeFt)
        => Assert.Throws<CommandValidationException>(() => MinimaCommandHandlers.ValidateAltitude(altitudeFt));

    [Fact]
    public void ValidateAltitude_Missing_IsValidationError()
        => Assert.Throws<CommandValidationException>(() => MinimaCommandHandlers.ValidateAltitude(null));

    [Fact]
    public async Task Set_WritesStore_AndClear_EmptiesIt()
    {
        var registry = new CommandRegistry();
        var store = new ArrivalMinimaStore();
        MinimaCommandHandlers.Register(registry, store);

        var set = await registry.ExecuteAsync<MinimaSetRequest, CommandResult>(
            "minima.set", new MinimaSetRequest { Kind = "da", AltitudeFt = 740 });
        Assert.Equal(CommandOutcome.Success, set.Outcome);
        Assert.Equal(new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 740), store.Current);

        var clear = await registry.ExecuteAsync<EmptyCommandRequest, CommandResult>(
            "minima.clear", new EmptyCommandRequest());
        Assert.Equal(CommandOutcome.Success, clear.Outcome);
        Assert.Null(store.Current);

        // Clearing again is an idempotent no-op, reported as such — never a bare ack.
        var again = await registry.ExecuteAsync<EmptyCommandRequest, CommandResult>(
            "minima.clear", new EmptyCommandRequest());
        Assert.Equal(CommandOutcome.AlreadySatisfied, again.Outcome);
    }

    // ---- Height warning (2026-12-10: EFHK runway 163 ft, 263 entered for a chart 363) ----

    private sealed class FixedElevation(double? elevationFt, double? knownFt) : IArrivalRunwayElevation
    {
        public double? ForMinimaCheckFt() => elevationFt;

        public double? ElevationFt() => knownFt;
    }

    /// <param name="elevationFt">The band elevation: null with the height check off.</param>
    /// <param name="knownFt">The elevation whatever the option says (2026-12-12).</param>
    private static async Task<(CommandResult Result, ArrivalMinima? Stored)> SetDa(double altitudeFt, double? elevationFt, double? knownFt = null)
    {
        var registry = new CommandRegistry();
        var store = new ArrivalMinimaStore();
        MinimaCommandHandlers.Register(registry, store, new FixedElevation(elevationFt, knownFt ?? elevationFt));
        var result = await registry.ExecuteAsync<MinimaSetRequest, CommandResult>(
            "minima.set", new MinimaSetRequest { Kind = "da", AltitudeFt = altitudeFt });
        return (result, store.Current);
    }

    [Fact]
    public async Task Set_OutOfRangeForTheRunway_IsStored_AndTheResultCarriesTheWarning()
    {
        var (result, stored) = await SetDa(263, 163);

        Assert.Equal(CommandOutcome.Success, result.Outcome);
        Assert.Equal(new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 263), stored);
        Assert.Equal(
            "Arrival minima set: DecisionAltitude 263 ft. Check the value: 263 ft is 100 ft above the runway (elevation 163 ft).",
            result.Reason);
    }

    [Fact]
    public async Task Set_BelowTheRunway_IsStored_AndWarns_WithTheHeightCheckOff()
    {
        // LGTS-EFHK 2026-12-12: DA 105 for runway 04L at 134 ft. Typed, so stored; the
        // warning needs no option.
        var (result, stored) = await SetDa(105, elevationFt: null, knownFt: 134);

        Assert.Equal(new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 105), stored);
        Assert.Equal(
            "Arrival minima set: DecisionAltitude 105 ft. Check the value: 105 ft is 29 ft below the runway (elevation 134 ft).",
            result.Reason);

        // Above the runway and under the band: no warning with the check off, as before.
        Assert.Equal("Arrival minima set: DecisionAltitude 234 ft.", (await SetDa(234, elevationFt: null, knownFt: 134)).Result.Reason);
    }

    [Fact]
    public async Task Set_InRangeForTheRunway_HasNoWarning()
    {
        var (result, _) = await SetDa(363, 163);

        Assert.Equal("Arrival minima set: DecisionAltitude 363 ft.", result.Reason);
    }

    [Fact]
    public async Task Set_WithNoElevation_HasNoWarning()
    {
        // The check is off, or no arrival runway is known: the source gives null.
        var (result, _) = await SetDa(263, null);

        Assert.Equal("Arrival minima set: DecisionAltitude 263 ft.", result.Reason);
    }

    [Fact]
    public void EntryWarning_IsTheWebPanelsDecisionToo()
    {
        var da = new ArrivalMinima(ArrivalMinimumKind.DecisionAltitude, 263);

        // The web panel shows its own translated line from the same result.
        Assert.Equal(new MinimaHeightCheckResult(false, 100), MinimaHeightCheck.EntryCheck(da, 163));
        Assert.Null(MinimaHeightCheck.EntryCheck(da with { AltitudeFt = 363 }, 163));
        Assert.Null(MinimaHeightCheck.EntryCheck(da, null));
        Assert.Equal(
            "Check the value: 100 ft is 63 ft below the runway (elevation 163 ft).",
            MinimaHeightCheck.EntryWarning(da with { AltitudeFt = 100 }, 163));
        Assert.Equal(
            "Check the value: 1200 ft is high for a decision height.",
            MinimaHeightCheck.EntryWarning(new ArrivalMinima(ArrivalMinimumKind.DecisionHeight, 1200), 163));
    }

    [Fact]
    public async Task Set_WithAbsentStore_IsUnavailable()
    {
        var registry = new CommandRegistry();
        MinimaCommandHandlers.Register(registry, minima: null);

        var result = await registry.ExecuteAsync<MinimaSetRequest, CommandResult>(
            "minima.set", new MinimaSetRequest { Kind = "da", AltitudeFt = 740 });

        Assert.Equal(CommandOutcome.Unavailable, result.Outcome);
    }
}
