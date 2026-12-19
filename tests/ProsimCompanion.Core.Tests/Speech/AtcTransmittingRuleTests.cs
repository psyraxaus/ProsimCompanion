using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// "Wait for ATC to finish before the First Officer speaks" (2026-12-19, option
/// <c>sayIntentions.waitForAtcBeforeSpeaking</c>). The three sequences are the flight of
/// 2026-12-18: the L:var timeline, SayIntentions' text and the line that was spoken over the
/// controller. The clock is scripted; the L:vars go through the real subscription table.
/// </summary>
public sealed class AtcTransmittingRuleTests
{
    private const string Receiving = "L:SIAI_COM1_RECEIVING";
    private const string Ptt = "L:SIAI_RADIO_PTT";

    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 3, 35, 53, TimeSpan.Zero);

    private sealed class Rig
    {
        public Rig(bool readable = true)
        {
            Watch = new AtcRadioWatch(NullLogger<AtcRadioWatch>.Instance, Sim, () => Now);
            Rule = new AtcTransmittingRule(() => On, Watch.Judge, Released.Add, () => Now, () => Watch.LastAtcTextUtc);
            Core = new SpeechArbiterCore([Rule]);
            _ = Watch.Sample(); // opens the subscriptions
            if (readable)
            {
                Sim.Push(Receiving, 0);
                Sim.Push(Ptt, 0);
            }
        }

        public DateTimeOffset Now { get; private set; } = T0;
        public bool On { get; set; } = true;
        public TableSimVars Sim { get; } = new();
        public AtcRadioWatch Watch { get; }
        public AtcTransmittingRule Rule { get; }
        public SpeechArbiterCore Core { get; }
        public List<AtcWaitRelease> Released { get; } = [];

        /// <summary>Moves the clock to T0 + <paramref name="seconds"/>.</summary>
        public Rig At(double seconds)
        {
            Now = T0.AddSeconds(seconds);
            return this;
        }

        public void AtcText(string text) => Watch.NoteAtcText(text, Now);

        public void AtcTalks(bool talking) => Sim.Push(Receiving, talking ? 1 : 0);

        public ArbiterItem Enqueue(string text, SpeechPriority priority, string? tag)
            => Core.Enqueue(new SpeechRequest(text, priority, Tag: tag), Now, default, out _);

        /// <summary>One dequeue pass: the text of the line that may be spoken now, or null.</summary>
        public string? Take() => Core.TakeNext(SpeechContext.Unknown, Now).Next?.Request.Text;
    }

    // ---- the three sequences of 2026-12-18 ----

    [Fact]
    public void CrewCallReply_QueuedRightAfterAtcText_WaitsUntilAtcHasFinished()
    {
        // 03:35:53.673 ATC text "climb Flight-level-160"; 03:35:53.973 the reply was spoken.
        var rig = new Rig();
        rig.AtcText("Testair-four-two-one, climb Flight-level-160");
        rig.At(0.3).Enqueue("Engine anti-ice off, checked.", SpeechPriority.Normal, "crewCall");

        Assert.Null(rig.Take());            // the text is there, the audio has not started: wait for it
        rig.At(0.8).AtcTalks(true);
        Assert.Null(rig.At(2.0).Take());    // ATC is talking
        rig.At(4.0).AtcTalks(false);
        Assert.Null(rig.At(4.2).Take());    // the settle after the last word
        Assert.Equal("Engine anti-ice off, checked.", rig.At(4.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("released", release.Outcome);
        Assert.Equal("rise-window", release.Basis);
        Assert.Equal(TimeSpan.FromSeconds(4.2), release.Waited);
    }

    [Fact]
    public void ChecklistLine_QueuedWhileAtcTalks_Waits_AndTheLinesKeepTheirOrder()
    {
        // 03:53:40.016 ATC text (a long descent clearance); 03:53:40.487 "Descent Briefing".
        var rig = new Rig();
        rig.AtcText("Testair-four-two-one, Continue descent to FL220. Expect lower closer to destination. XILA6P arrival acknowledged");
        rig.At(0.2).AtcTalks(true);
        rig.At(0.47).Enqueue("Descent Briefing", SpeechPriority.Normal, "checklist");
        rig.At(0.6).Enqueue("Confirmed.", SpeechPriority.Normal, "checklist");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(5).Take());
        rig.At(8.5).AtcTalks(false);

        Assert.Equal("Descent Briefing", rig.At(9.0).Take());
        Assert.Equal("Confirmed.", rig.Take());
        Assert.All(rig.Released, r => Assert.Equal("lvar", r.Basis));
    }

    [Fact]
    public void HighUntaggedProcedureLine_WaitsForAtc()
    {
        // 03:17:43 "De-icing complete — packs on, ditching off." (High, no tag) over the controller.
        var rig = new Rig();
        rig.AtcTalks(true);
        rig.At(1).Enqueue("De-icing complete — packs on, ditching off.", SpeechPriority.High, null);

        Assert.Null(rig.Take());
        rig.At(3).AtcTalks(false);
        Assert.Equal("De-icing complete — packs on, ditching off.", rig.At(3.5).Take());
    }

    [Fact]
    public void CaptainOnTheAtcPushToTalk_AlsoHoldsTheLine()
    {
        var rig = new Rig();
        rig.Sim.Push(Ptt, 1);
        rig.Enqueue("Cabin is secure.", SpeechPriority.Normal, "cabin.secure");

        Assert.Null(rig.Take());
        rig.At(2).Sim.Push(Ptt, 0);
        Assert.Equal("Cabin is secure.", rig.At(2.5).Take());
    }

    // ---- what never waits ----

    [Theory]
    [InlineData(SpeechPriority.Critical, null)]
    [InlineData(SpeechPriority.Critical, "efato.engineout")]
    [InlineData(SpeechPriority.High, "missedApproach")]
    [InlineData(SpeechPriority.High, "efato.engineout")]
    [InlineData(SpeechPriority.High, "abnormal")]
    [InlineData(SpeechPriority.High, "abnormal:eng1Fire")]
    [InlineData(SpeechPriority.High, "positiveClimb")]
    [InlineData(SpeechPriority.High, "rotate")]
    [InlineData(SpeechPriority.High, "altitude:2500")]
    [InlineData(SpeechPriority.High, "oneThousand")]
    [InlineData(SpeechPriority.High, "stabilized:stable")]
    [InlineData(SpeechPriority.High, "rto.ecamOffer")]
    [InlineData(SpeechPriority.High, "gearStillDown")]
    [InlineData(SpeechPriority.High, "roles.control")]
    [InlineData(SpeechPriority.Normal, "fo.gear")]
    [InlineData(SpeechPriority.Normal, "sayintentions.tx")]
    [InlineData(SpeechPriority.Normal, "sayintentions")]
    public void SafetyCallouts_AndTheRadioLines_NeverWait(SpeechPriority priority, string? tag)
    {
        var rig = new Rig();
        rig.AtcTalks(true);
        rig.Enqueue("line", priority, tag);

        Assert.Equal("line", rig.Take());
        Assert.Empty(rig.Released);
    }

    // ---- the limits ----

    [Fact]
    public void AfterTheLongestWait_TheLineIsSpoken_AndTheEventSaysSo()
    {
        var rig = new Rig();
        rig.AtcTalks(true);
        rig.Enqueue("Seat belt signs, captain?", SpeechPriority.Normal, "cabin.query");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(19.9).Take());
        Assert.Equal("Seat belt signs, captain?", rig.At(20).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("max-wait", release.Outcome);
        Assert.Equal(AtcTransmittingRule.MaxDefer, release.Waited);
    }

    [Fact]
    public void TextWithNoAudioAfterIt_HoldsForTheRiseWindowOnly()
    {
        var rig = new Rig();
        rig.AtcText("Testair-four-two-one, Turn left heading 330.");
        rig.At(0.1).Enqueue("Flaps one.", SpeechPriority.Normal, "voice.command");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(2.9).Take());
        Assert.Equal("Flaps one.", rig.At(3.0).Take());
    }

    [Fact]
    public void TextThatArrivesAsAtcStops_AwaitsNoRise()
    {
        // The poll runs on the falling edge: the audio of this text has played already.
        var rig = new Rig();
        rig.AtcTalks(true);
        rig.At(3).AtcTalks(false);
        rig.At(3.1).AtcText("Testair-four-two-one, Turn left heading 330.");
        rig.At(3.6).Enqueue("Flaps one.", SpeechPriority.Normal, "voice.command");

        Assert.Equal("Flaps one.", rig.Take());
    }

    [Fact]
    public void UnreadableLvars_AreUnknown_NotClear_TheTextLengthIsTheWait()
    {
        var rig = new Rig(readable: false);
        Assert.False(rig.Watch.Sample().Readable);
        // Ten words at 2.5 words a second, plus 0.5 s = 4.5 s.
        rig.AtcText("one two three four five six seven eight nine ten");
        rig.At(0.3).Enqueue("Engine anti-ice off, checked.", SpeechPriority.Normal, "crewCall");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(4.4).Take());
        Assert.Equal("Engine anti-ice off, checked.", rig.At(4.5).Take());
        Assert.Equal("text-estimate", Assert.Single(rig.Released).Basis);
    }

    [Fact]
    public void UnreadableLvars_AndNoText_HoldNothing()
    {
        var rig = new Rig(readable: false);
        rig.Enqueue("Flaps one.", SpeechPriority.Normal, "voice.command");

        Assert.Equal("Flaps one.", rig.Take());
    }

    [Fact]
    public void OptionOff_NothingWaits()
    {
        var rig = new Rig { On = false };
        rig.AtcText("Testair-four-two-one, climb Flight-level-160");
        rig.AtcTalks(true);
        rig.Enqueue("Engine anti-ice off, checked.", SpeechPriority.Normal, "crewCall");

        Assert.Equal("Engine anti-ice off, checked.", rig.Take());
        Assert.Empty(rig.Released);
    }

    // ---- the read-back gate ----

    [Fact]
    public async Task ReadBack_WaitsForAtcsAudioToStart_AndToStop()
    {
        // 03:17:15.048 "Push and start approved." arrived; the gate saw a quiet radio for
        // 435 ms and the read-back went out over the controller.
        var sim = new TableSimVars();
        using var watch = new AtcRadioWatch(NullLogger<AtcRadioWatch>.Instance, sim);
        _ = watch.Sample();
        sim.Push(Receiving, 0);
        sim.Push(Ptt, 0);
        using var gate = new RadioClearGate(sim, NullLogger.Instance, null, watch);
        watch.NoteAtcText("Push and start approved. Face North-East.", DateTimeOffset.UtcNow);

        var wait = gate.WaitForClearAsync(answersAtcText: true, CancellationToken.None);
        await Task.Delay(700);
        Assert.False(wait.IsCompleted); // without the option the gate passed after 400 ms
        sim.Push(Receiving, 1);
        await Task.Delay(700);
        Assert.False(wait.IsCompleted);
        sim.Push(Receiving, 0);
        var result = await wait;

        Assert.True(result.WaitedForEdge);
        Assert.Equal("rise-window", result.PreWait);
        Assert.False(result.TimedOut);
        Assert.True(result.Waited >= TimeSpan.FromMilliseconds(1700), result.Waited.ToString());
    }

    [Fact]
    public async Task ReadBack_WithNoRise_FallsBackToTheSettle_AndSaysNoEdge()
    {
        var sim = new TableSimVars();
        using var watch = new AtcRadioWatch(NullLogger<AtcRadioWatch>.Instance, sim);
        _ = watch.Sample();
        sim.Push(Receiving, 0);
        sim.Push(Ptt, 0);
        using var gate = new RadioClearGate(sim, NullLogger.Instance, null, watch);
        watch.NoteAtcText("Turn left heading 330.", DateTimeOffset.UtcNow);

        var result = await gate.WaitForClearAsync(answersAtcText: true, CancellationToken.None);

        Assert.False(result.WaitedForEdge);
        Assert.Equal("rise-window", result.PreWait);
        Assert.InRange(result.Waited, AtcTalkJudge.RiseWindow, TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task ReadBack_OptionOff_IsTheGateOfBefore()
    {
        var sim = new TableSimVars();
        using var watch = new AtcRadioWatch(NullLogger<AtcRadioWatch>.Instance, sim);
        _ = watch.Sample();
        sim.Push(Receiving, 0);
        sim.Push(Ptt, 0);
        using var gate = new RadioClearGate(sim, NullLogger.Instance, null, watch);
        watch.NoteAtcText("Push and start approved. Face North-East.", DateTimeOffset.UtcNow);

        var result = await gate.WaitForClearAsync();

        Assert.Null(result.PreWait);
        Assert.InRange(result.Waited, RadioClearGate.Settle - TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2));
    }

    // ---- rc.20, CJ: was the wait for a call to us, or for other traffic? ----

    [Fact]
    public void AWaitForOtherTraffic_SaysNoAtcTextInTheWait()
    {
        var rig = new Rig();
        rig.At(-120).AtcText("Testair four two one, taxi via Yankee.");   // an old text: not of this wait
        rig.At(0).AtcTalks(true);
        rig.Enqueue("Transponder, set", SpeechPriority.Normal, "checklist");
        Assert.Null(rig.Take());

        rig.At(5).AtcTalks(false);
        Assert.Equal("Transponder, set", rig.At(6).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("released", release.Outcome);
        Assert.False(release.AtcTextDuringWait);
    }

    [Fact]
    public void TheFlightsCapCase_TheTextCameLateInTheWait_SoItWasACallToUs()
    {
        // 2026-12-18 23:50:14Z: the radio is busy for 21.2 s; the text comes 15.7 s after the start.
        var rig = new Rig();
        rig.At(0).AtcTalks(true);
        rig.Enqueue("ECAM memo, takeoff no blue", SpeechPriority.Normal, "checklist");
        Assert.Null(rig.Take());
        rig.At(15.7).AtcText("Testair four two one, new instructions: taxi to holding point runway one nine left.");
        Assert.Null(rig.At(19.9).Take());

        Assert.Equal("ECAM memo, takeoff no blue", rig.At(20.4).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("max-wait", release.Outcome);
        Assert.True(release.AtcTextDuringWait);
    }

    [Fact]
    public void AWaitThatStartsInTheRiseWindowOfANewText_CountsThatText()
    {
        var rig = new Rig();
        rig.At(0).AtcText("Testair four two one, hold position.");
        rig.At(1).Enqueue("Parking brake, set", SpeechPriority.Normal, "checklist");
        Assert.Null(rig.Take());

        Assert.Equal("Parking brake, set", rig.At(3.5).Take());

        Assert.True(Assert.Single(rig.Released).AtcTextDuringWait);
    }

    // ---- the judge ----

    [Fact]
    public void Judge_NamesTheReason()
    {
        var now = T0;
        Assert.Equal((true, "lvar"), AtcTalkJudge.Judge(new AtcRadioSample(true, true, now, null, 0), now));
        Assert.Equal((true, "settle"), AtcTalkJudge.Judge(new AtcRadioSample(true, false, now.AddMilliseconds(-200), null, 0), now));
        Assert.Equal((false, "clear"), AtcTalkJudge.Judge(new AtcRadioSample(true, false, now.AddMilliseconds(-400), null, 0), now));
        Assert.Equal((true, "rise-window"), AtcTalkJudge.Judge(new AtcRadioSample(true, false, null, now.AddSeconds(-1), 5), now));
        Assert.Equal((false, "clear"), AtcTalkJudge.Judge(new AtcRadioSample(true, false, null, now.AddSeconds(-3), 5), now));
        Assert.Equal((true, "text-estimate"), AtcTalkJudge.Judge(new AtcRadioSample(false, false, null, now.AddSeconds(-2), 5), now));
        Assert.Equal((false, "unknown"), AtcTalkJudge.Judge(new AtcRadioSample(false, false, null, now.AddSeconds(-2.5), 5), now));
        Assert.Equal((false, "unknown"), AtcTalkJudge.Judge(new AtcRadioSample(false, false, null, null, 0), now));
    }
}
