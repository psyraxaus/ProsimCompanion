using ProsimCompanion.Core.Aircraft.WeightAndBalance;
using ProsimCompanion.Core.State;
using ProsimCompanion.Prosim.Loadsheet;
using ProsimCompanion.Speech.Company;
using Xunit;

namespace ProsimCompanion.Core.Tests.Aircraft.WeightAndBalance;

/// <summary>
/// Commit BE (rc.19, 2026-12-15): three follow-ups of the "take-off weight = ramp weight less
/// taxi fuel" rule of 2026-12-13 (EFHK: ZFW 54,464, 6,100 kg of fuel, gross 60,564, OFP taxi
/// 276 → TOW 60,288).
/// </summary>
public sealed class LoadsheetFollowUpTests
{
    private static WeightAndBalanceLiveState Efhk(double fuelKg = 6100) => new()
    {
        ZoneCapacities = [12, 54, 60, 60],
        ZoneAmounts = [9, 30, 30, 30],
        FuelCenterKg = 0,
        FuelLeftKg = fuelKg / 2,
        FuelRightKg = fuelKg / 2,
        ZfwKg = 54464,
        GrossWeightKg = 54464 + fuelKg,
        GrossCgMac = 26.0,
        ZfwCgMac = 27.6,
    };

    // ---- the one rule ----

    [Theory]
    [InlineData(276, 6100, 276)]
    [InlineData(0, 6100, 0)]
    [InlineData(-5, 6100, 0)]
    [InlineData(6100, 6100, 0)]              // not below the fuel on board: not a taxi figure
    [InlineData(double.NaN, 6100, 0)]
    public void TaxiFuelToDeduct_OnlyAFigureAboveZeroAndBelowTheFuelOnBoard(double taxi, double fuel, double expected)
        => Assert.Equal(expected, A320WeightAndBalance.TaxiFuelToDeduct(taxi, fuel));

    // ---- 1: the company's spoken loadsheet ----

    private static LoadsheetSlotView Final(LoadsheetSlotStatus status, double towKg)
        => new(status, 2, DateTimeOffset.UtcNow, 54464, towKg, 27.6, 26.0, 6100, 99, null);

    [Fact]
    public void Voice_SaysTheFinalsTakeoffWeight_NotTheRampWeight()
    {
        var (tow, basis) = CompanyChannelService.SpokenTakeoffWeight(60564, 6100, 276, Final(LoadsheetSlotStatus.Sent, 60288));

        Assert.Equal(60288, tow);
        Assert.Equal(CompanyChannelService.TowBasisFinalLoadsheet, basis);

        var spoken = CompanyChannelService.BuildLoadsheet(54464, tow, 6100, 26.0, 99);
        Assert.Contains("Take-off weight 60.3 tonnes.", spoken, StringComparison.Ordinal);
        Assert.DoesNotContain("60.6", spoken, StringComparison.Ordinal); // the ramp weight
    }

    [Fact]
    public void Voice_WithoutAFinal_TakesTheTaxiFuelOffTheGrossWeight()
    {
        foreach (var final in new LoadsheetSlotView?[] { null, LoadsheetSnapshot.EmptySlot, Final(LoadsheetSlotStatus.Failed, 60288), Final(LoadsheetSlotStatus.Generating, 60288) })
        {
            var (tow, basis) = CompanyChannelService.SpokenTakeoffWeight(60564, 6100, 276, final);

            Assert.Equal(60288, tow);
            Assert.Equal(A320WeightAndBalance.TowBasisRampMinusTaxi, basis);
        }
    }

    [Fact]
    public void Voice_WithoutAFinalAndWithoutATaxiFigure_SaysTheGrossWeight_AsBefore()
    {
        Assert.Equal((60564, A320WeightAndBalance.TowBasisRamp), CompanyChannelService.SpokenTakeoffWeight(60564, 6100, 0, null));
        Assert.Equal((0, A320WeightAndBalance.TowBasisRamp), CompanyChannelService.SpokenTakeoffWeight(0, 6100, 276, null)); // no weight: nothing said
    }

    // ---- 2: a revised final ----

    [Fact]
    public void FirstFinal_TakesTheOfpTaxiFuel()
    {
        var taxi = LoadsheetService.FinalTaxiFuel(276, revisedFrom: null, Efhk(), out var burn);

        Assert.Equal(276, taxi);
        Assert.Equal(0, burn);
    }

