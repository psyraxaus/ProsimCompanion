using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Which checklist a spoken name means in which phase, and the words of a held
/// checklist (EGLL→EFHK on rc.13, 2026-12-10).</summary>
public sealed class ChecklistStartResolverTests
{
    private static readonly List<ChecklistDefinition> Definitions =
    [
        new() { Checklist = "Taxi" },
        new() { Checklist = "Lineup" },
        new() { Checklist = "Taxi In" },
        new() { Checklist = "Below the Line", StartPhrases = ["below the line", "below the line checklist"] },
    ];

    private static string? Resolve(string phrase, string? heard, FlightPhase? phase, List<ChecklistDefinition>? definitions = null)
        => ChecklistStartResolver.Resolve(definitions ?? Definitions, phrase, heard, phase)?.Checklist;

    [Theory]
    [InlineData(FlightPhase.LandingRollout)]
    [InlineData(FlightPhase.TaxiIn)]
    [InlineData(FlightPhase.Shutdown)]
    public void TaxiChecklist_AfterLanding_MeansTaxiIn(FlightPhase phase)
    {
        Assert.Equal("Taxi In", Resolve("taxi checklist", null, phase));
        Assert.Equal("Taxi In", Resolve("request taxi checklist", "Request taxi checklist.", phase));
    }

    [Theory]
    [InlineData(FlightPhase.Preflight)]
    [InlineData(FlightPhase.PushbackAndStart)]
    [InlineData(FlightPhase.TaxiOut)]
    [InlineData(FlightPhase.Unknown)]
    [InlineData(null)]
    public void TaxiChecklist_BeforeTheFlight_MeansTaxi(FlightPhase? phase)
        => Assert.Equal("Taxi", Resolve("taxi checklist", "Taxi checklist.", phase));

    [Theory]
    [InlineData(FlightPhase.TaxiOut)]
    [InlineData(FlightPhase.PushbackAndStart)]
    [InlineData(FlightPhase.Departure)]
    public void TaxiInHeard_SnappedToTaxi_IsNeverTheTaxiChecklist(FlightPhase phase)
    {
        // The snapper bent "Taxi in checklist." to "taxi checklist": the pilot's words win.
        Assert.Equal("Taxi In", Resolve("taxi checklist", "Taxi in checklist.", phase));

        // With no Taxi In checklist in the set there is no start at all — never Taxi.
        List<ChecklistDefinition> withoutTaxiIn = [new() { Checklist = "Taxi" }];
        Assert.Null(Resolve("taxi checklist", "Taxi in checklist.", phase, withoutTaxiIn));
    }

    [Fact]
    public void TaxiChecklist_AfterLanding_WithNoTaxiInChecklist_StaysTaxi()
    {
        List<ChecklistDefinition> withoutTaxiIn = [new() { Checklist = "Taxi" }];
        Assert.Equal("Taxi", Resolve("taxi checklist", null, FlightPhase.TaxiIn, withoutTaxiIn));
    }

    [Fact]
    public void OtherNames_AreNotTouchedByThePhase()
    {
        Assert.Equal("Lineup", Resolve("lineup checklist", null, FlightPhase.TaxiIn));
        Assert.Equal("Taxi In", Resolve("taxi in checklist", null, FlightPhase.TaxiOut));
        Assert.Equal("Below the Line", Resolve("Below the line.", null, FlightPhase.TaxiIn));
        Assert.Null(Resolve("gear up", null, FlightPhase.TaxiIn));
        Assert.Null(Resolve("", null, FlightPhase.TaxiIn));
    }

    [Theory]
    [InlineData("continue checklist", true)]
    [InlineData("continue the checklist", true)]
    [InlineData("resume the checklist", true)]
    [InlineData("okay continue the checklist please", true)]
    [InlineData("resume my checklist", true)]
    [InlineData("continue", false)]
    [InlineData("landing checklist", false)]
    [InlineData("cancel the checklist do not continue", false)]
    [InlineData("restart checklist and continue", false)]
    public void WantsResume_NeedsTheChecklistAndAResumeWord(string normalized, bool expected)
        => Assert.Equal(expected, ChecklistStartResolver.WantsResume(normalized));

    [Theory]
    [InlineData("on", true)]
    [InlineData("strobe on", true)]
    [InlineData("it is set", true)]
    [InlineData("strobon", false)]
    [InlineData("reset", false)]
    [InlineData("", false)]
    [InlineData("the gate is on the left side", false)]
    public void IsHeldItemAnswer_ShortUtteranceWithAnAcceptedPhrase(string normalized, bool expected)
    {
        var strobe = new ChecklistItemDefinition { Say = "Strobe", AcceptedPhrases = ["on", "set"] };
        Assert.Equal(expected, ChecklistStartResolver.IsHeldItemAnswer(strobe, normalized));
    }

    [Theory]
    [InlineData("eighty degrees continue checklist", "resume checklist")]
    [InlineData("continue the checklist now", "resume checklist")]
    [InlineData("resume the checklist please", "resume checklist")]
    [InlineData("we continue as planned", null)]
    public void ControlWords_TheLongResumeFormsCountAtTheEdge(string normalized, string? expected)
        => Assert.Equal(expected, ChecklistControlWords.AtEdge(normalized));
}
