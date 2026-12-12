using System.Text.Json;
using ProsimCompanion.Speech.Questions;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The lookout call and the greetings (EFHK 2026-12-11 on rc.15, FIN1897): "Clear left side."
/// at 02:58:01Z got the place answer, "Welcome aboard." at 02:13:54Z got "Repeat please.",
/// "How you doing?" at 02:48:31Z got "Didn't catch that.".
/// </summary>
public class CrewCallCoreTests
{
    private static CrewCallVerdict Decide(string heard, bool enabled = true, bool onGround = true, bool sterile = false,
        bool foAway = false, double? confidence = null, int index = 0, string? foName = "Marcus Lind")
        => CrewCallCore.Decide(CommandMatcher.Normalize(heard), enabled, onGround, sterile, foAway, confidence, index, foName);

    // 2026-12-12: after a welcome form only the FO's name and courtesy words - never a command.
    [Theory]
    [InlineData("Welcome aboard")]
    [InlineData("Welcome aboard Marcus")]
    [InlineData("Welcome aboard, Marcus Lind.")]
    [InlineData("Welcome aboard captain")]
    [InlineData("Welcome on board, mate.")]
    [InlineData("Welcome aboard again my friend")]
    [InlineData("Welcome onboard Marcus, thank you")]
    [InlineData("Welcome aboard to the team")]
    [InlineData("Welcome aboard with us today")]
    public void AWelcome_WithTheFoNameOrCourtesyWords_IsAGreeting(string heard)
        => Assert.Equal(CrewCallKind.Greeting, Decide(heard).Kind);

    [Theory]
    [InlineData("Welcome aboard gear down")]
    [InlineData("Welcome aboard flaps one")]
    [InlineData("Welcome aboard set QNH")]
    [InlineData("Welcome aboard Marcus gear down")]
    [InlineData("Welcome aboard captain flaps one")]
    [InlineData("Welcome aboard Stefan")]                                   // not the FO on duty
    [InlineData("Welcome aboard today today today today today")]           // a sentence, not a greeting
    [InlineData("Welcome aboard everyone")]
    public void AWelcome_WithAnyOtherWord_IsNotAGreeting(string heard)
        => Assert.Equal(CrewCallDecision.NotACrewCall, Decide(heard).Decision);

    [Fact]
    public void WithNoFoOnDuty_ANameIsNotAGreeting_ButTheBareWelcomeIs()
    {
        Assert.Equal(CrewCallDecision.NotACrewCall, Decide("Welcome aboard Marcus", foName: null).Decision);
        Assert.Equal(CrewCallKind.Greeting, Decide("Welcome aboard", foName: null).Kind);
        Assert.Equal(CrewCallKind.Greeting, Decide("Welcome aboard captain", foName: " ").Kind);
    }

    // The other forms are exact (HowAreYouForms, MeetForms) and the lookout is anchored at both ends.
    [Theory]
    [InlineData("How are you gear down")]
    [InlineData("How you doing flaps one")]
    [InlineData("Nice to meet you set QNH")]
    [InlineData("Gear down nice to meet you")]
    [InlineData("Clear left side gear up")]
    [InlineData("Gear up clear left side")]
    [InlineData("Left side clear flaps one")]
    public void TheOtherGreetings_AndTheLookout_TakeNoExtraWord(string heard)
        => Assert.Equal(CrewCallDecision.NotACrewCall, Decide(heard).Decision);

    [Theory]
    [InlineData("Clear left side.", "Clear right side.")] // the flight's own line
    [InlineData("Clear left.", "Clear right side.")]
    [InlineData("Clear on the left.", "Clear right side.")]
    [InlineData("It's clear on my left", "Clear right side.")]
    [InlineData("Left side clear", "Clear right side.")]
    [InlineData("Left side is clear.", "Clear right side.")]
    [InlineData("Clear right side.", "Clear left side.")]
    [InlineData("Clear right", "Clear left side.")]
    [InlineData("And clear to the right.", "Clear left side.")]
    public void TheLookoutCall_IsAnsweredWithTheOtherSide_OnTheGround(string heard, string reply)
    {
        var verdict = Decide(heard);

        Assert.Equal(CrewCallDecision.Reply, verdict.Decision);
        Assert.Equal(CrewCallKind.Lookout, verdict.Kind);
        Assert.Equal(reply, verdict.Reply);
    }