    [Fact]
    public void RevisedFinal_DoesNotCountTheStandBurnTwice()
    {
        // The first final at 6,100 kg: TOW 60,288.
        var first = A320WeightAndBalance.CalculateFinal(Efhk(), 276);
        Assert.Equal(60288, first.TakeoffWeight);

        // Forty kilograms burnt at the stand, the load unchanged; a revised final is issued.
        var live = Efhk(fuelKg: 6060);
        var taxi = LoadsheetService.FinalTaxiFuel(276, first, live, out var burn);
        var revised = A320WeightAndBalance.CalculateFinal(live, taxi);

        Assert.Equal(40, burn);
        Assert.Equal(236, taxi);
        Assert.Equal(60288, revised.TakeoffWeight);        // was 60,248: the 40 kg came off twice
        Assert.Equal(6060, revised.FuelWeight);
        Assert.Equal(236, revised.TaxiFuelDeductedKg);
    }

    [Fact]
    public void ASecondRevision_GoesOnFromTheFirst()
    {
        var first = A320WeightAndBalance.CalculateFinal(Efhk(), 276);
        var live1 = Efhk(fuelKg: 6060);
        var revised1 = A320WeightAndBalance.CalculateFinal(live1, LoadsheetService.FinalTaxiFuel(276, first, live1, out _));

        var live2 = Efhk(fuelKg: 6030);
        var taxi2 = LoadsheetService.FinalTaxiFuel(276, revised1, live2, out var burn2);
        var revised2 = A320WeightAndBalance.CalculateFinal(live2, taxi2);

        Assert.Equal(30, burn2);
        Assert.Equal(206, taxi2);
        Assert.Equal(60288, revised2.TakeoffWeight);
    }

    [Theory]
    [InlineData(6600)]   // an uplift of 500 kg: more fuel is not a burn
    [InlineData(6100)]   // no change
    [InlineData(5800)]   // 300 kg less, more than the taxi figure: a different fuel load, not a burn
    public void RevisedFinal_AFuelChangeThatIsNoStandBurn_KeepsTheWholeTaxiFigure(double fuelNow)
    {
        var first = A320WeightAndBalance.CalculateFinal(Efhk(), 276);
        var live = Efhk(fuelNow);

        var taxi = LoadsheetService.FinalTaxiFuel(276, first, live, out var burn);

        Assert.Equal(276, taxi);
        Assert.Equal(0, burn);
        Assert.Equal(54464 + fuelNow - 276, A320WeightAndBalance.CalculateFinal(live, taxi).TakeoffWeight);
    }

    [Fact]
    public void RevisedFinal_OfAFinalWithNoTaxiFigure_HasNone()
    {
        var first = A320WeightAndBalance.CalculateFinal(Efhk(), 0);

        var taxi = LoadsheetService.FinalTaxiFuel(276, first, Efhk(6060), out var burn);

        Assert.Equal(0, taxi); // one basis for the first final and its revision
        Assert.Equal(0, burn);
    }

    // ---- 3: a prelim without an OFP take-off weight ----

    [Fact]
    public void Prelim_WithoutAnOfpTakeoffWeight_TakesTheTaxiFuelOff()
    {
        var plan = new FlightPlanInputs { PassengerCount = 99, PlannedFuelKg = 6100, PlannedLandingFuelKg = 2600, TaxiFuelKg = 276 };

        var data = A320WeightAndBalance.CalculatePreliminary(plan, Efhk());

        Assert.Equal(54464 + 6100 - 276, data.TakeoffWeight);            // was 60,564, the ramp weight
        Assert.Equal(60288 - (6100 - 2600), data.LandingWeight);         // and the landing weight with it
        Assert.Equal(6100, data.FuelWeight);
        Assert.Equal(276, data.TaxiFuelDeductedKg);
        Assert.Equal(A320WeightAndBalance.TowBasisRampMinusTaxi, A320WeightAndBalance.TowBasis(data));
    }

    [Fact]
    public void Prelim_WithAnOfpTakeoffWeight_IsUnchanged()
    {
        var plan = new FlightPlanInputs
        {
            PassengerCount = 99, PlannedFuelKg = 6100, PlannedLandingFuelKg = 2600, TaxiFuelKg = 276,
            EstimatedZeroFuelWeightKg = 54464, EstimatedTakeoffWeightKg = 59988,
        };

        var data = A320WeightAndBalance.CalculatePreliminary(plan, Efhk());

        Assert.Equal(59988, data.TakeoffWeight);   // SimBrief's own figure, which has the taxi fuel off
        Assert.Equal(0, data.TaxiFuelDeductedKg);  // nothing taken off by the app
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6100)]
    [InlineData(9000)]
    public void Prelim_WithoutAUsableTaxiFigure_IsTheRampWeight_AsBefore(double taxi)
    {
        var plan = new FlightPlanInputs { PassengerCount = 99, PlannedFuelKg = 6100, TaxiFuelKg = taxi };

        var data = A320WeightAndBalance.CalculatePreliminary(plan, Efhk());

        Assert.Equal(54464 + 6100, data.TakeoffWeight);
        Assert.Equal(A320WeightAndBalance.TowBasisRamp, A320WeightAndBalance.TowBasis(data));
    }
}
