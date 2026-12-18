using ProsimCompanion.Speech.Day;
using Xunit;

namespace ProsimCompanion.Core.Tests.Day;

public sealed class StartDutyPhrasesTests
{
    [Theory]
    [InlineData("yes", true)]
    [InlineData("yes please", true)]
    [InlineData("affirm", true)]
    [InlineData("start the duty day", true)]
    [InlineData("go ahead", true)]
    [InlineData("no", false)]
    [InlineData("negative", false)]
    [InlineData("not now", false)]
    [InlineData("later", false)]
    [InlineData("no duty day today", false)]
    // A command is not an answer: it stays a command.
    [InlineData("flaps one", null)]
    [InlineData("gear up", null)]
    [InlineData("before start checklist", null)]
    [InlineData("set the correct frequency", null)]
    [InlineData("request pushback", null)]
    [InlineData("end duty day", null)]
    [InlineData("", null)]
    public void Interpret_ClassifiesTheAnswer(string heard, bool? expected)
        => Assert.Equal(expected, StartDutyPhrases.Interpret(heard));

    [Fact]
    public void Table_IsForTheStartDutyTopic()
    {
        Assert.Equal("startDuty", StartDutyPhrases.Table.Topic);
        Assert.Equal("day.start-offer", StartDutyPhrases.Table.EventName);
    }
}