    [Theory]
    [InlineData("Welcome aboard.", "Thank you, Captain.")]   // the flight's own line
    [InlineData("Welcome on board.", "Thank you, Captain.")]
    [InlineData("Welcome aboard, Marcus.", "Thank you, Captain.")]
    [InlineData("How you doing?", "Good, thanks, Captain.")] // the flight's own line
    [InlineData("How are you doing?", "Good, thanks, Captain.")]
    [InlineData("How are you today?", "Good, thanks, Captain.")]
    [InlineData("Nice to meet you.", "Likewise, Captain.")]
    public void AGreeting_GetsAShortReply(string heard, string reply)
    {
        var verdict = Decide(heard, onGround: false);

        Assert.Equal(CrewCallDecision.Reply, verdict.Decision);
        Assert.Equal(CrewCallKind.Greeting, verdict.Kind);
        Assert.Equal(reply, verdict.Reply);
    }

    [Fact]
    public void GreetingReplies_TakeTurns()
    {
        Assert.Equal("Good, thanks, Captain.", Decide("how are you", index: 0).Reply);
        Assert.Equal("All good, thank you.", Decide("how are you", index: 1).Reply);
        Assert.Equal("Doing well, thanks, Captain.", Decide("how are you", index: 2).Reply);
        Assert.Equal("Good, thanks, Captain.", Decide("how are you", index: 3).Reply);
    }

    // The whole utterance, or nothing: a command, a question or a longer sentence is never a crew call.
    [Theory]
    [InlineData("Clear left side and set heading two seven zero")]
    [InlineData("Clear")]
    [InlineData("Clear the scratchpad")]
    [InlineData("Cleared for takeoff")]
    [InlineData("Clear of the runway")]
    [InlineData("Left side")]
    [InlineData("What is that on the left side")]
    [InlineData("Traffic on the left")]
    [InlineData("Turn left")]
    [InlineData("Welcome aboard ladies and gentlemen this is your captain")]
    [InlineData("How are you getting on with the performance")]
    [InlineData("How is the fuel")]
    [InlineData("How are we doing on fuel")]
    [InlineData("Welcome")]
    [InlineData("")]
    public void AnythingElse_IsNotACrewCall(string heard)
    {
        var verdict = Decide(heard);

        Assert.Equal(CrewCallDecision.NotACrewCall, verdict.Decision);
        Assert.Null(verdict.Reply);
    }

    [Theory]
    [InlineData(false, true, false, false, null, "switched-off")]
    [InlineData(true, true, true, false, null, "sterile")]
    [InlineData(true, true, false, true, null, "fo-away")]
    [InlineData(true, false, false, false, null, "not-on-ground")]
    [InlineData(true, true, false, false, 0.4, "low-confidence")]
    public void TheLookoutCall_IsAbsorbedInSilence_OutsideItsGate(bool enabled, bool onGround, bool sterile, bool foAway, double? confidence, string reason)
    {
        var verdict = Decide("Clear left side.", enabled, onGround, sterile, foAway, confidence);

        Assert.Equal(CrewCallDecision.Absorb, verdict.Decision);
        Assert.Equal(reason, verdict.Reason);
        Assert.Null(verdict.Reply);
    }

    // ---- The lookout QUESTION (LGTS 2026-12-12 on rc.16, 01:18:32Z in the pushback: "Are we
    // clear on the right side?" went to the LLM and got the nav-light defect for an answer) ----

    [Theory]
    [InlineData("Are we clear on the right side?", "Clear right side.")] // the flight's own line
    [InlineData("Are we clear on the right?", "Clear right side.")]
    [InlineData("Are we clear right?", "Clear right side.")]
    [InlineData("Are we clear right side?", "Clear right side.")]
    [InlineData("Is the right side clear?", "Clear right side.")]
    [InlineData("Is right clear?", "Clear right side.")]
    [InlineData("Okay, is it clear on the right?", "Clear right side.")]
    [InlineData("Clear on your side?", "Clear right side.")]             // the FO's side
    [InlineData("Are we clear on your side?", "Clear right side.")]
    [InlineData("Is your side clear?", "Clear right side.")]
    [InlineData("Are we clear on the left side?", "Clear left side.")]
    [InlineData("Are we clear left?", "Clear left side.")]
    [InlineData("Is the left side clear?", "Clear left side.")]
    [InlineData("Am I clear on the left?", "Clear left side.")]
    public void TheLookoutQuestion_IsAnsweredForTheSideAsked_OnTheGround(string heard, string reply)
    {
        var verdict = Decide(heard);

        Assert.Equal(CrewCallDecision.Reply, verdict.Decision);
        Assert.Equal(CrewCallKind.LookoutQuery, verdict.Kind);
        Assert.Equal(reply, verdict.Reply);
    }

