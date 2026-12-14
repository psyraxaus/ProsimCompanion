using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit BB (rc.19, 2026-12-15; W11). 2026-12-14: "Not yet." to "Seat belt signs,
/// captain?" at 02:09:33Z ("Repeat please") and "Seat belts on." at 02:11:23Z ("Say again?").
/// </summary>
public sealed class SeatbeltAnswerTests
{
    private readonly FakeFlightSource _flight = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly TestTimeProvider _time = new();
    private readonly SeatbeltAnswerService _service;

    public SeatbeltAnswerTests()
    {
        _service = new SeatbeltAnswerService(
            _flight, _arbiter, SpeechTestSupport.TempEventLog(), NullLogger<SeatbeltAnswerService>.Instance, _time);
    }

    private void Signs(bool on) => _flight.Snapshot = new FlightDataSnapshot { IsValid = true, SeatbeltSignsMode = on ? 1 : 0 };

    private static SeatbeltWordsKind Classify(string heard) => SeatbeltWords.Classify(CommandMatcher.Normalize(heard));

    // ---- the words ----

    [Theory]
    [InlineData("Not yet.")]
    [InlineData("Negative, not yet.")]
    [InlineData("No, not yet.")]
    [InlineData("Not yet, thanks.")]
    [InlineData("Not yet, thank you.")]
    public void NotYet_Words(string heard) => Assert.Equal(SeatbeltWordsKind.NotYet, Classify(heard));

    [Theory]
    [InlineData("Seat belts on.")]
    [InlineData("Seat belt signs on.")]
    [InlineData("Seatbelts on.")]
    [InlineData("Seat belts are on.")]
    [InlineData("Seat belts on, thank you.")]
    public void StatedOn_Words(string heard) => Assert.Equal(SeatbeltWordsKind.StatedOn, Classify(heard));

    [Theory]
    [InlineData("Not yet, gear down.")]              // a command follows: not an answer
    [InlineData("Negative, not yet, flaps one.")]
    [InlineData("Seat belts on and landing lights on.")]
    [InlineData("Seat belts off.")]
    [InlineData("Seat belts.")]
    [InlineData("Not now.")]
    [InlineData("Negative.")]
    [InlineData("Yet.")]
    [InlineData("")]
    public void AnythingElse_IsNotASeatbeltAnswer(string heard) => Assert.Equal(SeatbeltWordsKind.None, Classify(heard));

    // ---- "not yet" ----

    [Fact]
    public void NotYet_AfterTheAdvice_IsAcknowledgedCopied()
    {
        _service.NoteAdvice();
        _time.Now += TimeSpan.FromSeconds(12);

        Assert.True(_service.TryTake("Not yet."));

        Assert.Equal("Copied.", Assert.Single(_arbiter.Requests).Text);
    }

    [Fact]
    public void NotYet_WithNoAdvice_IsNotTaken()
    {
        Assert.False(_service.TryTake("Not yet."));
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void NotYet_AfterTheWindow_IsNotTaken()
    {
        _service.NoteAdvice();
        _time.Now += SeatbeltAnswerService.AnswerWindow + TimeSpan.FromSeconds(1);

        Assert.False(_service.TryTake("Not yet."));
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void NotYet_AnswersTheAdviceOnce()
    {
        _service.NoteAdvice();
        Assert.True(_service.TryTake("Negative, not yet."));
        Assert.False(_service.TryTake("Not yet."));
        Assert.Single(_arbiter.Requests);
    }

    // ---- "seat belts on" ----

    [Fact]
    public void SeatBeltsOn_WithTheSignsOn_IsReadBack_WithNoAdviceNeeded()
    {
        Signs(true);

        Assert.True(_service.TryTake("Seat belts on."));

        Assert.Equal("Seat belts on.", Assert.Single(_arbiter.Requests).Text);
    }

    [Fact]
    public void SeatBeltsOn_WithTheSignsOff_IsNotConfirmed()
    {
        Signs(false);

        Assert.False(_service.TryTake("Seat belt signs on."));
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void SeatBeltsOn_SettlesTheAdvice_SoALaterNotYetIsNotItsAnswer()
    {
        Signs(true);
        _service.NoteAdvice();
        Assert.True(_service.TryTake("Seat belts on."));

        Assert.False(_service.TryTake("Not yet."));
    }

    [Fact]
    public void OtherWords_AreNeverTaken()
    {
        Signs(true);
        _service.NoteAdvice();

        Assert.False(_service.TryTake("Not yet, gear down."));
        Assert.False(_service.TryTake("Gear down."));
        Assert.Empty(_arbiter.Requests);
    }
}
