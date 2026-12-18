using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Speech.Checklists;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Issue #205, EGLL→LOWW 2026-11-14: on the Descent checklist's "Landing Elevation"
/// line the pilot read the elevation, the line accepted only "set" / "auto", and the FCU's
/// "Say again — which field?" answered instead — three runs in a row. A value read back on a
/// line that declares "set" or "checked" is that line's answer.</summary>
public sealed class ChecklistValueAnswerTests
{
    /// <summary>The shipped descent.json lines, as loaded.</summary>
    private static readonly ChecklistItemDefinition LandingElevation = new()
    {
        Say = "Landing Elevation", ExpectedResponse = "SET", AcceptedPhrases = ["set", "auto"],
    };

    private static readonly ChecklistItemDefinition EcamStatus = new()
    {
        Say = "ECAM Status", ExpectedResponse = "CHECKED", AcceptedPhrases = ["checked", "check"],
    };

    private static readonly ChecklistItemDefinition DescentBriefing = new()
    {
        Say = "Descent Briefing", ExpectedResponse = "COMPLETED", AcceptedPhrases = ["complete", "completed", "confirmed"],
    };

    [Theory]
    [InlineData("Eight.")]                              // voice.unmatched 06:18:38Z, reason not-an-answer
    [InlineData("Six hundred feet.")]
    [InlineData("600 feet.")]
    [InlineData("six zero zero")]
    [InlineData("Five hundred and ninety eight feet")]
    [InlineData("Landing elevation, six hundred feet.")] // the challenge said back before the value
    [InlineData("minus eleven feet")]
    [InlineData("Six hundred, set.")]                    // already accepted: "set" as a whole word
    [InlineData("set")]
    public void LandingElevation_TakesTheValueReadBack(string answer)
        => Assert.True(SpokenChecklistEngine.IsAccepted(LandingElevation, answer));

    [Theory]
    [InlineData("Descend flight level one seven zero")]  // said to ATC while the line waits
    [InlineData("turn left heading two two zero")]
    [InlineData("umm what was that noise")]
    [InlineData("feet")]                                 // a unit without a number
    [InlineData("elevation")]
    [InlineData("")]
    public void LandingElevation_DoesNotTakeOtherSpeech_ForItsAnswer(string heard)
        => Assert.False(SpokenChecklistEngine.IsAccepted(LandingElevation, heard));

    [Fact]
    public void TheRuleReadsTheLinesOwnAcceptedPhrases_NotItsName()
    {
        // "checked" declared: a value line too. Only the universal "checked": not one.
        Assert.True(ChecklistValueAnswer.LineTakesAValue(LandingElevation));
        Assert.True(ChecklistValueAnswer.LineTakesAValue(EcamStatus));
        Assert.False(ChecklistValueAnswer.LineTakesAValue(DescentBriefing));
        Assert.False(SpokenChecklistEngine.IsAccepted(DescentBriefing, "Six hundred feet."));
        Assert.True(SpokenChecklistEngine.IsAccepted(DescentBriefing, "checked"));

        // The same line under any other name, in a pilot's own checklist file.
        var renamed = new ChecklistItemDefinition { Say = "Field height", AcceptedPhrases = ["Set"] };
        Assert.True(SpokenChecklistEngine.IsAccepted(renamed, "Six hundred feet."));
    }

    // ---- issue #205, the first report (2026-11-01): "minimums 187" on the "Minimum" line ----

    /// <summary>The "Minimum" line of a descent.json from before the accepted phrases grew.</summary>
    private static readonly ChecklistItemDefinition MinimumOldFile = new()
    {
        Say = "Minimum", ExpectedResponse = "SET", AcceptedPhrases = ["set"],
    };

    private static readonly ChecklistItemDefinition BaroReference = new()
    {
        Say = "Baro Reference", ExpectedResponse = "SET", AcceptedPhrases = ["set"],
    };

    [Theory]
    [InlineData("Minimums one eight seven.")]
    [InlineData("minimums 187")]
    [InlineData("Decision altitude one eight seven feet")]
    [InlineData("decision height two hundred")]
    [InlineData("minima 187")]
    public void AReadBackOfTheLinesOwnSubject_IsTheLinesAnswer(string answer)
    {
        Assert.True(ChecklistValueAnswer.IsSubjectReadBack(MinimumOldFile, answer));
        Assert.True(SpokenChecklistEngine.IsAccepted(MinimumOldFile, answer));
    }

    [Theory]
    [InlineData("QNH one zero one three")]
    [InlineData("altimeter 1013")]
    [InlineData("altimeter standard")]
    public void TheAltimeterReadBack_AnswersTheBaroLine(string answer)
        => Assert.True(SpokenChecklistEngine.IsAccepted(BaroReference, answer));

    [Theory]
    [InlineData("Runway two seven right")]              // another subject
    [InlineData("altimeter one zero one three")]        // another subject
    [InlineData("V one one four one")]
    [InlineData("Read back minimums one eight seven")]  // a request to the read-back feature
    [InlineData("minimums check")]                      // no figure: another feature's phrase
    [InlineData("minimums")]
    [InlineData("heading one eight seven")]             // a command with a figure
    [InlineData("Descend flight level one eight zero")]
    [InlineData("speed two five zero")]
    public void OtherWords_AreNotTheMinimumLinesAnswer_SoNoCommandIsSwallowed(string heard)
    {
        Assert.False(ChecklistValueAnswer.IsSubjectReadBack(MinimumOldFile, heard));
        Assert.False(SpokenChecklistEngine.IsAccepted(MinimumOldFile, heard));
    }

    [Fact]
    public void TheSubjectRule_NeedsALineThatTakesAValue()
    {
        // An edited "Minimum" line with no "set" / "checked" of its own keeps its own answers.
        var edited = new ChecklistItemDefinition { Say = "Minimum", AcceptedPhrases = ["confirmed"] };
        Assert.False(SpokenChecklistEngine.IsAccepted(edited, "minimums one eight seven"));
        // A number line keeps its own parsing.
        var number = new ChecklistItemDefinition { Say = "Minimum", Expects = "number", AcceptedPhrases = ["set"] };
        Assert.False(ChecklistValueAnswer.Satisfies(number, "minimums one eight seven"));
        // The minimums read-back is not the answer to a line about something else.
        Assert.False(SpokenChecklistEngine.IsAccepted(LandingElevation, "minimums one eight seven"));
    }

    [Fact]
    public void LinesWithTheirOwnParsing_KeepIt()
    {
        // A flap-config line: digits there name a configuration, the engine's own read-back judges them.
        var flaps = new ChecklistItemDefinition { Say = "Flaps", Expects = "flapConfig", AcceptedPhrases = ["set"] };
        Assert.False(ChecklistValueAnswer.LineTakesAValue(flaps));

        // A number line accepted any number before, and still nothing but its phrases otherwise.
        var qnh = new ChecklistItemDefinition { Say = "Baro", Expects = "number", AcceptedPhrases = ["set"] };
        Assert.False(ChecklistValueAnswer.LineTakesAValue(qnh));
        Assert.True(SpokenChecklistEngine.IsAccepted(qnh, "one zero one seven"));
        Assert.False(SpokenChecklistEngine.IsAccepted(qnh, "checked"));
    }
}