    [Theory]
    [InlineData(false, true, false, false, null, "switched-off")] // absorbed like the statement: never the LLM
    [InlineData(true, false, false, false, null, "not-on-ground")]
    [InlineData(true, true, true, false, null, "sterile")]
    [InlineData(true, true, false, true, null, "fo-away")]
    [InlineData(true, true, false, false, 0.4, "low-confidence")]
    public void TheLookoutQuestion_IsAbsorbedInSilence_OutsideItsGate(bool enabled, bool onGround, bool sterile, bool foAway, double? confidence, string reason)
    {
        foreach (var heard in new[] { "Are we clear on the right side?", "Is the left side clear?", "Clear on your side?" })
        {
            var verdict = Decide(heard, enabled, onGround, sterile, foAway, confidence);

            Assert.Equal(CrewCallDecision.Absorb, verdict.Decision);
            Assert.Equal(CrewCallKind.LookoutQuery, verdict.Kind);
            Assert.Equal(reason, verdict.Reason);
            Assert.Null(verdict.Reply);
        }
    }

    [Theory]
    [InlineData("Are we clear on the right side for takeoff?")]
    [InlineData("Are we clear on the right side, gear up")]
    [InlineData("Are we clear?")]
    [InlineData("Are we clear to land?")]
    [InlineData("Are we clear of the runway on the right?")]
    [InlineData("Is the right engine clear?")]
    [InlineData("Is the right side of the aircraft clear of ice?")]
    [InlineData("What is on your side?")]
    public void TheLookoutQuestion_TakesNoExtraWord(string heard)
        => Assert.Equal(CrewCallDecision.NotACrewCall, Decide(heard).Decision);

    [Fact]
    public void TheLookoutQuestion_LeavesTheStatementFormsAsTheyWere()
    {
        // The statement forms keep their result: the OTHER side, kind Lookout.
        foreach (var statement in new[] { "Clear left side.", "Clear on the left.", "Left side clear", "It's clear on my left", "And clear to the right." })
        {
            var normalized = CommandMatcher.Normalize(statement);
            Assert.True(CrewCallCore.TryLookout(normalized, out _));
            Assert.False(CrewCallCore.TryLookoutQuery(normalized, out _));
            Assert.Equal(CrewCallKind.Lookout, Decide(statement).Kind);
        }

        Assert.False(CrewCallCore.TryLookout(CommandMatcher.Normalize("Are we clear on the right side?"), out _));
        Assert.True(CrewCallCore.IsLookoutCall(CommandMatcher.Normalize("Are we clear on the right side?")));
    }

    [Fact]
    public void AGreeting_NeedsNoGround_ButTheSwitch()
    {
        Assert.Equal(CrewCallDecision.Reply, Decide("Welcome aboard.", onGround: false).Decision);
        Assert.Equal("switched-off", Decide("Welcome aboard.", enabled: false).Reason);
        Assert.Equal("sterile", Decide("How you doing?", sterile: true).Reason);
    }

    // The routing fix, always on: a lookout call is never a place question.
    [Theory]
    [InlineData("Clear left side.", false)]
    [InlineData("Clear right side.", false)]
    [InlineData("Clear on the left.", false)]
    [InlineData("Left side clear.", false)]
    [InlineData("What is that city on the left side", true)]
    [InlineData("What's out the window on the right side", true)]
    public void TheLookoutCall_IsNotAPlaceQuestion(string heard, bool place)
    {
        var normalized = CommandMatcher.Normalize(heard);

        Assert.Equal(place, FoQuestionCore.IsPlaceQuestion(normalized));
        Assert.Equal(place, FoQuestionCore.IsQuestion(heard, new ProsimCompanion.Core.Configuration.FoQuestionOptions { Enabled = true, WhereAreWe = true }));
    }

    // 02:56:06Z "Neutral." to After Start "Rudder Trim" was not an answer; 02:59:04Z "Completed."
    // to Taxi "Briefing" was not one either - on the sim PC's own edited copy of taxi.json
    // (kept since 2026-09-27, ADR-0007); the shipped file has accepted it since 2026-11-01.
    [Theory]
    [InlineData("after-start.json", "Rudder Trim", "neutral")]
    [InlineData("after-start.json", "Rudder Trim", "zero")]
    [InlineData("taxi.json", "Briefing", "completed")]
    [InlineData("taxi.json", "Briefing", "complete")]
    [InlineData("taxi.json", "Briefing", "confirmed")]
    public void TheShippedChecklists_AcceptTheAnswer(string file, string line, string answer)
    {
        var path = Path.Combine(RepoRoot(), "src", "ProsimCompanion.App", "config", "checklists", file);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var item = document.RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("say").GetString() == line);

        Assert.Contains(answer, item.GetProperty("acceptedPhrases").EnumerateArray().Select(p => p.GetString()));
        Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("confirmCallout").GetString()));
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.sln"))
            && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root not found");
    }
}
