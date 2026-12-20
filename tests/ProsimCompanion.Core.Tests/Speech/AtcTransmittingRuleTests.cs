using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Radios;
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
            Rule = new AtcTransmittingRule(
                () => On, Watch.JudgeTalk, Released.Add, () => Now, () => Watch.LastAtcTextUtc, () => Policy,
                () =>
                {
                    AudibleAsked++;
                    return Audible;
                });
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
        public AtcWaitPolicy Policy { get; set; } = AtcWaitPolicy.Off;

        /// <summary>rc.21, DB: "can the pilot hear ATC?" (the option off = always audible).</summary>
        public AtcAudibility Audible { get; set; } = AtcAudibility.Assumed(AtcAudibility.OptionOff);

        public int AudibleAsked { get; private set; }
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

    // ---- rc.21, DB: no line waits for ATC that the pilot cannot hear ----

    [Fact]
    public void AtcNotAudible_NoLineWaits_AndThereIsNoWaitToReport()
    {
        var rig = new Rig { Audible = new AtcAudibility(false, AtcAudibility.AcpLatch) };
        rig.AtcTalks(true);
        rig.At(1).Enqueue("Tech log: one open item.", SpeechPriority.Normal, "techlog");
        rig.Enqueue("Confirmed.", SpeechPriority.Normal, "checklist");

        Assert.Equal("Confirmed.", rig.Take() is { } first && first == "Tech log: one open item." ? rig.Take() : null);
        Assert.Empty(rig.Released);
    }

    [Fact]
    public void ThePilotSwitchesVhf1OffInTheWait_TheLineIsSpokenAtOnce_AndTheEventSaysWhy()
    {
        var rig = new Rig { Audible = new AtcAudibility(true, AtcAudibility.Heard) };
        rig.AtcTalks(true);
        rig.At(1).Enqueue("Tech log: one open item.", SpeechPriority.Normal, "techlog");
        Assert.Null(rig.Take());
        Assert.Null(rig.At(3).Take());

        rig.Audible = new AtcAudibility(false, AtcAudibility.AcpVolume);
        Assert.Equal("Tech log: one open item.", rig.At(3.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("not-audible", release.Outcome);
        Assert.False(release.AtcAudible);
        Assert.Equal(AtcAudibility.AcpVolume, release.AudibleBasis);
        Assert.Equal(TimeSpan.FromSeconds(2.5), release.Waited);
    }

    [Fact]
    public void AtcAudible_TheLineWaitsAsBefore_AndTheEventCarriesTheAnswer()
    {
        var rig = new Rig { Audible = new AtcAudibility(true, AtcAudibility.Heard) };
        rig.AtcTalks(true);
        rig.At(1).Enqueue("Tech log: one open item.", SpeechPriority.Normal, "techlog");
        Assert.Null(rig.Take());
        rig.At(5).AtcTalks(false);
        Assert.Equal("Tech log: one open item.", rig.At(5.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("released", release.Outcome);
        Assert.True(release.AtcAudible);
        Assert.Equal(AtcAudibility.Heard, release.AudibleBasis);
    }

    [Fact]
    public void TheAudioPanelIsNotRead_WhileTheRadioIsQuiet_OrForALineThatNeverWaits()
    {
        var rig = new Rig { Audible = new AtcAudibility(false, AtcAudibility.AcpLatch) };
        rig.At(1).Enqueue("Tech log: one open item.", SpeechPriority.Normal, "techlog");
        Assert.Equal("Tech log: one open item.", rig.Take());

        rig.At(10).AtcTalks(true);
        rig.Enqueue("Minimum.", SpeechPriority.Critical, "minimum");
        Assert.Equal("Minimum.", rig.Take());

        Assert.Equal(0, rig.AudibleAsked);
    }

    [Fact]
    public void AnAudibleCheckThatThrows_NeverDropsTheWait()
    {
        var watch = new AtcRadioWatch(NullLogger<AtcRadioWatch>.Instance, new TableSimVars(), () => T0);
        var rule = new AtcTransmittingRule(
            () => true,
            () => new AtcTalk(true, "lvar", AtcRadioState.OtherTraffic, TimeSpan.FromSeconds(4)),
            audible: () => throw new InvalidOperationException("no audio"));
        var core = new SpeechArbiterCore([rule]);
        core.Enqueue(new SpeechRequest("Tech log: one open item.", SpeechPriority.Normal, Tag: "techlog"), T0, default, out _);

        Assert.Null(core.TakeNext(SpeechContext.Unknown, T0).Next);
        watch.Dispose();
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

    // ---- rc.21, DA: replies do not wait for other traffic ----
    // Flight of 2026-12-19: 33 waits, 30 for other traffic; a checklist response waited
    // 10.2 s, "Disregarded." 7.7 s.

    private static readonly AtcWaitPolicy RepliesOn = new(true, TimeSpan.FromSeconds(1.5));

    [Theory]
    // line kind, radio state, option, short wait (s) -> longest wait (s), "only while the transmission just started"
    [InlineData(SpeechLineKind.Reply, AtcRadioState.OtherTraffic, false, 1.5, 20, false)]
    [InlineData(SpeechLineKind.Reply, AtcRadioState.AtcToUs, false, 1.5, 20, false)]
    [InlineData(SpeechLineKind.OwnInitiative, AtcRadioState.OtherTraffic, false, 1.5, 20, false)]
    [InlineData(SpeechLineKind.OwnInitiative, AtcRadioState.AtcToUs, false, 1.5, 20, false)]
    [InlineData(SpeechLineKind.Reply, AtcRadioState.AtcToUs, true, 1.5, 3, false)]
    [InlineData(SpeechLineKind.Reply, AtcRadioState.OtherTraffic, true, 1.5, 1.5, true)]
    [InlineData(SpeechLineKind.Reply, AtcRadioState.OtherTraffic, true, 0, 0, true)]
    [InlineData(SpeechLineKind.Reply, AtcRadioState.AtcToUs, true, 0, 3, false)]
    [InlineData(SpeechLineKind.OwnInitiative, AtcRadioState.OtherTraffic, true, 1.5, 20, false)]
    [InlineData(SpeechLineKind.OwnInitiative, AtcRadioState.AtcToUs, true, 1.5, 20, false)]
    [InlineData(SpeechLineKind.SafetyCallout, AtcRadioState.OtherTraffic, false, 1.5, 0, false)]
    [InlineData(SpeechLineKind.SafetyCallout, AtcRadioState.AtcToUs, false, 1.5, 0, false)]
    [InlineData(SpeechLineKind.SafetyCallout, AtcRadioState.OtherTraffic, true, 1.5, 0, false)]
    [InlineData(SpeechLineKind.SafetyCallout, AtcRadioState.AtcToUs, true, 1.5, 0, false)]
    public void TheTable_LineKind_RadioState_Option(
        SpeechLineKind kind, AtcRadioState state, bool option, double shortWaitSeconds, double capSeconds, bool onlyWhileJustStarted)
    {
        var decision = AtcTransmittingRule.Decide(kind, state, new AtcWaitPolicy(option, TimeSpan.FromSeconds(shortWaitSeconds)));

        Assert.Equal(TimeSpan.FromSeconds(capSeconds), decision.Cap);
        Assert.Equal(capSeconds > 0, decision.Waits);
        Assert.Equal(onlyWhileJustStarted, decision.OnlyWhileJustStarted);
    }

    [Theory]
    [InlineData("Disregarded.", SpeechPriority.High, "fo.disregard", SpeechLineKind.Reply)]
    [InlineData("Engine anti-ice off, checked.", SpeechPriority.Normal, "crewCall", SpeechLineKind.Reply)]
    [InlineData("Copied.", SpeechPriority.Normal, "flow.acknowledged", SpeechLineKind.Reply)]
    [InlineData("V1, V R, V2, Flex Temp", SpeechPriority.Normal, "checklist", SpeechLineKind.Reply)]
    [InlineData("Checklist cancelled.", SpeechPriority.Normal, "checklist.cancelled", SpeechLineKind.Reply)]
    [InlineData("QNH one zero zero five set.", SpeechPriority.High, "fo.baro", SpeechLineKind.Reply)]
    [InlineData("Say again?", SpeechPriority.Normal, "reject", SpeechLineKind.Reply)]
    [InlineData("Stand by.", SpeechPriority.High, "fo.standby", SpeechLineKind.Reply)]
    [InlineData("The checklist file has an error.", SpeechPriority.Normal, "checklist.file-error", SpeechLineKind.OwnInitiative)]
    [InlineData("Noticed a defect. I'll pop it in the tech log.", SpeechPriority.Low, "techlog", SpeechLineKind.OwnInitiative)]
    [InlineData("That's the duty day complete.", SpeechPriority.Low, "day.debrief", SpeechLineKind.OwnInitiative)]
    [InlineData("Destination ATIS now information India.", SpeechPriority.Normal, "fo.destination-weather", SpeechLineKind.OwnInitiative)]
    [InlineData("Transition altitude.", SpeechPriority.Normal, "transition.reminder", SpeechLineKind.OwnInitiative)]
    [InlineData("De-icing complete.", SpeechPriority.High, null, SpeechLineKind.OwnInitiative)]
    [InlineData("V one.", SpeechPriority.High, "v1", SpeechLineKind.SafetyCallout)]
    [InlineData("Minimums.", SpeechPriority.High, "minimums", SpeechLineKind.SafetyCallout)]
    [InlineData("Go around, flaps.", SpeechPriority.Critical, "checklist", SpeechLineKind.SafetyCallout)]
    [InlineData("Testair four two one, descending.", SpeechPriority.Normal, "sayintentions.tx", SpeechLineKind.SafetyCallout)]
    public void TheKindOfALine_ComesFromItsTag(string text, SpeechPriority priority, string? tag, SpeechLineKind expected)
        => Assert.Equal(expected, SpeechLineKinds.Of(new SpeechRequest(text, priority, Tag: tag)));

    [Fact]
    public void TheKindACallerGives_Wins_ButNeverOverALineThatNeverWaits()
    {
        Assert.Equal(SpeechLineKind.Reply, SpeechLineKinds.Of(new SpeechRequest("Crosswind limit 38 knots.", Tag: "wind.limits", Kind: SpeechLineKind.Reply)));
        Assert.Equal(SpeechLineKind.OwnInitiative, SpeechLineKinds.Of(new SpeechRequest("Crosswind limit 38 knots.", Tag: "wind.limits")));
        Assert.Equal(SpeechLineKind.SafetyCallout, SpeechLineKinds.Of(new SpeechRequest("Rotate.", SpeechPriority.High, Tag: "rotate", Kind: SpeechLineKind.Reply)));
        Assert.Equal(SpeechLineKind.SafetyCallout, SpeechLineKinds.Of(new SpeechRequest("Line.", Tag: "advisory", Kind: SpeechLineKind.SafetyCallout)));
    }

    [Fact]
    public void Reply_OtherTrafficThatTalksForSomeTime_IsSpokenAtOnce()
    {
        var rig = new Rig { Policy = RepliesOn };
        rig.AtcTalks(true);
        rig.At(5).Enqueue("Disregarded.", SpeechPriority.High, "fo.disregard");

        Assert.Equal("Disregarded.", rig.Take());
        Assert.Empty(rig.Released);
    }

    // rc.21, DC (owner): the one-word acknowledgements are replies. Each is spoken at once
    // while another aircraft talks; with the option off each waits as in rc.20.
    [Theory]
    [InlineData("Disregarded.", SpeechPriority.High, "fo.disregard")]
    [InlineData("Checked.", SpeechPriority.Normal, "checklist")]
    [InlineData("Checked.", SpeechPriority.Normal, "crewCall")]
    [InlineData("Copied.", SpeechPriority.Normal, "flow.acknowledged")]
    [InlineData("Copied.", SpeechPriority.Normal, "cabin.seatbelts.answer")]
    public void AOneWordAcknowledgement_IsAReply_AndDoesNotWaitForOtherTraffic(string text, SpeechPriority priority, string tag)
    {
        Assert.Equal(SpeechLineKind.Reply, SpeechLineKinds.Of(new SpeechRequest(text, priority, Tag: tag)));

        var on = new Rig { Policy = RepliesOn };
        on.AtcTalks(true);
        on.At(5).Enqueue(text, priority, tag);
        Assert.Equal(text, on.Take());
        Assert.Empty(on.Released);

        var off = new Rig();
        off.AtcTalks(true);
        off.At(5).Enqueue(text, priority, tag);
        Assert.Null(off.Take());
    }

    [Fact]
    public void Reply_OtherTrafficThatJustStarted_WaitsTheShortTimeOnly()
    {
        var rig = new Rig { Policy = RepliesOn };
        rig.AtcTalks(true);
        rig.At(0.4).Enqueue("V1, V R, V2, Flex Temp", SpeechPriority.Normal, "checklist");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(1.4).Take());
        Assert.Equal("V1, V R, V2, Flex Temp", rig.At(1.5).Take());   // ATC still talks

        var release = Assert.Single(rig.Released);
        Assert.Equal("short-wait", release.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(1.1), release.Waited);
        Assert.Equal(AtcRadioState.OtherTraffic, release.RadioState);
        Assert.Equal(SpeechLineKind.Reply, release.LineKind);
    }

    [Fact]
    public void Reply_ShortWaitZero_NeverWaitsForOtherTraffic()
    {
        var rig = new Rig { Policy = new AtcWaitPolicy(true, TimeSpan.Zero) };
        rig.AtcTalks(true);
        rig.At(0.1).Enqueue("Checked.", SpeechPriority.Normal, "crewCall");

        Assert.Equal("Checked.", rig.Take());
        Assert.Empty(rig.Released);
    }

    [Fact]
    public void OwnInitiativeLine_StillWaitsForOtherTraffic_UntilItHasFinished()
    {
        var rig = new Rig { Policy = RepliesOn };
        rig.AtcTalks(true);
        rig.At(0.4).Enqueue("Noticed a defect. I'll pop it in the tech log.", SpeechPriority.Low, "techlog");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(5).Take());
        rig.At(6).AtcTalks(false);
        Assert.Equal("Noticed a defect. I'll pop it in the tech log.", rig.At(6.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("released", release.Outcome);
        Assert.Equal(AtcRadioState.OtherTraffic, release.RadioState);
        Assert.Equal(SpeechLineKind.OwnInitiative, release.LineKind);
    }

    [Fact]
    public void Reply_AtcAnswersThePilotsOwnCall_WaitsUntilAtcHasFinished()
    {
        var rig = new Rig { Policy = RepliesOn };
        rig.Sim.Push(Ptt, 1);                 // the pilot calls ATC
        rig.At(2).Sim.Push(Ptt, 0);
        rig.At(4).AtcTalks(true);             // ATC answers 2 s later
        rig.At(4.5).Enqueue("Parking brake, set", SpeechPriority.Normal, "checklist");

        Assert.Null(rig.Take());
        rig.At(6).AtcTalks(false);
        Assert.Null(rig.At(6.2).Take());      // the settle of a call to us
        Assert.Equal("Parking brake, set", rig.At(6.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("released", release.Outcome);
        Assert.Equal(AtcRadioState.AtcToUs, release.RadioState);
    }

    [Fact]
    public void Reply_AtcAnswersACallTheFirstOfficerSent_WaitsThreeSecondsAtMost()
    {
        var rig = new Rig { Policy = RepliesOn };
        rig.Watch.NoteOwnTransmission();      // sayAs went out
        rig.At(1).AtcTalks(true);
        rig.At(2).Enqueue("Checked.", SpeechPriority.Normal, "crewCall");

        Assert.Null(rig.Take());
        Assert.Null(rig.At(4.9).Take());
        Assert.Equal("Checked.", rig.At(5).Take());   // ATC still talks

        var release = Assert.Single(rig.Released);
        Assert.Equal("max-wait", release.Outcome);
        Assert.Equal(AtcTransmittingRule.ReplyCap, release.Waited);
        Assert.Equal(AtcRadioState.AtcToUs, release.RadioState);
    }

    [Fact]
    public void Reply_TheTextArrivesInTheShortWait_SoItIsACallToUs()
    {
        var rig = new Rig { Policy = RepliesOn };
        rig.AtcTalks(true);
        rig.At(0.5).Enqueue("Transponder, set", SpeechPriority.Normal, "checklist");
        Assert.Null(rig.Take());
        rig.At(1.0).AtcText("Testair four two one, hold position.");

        Assert.Null(rig.At(1.6).Take());      // past the short wait, but ATC talks to us
        Assert.Null(rig.At(3.4).Take());
        Assert.Equal("Transponder, set", rig.At(3.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("max-wait", release.Outcome);
        Assert.Equal(AtcRadioState.AtcToUs, release.RadioState);
        Assert.True(release.AtcTextDuringWait);
    }

    [Fact]
    public void TheKnownLimit_ACallFromAtcWithNoTextYet_LooksLikeOtherTraffic()
    {
        // The flight of 2026-12-18: the text came 15.7 s after the audio started.
        var rig = new Rig { Policy = RepliesOn };
        rig.AtcTalks(true);
        rig.At(3).Enqueue("Checked.", SpeechPriority.Normal, "crewCall");

        Assert.Equal("Checked.", rig.Take());   // spoken over the call
        rig.At(15.7).AtcText("Testair four two one, new instructions: taxi to holding point runway one nine left.");
        Assert.Equal(AtcRadioState.AtcToUs, rig.Watch.JudgeTalk().State);   // known from here on
    }

    [Fact]
    public void RadioState_ATextOfAudioThatHasPlayed_DoesNotMarkTheNextTransmission()
    {
        var rig = new Rig();
        rig.AtcTalks(true);
        rig.At(3).AtcTalks(false);
        rig.At(3.1).AtcText("Testair four two one, turn left heading 330.");
        rig.At(5).AtcTalks(true);             // other traffic

        var talk = rig.At(5.5).Watch.JudgeTalk();
        Assert.True(talk.Hold);
        Assert.Equal(AtcRadioState.OtherTraffic, talk.State);
        Assert.Equal(TimeSpan.FromSeconds(0.5), talk.TransmissionAge);
    }

    [Fact]
    public void RadioState_ATextAheadOfItsAudio_MarksTheTransmissionThatStartsNext()
    {
        var rig = new Rig();
        rig.AtcText("Testair four two one, climb flight level 160.");
        Assert.Equal(AtcRadioState.AtcToUs, rig.At(0.3).Watch.JudgeTalk().State);   // rise-window
        rig.At(0.8).AtcTalks(true);
        Assert.Equal(AtcRadioState.AtcToUs, rig.At(2).Watch.JudgeTalk().State);
        rig.At(4).AtcTalks(false);
        rig.At(12).AtcTalks(true);            // later: other traffic
        Assert.Equal(AtcRadioState.OtherTraffic, rig.At(13).Watch.JudgeTalk().State);
    }

    [Fact]
    public void RadioState_ATransmissionLongAfterOurOwn_IsOtherTraffic()
    {
        var rig = new Rig();
        rig.Sim.Push(Ptt, 1);
        rig.At(2).Sim.Push(Ptt, 0);
        rig.At(2 + AtcTalkJudge.OwnExchangeWindow.TotalSeconds + 0.1).AtcTalks(true);

        Assert.Equal(AtcRadioState.OtherTraffic, rig.Watch.JudgeTalk().State);
    }

    [Fact]
    public void OptionOff_AReplyWaitsAsBefore_AndTheEventNamesKindAndState()
    {
        var rig = new Rig();   // the policy of before rc.21
        rig.AtcTalks(true);
        rig.At(3).Enqueue("Disregarded.", SpeechPriority.High, "fo.disregard");

        Assert.Null(rig.Take());
        rig.At(10).AtcTalks(false);
        Assert.Equal("Disregarded.", rig.At(10.5).Take());

        var release = Assert.Single(rig.Released);
        Assert.Equal("released", release.Outcome);
        Assert.Equal(SpeechLineKind.Reply, release.LineKind);
        Assert.Equal(AtcRadioState.OtherTraffic, release.RadioState);
    }

    [Fact]
    public void ARepliesThatWaited_IsSpokenBeforeALineThatWasQueuedLater()
    {
        // The arbiter put a line that waited at the back of its queue.
        var rig = new Rig { Policy = RepliesOn };
        rig.AtcTalks(true);
        rig.At(0.2).Enqueue("Flaps, one", SpeechPriority.Normal, "checklist");
        rig.At(0.3).Enqueue("Confirmed.", SpeechPriority.Normal, "checklist");
        Assert.Null(rig.Take());
        rig.At(1.0).Enqueue("Cabin is secure.", SpeechPriority.Normal, "sayintentions.readout");   // never waits

        // The line that never waits is not taken here: all three are in the queue at 1.5 s.
        rig.At(1.5);
        rig.Core.Enqueue(new SpeechRequest("Later line.", SpeechPriority.Normal, Tag: "sayintentions.readout"), rig.Now, default, out _);
        Assert.Equal("Flaps, one", rig.Take());
        Assert.Equal("Confirmed.", rig.Take());
    }

    [Fact]
    public void Policy_ComesFromTheSettings_AndStaysInRange()
    {
        Assert.Equal(AtcWaitPolicy.Off, AtcWaitPolicy.From(null));
        var defaults = AtcWaitPolicy.From(new ProsimCompanion.Core.Configuration.SayIntentionsOptions());
        Assert.False(defaults.RepliesSkipOtherTraffic);
        Assert.Equal(TimeSpan.FromSeconds(1.5), defaults.OtherTrafficShortWait);

        var options = new ProsimCompanion.Core.Configuration.SayIntentionsOptions { RepliesDoNotWaitForOtherTraffic = true, OtherTrafficShortWaitSeconds = 60 };
        Assert.Equal(new AtcWaitPolicy(true, AtcWaitPolicy.LongestShortWait), AtcWaitPolicy.From(options));
        options.OtherTrafficShortWaitSeconds = -2;
        Assert.Equal(TimeSpan.Zero, AtcWaitPolicy.From(options).OtherTrafficShortWait);
        options.OtherTrafficShortWaitSeconds = double.NaN;
        Assert.Equal(TimeSpan.Zero, AtcWaitPolicy.From(options).OtherTrafficShortWait);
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
