using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Day;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Speech;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Diagnostics;

/// <summary>Diagnostics telemetry, round 2 (2026-12-19): the SayIntentions radio L:var edges,
/// the sub-view readings of a view press, the fields of an expired speech line, the aimed
/// input of a sweep step, the LLM model check and the duty-day flag. Logging only.</summary>
public sealed class DiagnosticsTelemetryRound2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-diag2-" + Guid.NewGuid().ToString("N"));

    public DiagnosticsTelemetryRound2Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private JsonlEventLog Log() => new(_dir, NullLogger<JsonlEventLog>.Instance);

    private static async Task<List<JsonElement>> PayloadsAsync(JsonlEventLog log, string type)
    {
        var path = log.Path;
        await log.DisposeAsync();
        return [.. File.ReadAllLines(path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload").Clone())];
    }

    // ---- SayIntentions radio L:vars ----

    [Fact]
    public void RadioLvarWatch_RecordsEachSideChange_AndNotARepeat()
    {
        var watch = new SiRadioLvarWatch();

        Assert.False(watch.Step("L:SIAI_COM1_RECEIVING", 0, stale: false)); // first sample, clear: not an edge
        Assert.True(watch.Step("L:SIAI_COM1_RECEIVING", 1, stale: false));  // ATC starts
        Assert.False(watch.Step("L:SIAI_COM1_RECEIVING", 1, stale: false)); // same side
        Assert.True(watch.Step("L:SIAI_COM1_RECEIVING", 0, stale: false));  // ATC stops
        Assert.True(watch.Step("L:SIAI_COM1_RECEIVING", 0, stale: true));   // MSFS dropped
        Assert.True(watch.Step("L:SIAI_RADIO_PTT", 1, stale: false));       // the other L:var has its own side
    }

    [Fact]
    public void RadioLvarWatch_WarnsOnceForEachUnreadableEpisode()
    {
        var watch = new SiRadioLvarWatch();

        Assert.False(watch.UnreadableStep(false));
        Assert.True(watch.UnreadableStep(true));
        Assert.False(watch.UnreadableStep(true));  // same episode
        Assert.False(watch.UnreadableStep(false)); // readable again
        Assert.True(watch.UnreadableStep(true));   // a new episode
    }

    [Fact]
    public async Task RadioGate_SaysWhatItReadAtTheStart()
    {
        var sim = new TableSimVars();
        var atcText = DateTimeOffset.UtcNow.AddSeconds(-3);
        using var gate = new RadioClearGate(sim, NullLogger.Instance, () => atcText);
        Assert.True(gate.IsUnreadable); // nothing delivered yet

        sim.Push("L:SIAI_COM1_RECEIVING", 1);
        sim.Push("L:SIAI_RADIO_PTT", 0);
        Assert.False(gate.IsUnreadable);

        var wait = gate.WaitForClearAsync();
        await Task.Delay(250);
        sim.Push("L:SIAI_COM1_RECEIVING", 0);
        var result = await wait;

        Assert.True(result.ReceivingAtStart);
        Assert.False(result.Unreadable);
        Assert.True(result.WaitedForEdge);
        Assert.False(result.TimedOut);
        Assert.InRange(result.MsSinceAtcText ?? -1, 2500, 20000);
    }

    [Fact]
    public async Task RadioGate_WithNoReading_SaysUnreadable_AndDidNotWaitForAnEdge()
    {
        var sim = new TableSimVars();
        using var gate = new RadioClearGate(sim, NullLogger.Instance);

        var result = await gate.WaitForClearAsync();

        Assert.True(result.Unreadable);
        Assert.False(result.ReceivingAtStart);
        Assert.False(result.WaitedForEdge);
        Assert.Null(result.MsSinceAtcText);
    }

    // ---- view presses ----

    [Theory]
    [InlineData("CAMERA SUBSTATE", 2, 3)]
    [InlineData("CAMERA VIEW TYPE AND INDEX:0", 1, 3)]
    [InlineData("CAMERA VIEW TYPE AND INDEX:1", 1, 4)]
    public async Task ViewPress_BetweenTwoCockpitViews_IsAChange(string simVar, double before, double after)
    {
        var log = Log();
        var sim = new TableSimVars();
        var session = new SimSessionStore();
        session.Publish(SimSessionSnapshot.Empty with { CameraState = 2 });
        using var probe = new ViewPressProbe(
            session, log, NullLogger<ViewPressProbe>.Instance,
            _ =>
            {
                sim.Push(simVar, after);
                return Task.CompletedTask;
            },
            sim);
        sim.Push(simVar, before);

        await probe.ObserveAsync("Pilot_Left", probe.Capture(), "Success");

        var payload = Assert.Single(await PayloadsAsync(log, "view.pressed"));
        Assert.Equal(2, payload.GetProperty("before").GetInt32());
        Assert.Equal(2, payload.GetProperty("after").GetInt32());
        Assert.True(payload.GetProperty("changed").GetBoolean());
        Assert.False(payload.GetProperty("lookChanged").GetBoolean());
    }

    [Fact]
    public async Task ViewPress_ThatOnlyTurnsTheCamera_IsALookChange_NotAViewChange()
    {
        var log = Log();
        var sim = new TableSimVars();
        var session = new SimSessionStore();
        session.Publish(SimSessionSnapshot.Empty with { CameraState = 2 });
        using var probe = new ViewPressProbe(
            session, log, NullLogger<ViewPressProbe>.Instance,
            _ =>
            {
                sim.Push("CAMERA GAMEPLAY PITCH YAW:1", 0.9);
                return Task.CompletedTask;
            },
            sim);
        sim.Push("CAMERA SUBSTATE", 2);
        sim.Push("CAMERA GAMEPLAY PITCH YAW:1", 0.0);

        await probe.ObserveAsync("Pilot_Left", probe.Capture(), "Success");

        var payload = Assert.Single(await PayloadsAsync(log, "view.pressed"));
        Assert.False(payload.GetProperty("changed").GetBoolean());
        Assert.True(payload.GetProperty("lookChanged").GetBoolean());
        Assert.Equal(2, payload.GetProperty("subStateBefore").GetInt32());
        Assert.Equal(0.9, payload.GetProperty("yawAfter").GetDouble(), 3);
    }

    [Fact]
    public async Task ViewPress_WithoutSubViewReadings_KeepsTheOldAnswer()
    {
        var log = Log();
        var session = new SimSessionStore();
        session.Publish(SimSessionSnapshot.Empty with { CameraState = 2 });
        using var probe = new ViewPressProbe(session, log, NullLogger<ViewPressProbe>.Instance, _ => Task.CompletedTask);

        await probe.ObserveAsync("Cockpit", probe.Capture(), "Success");

        var payload = Assert.Single(await PayloadsAsync(log, "view.pressed"));
        Assert.False(payload.GetProperty("changed").GetBoolean());
        Assert.False(payload.TryGetProperty("subStateBefore", out _)); // no value from MSFS: the field is left out
    }

    // ---- speech queue ----

    private sealed class DeferRule : ISpeechSuppressionRule
    {
        public string Name => "dialogue-hold";

        public SpeechSuppressionVerdict Evaluate(SpeechRequest request, SpeechContext context) => SpeechSuppressionVerdict.Defer;
    }

    [Fact]
    public void ExpiredWhileDeferred_NamesTheRule_AndNeverStarted()
    {
        var now = new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero);
        var core = new SpeechArbiterCore([new DeferRule()]);
        var item = core.Enqueue(new SpeechRequest("Any update on arrival time?", SpeechPriority.Normal, TimeSpan.FromSeconds(20)), now, default, out _);

        var deferred = core.TakeNext(SpeechContext.Unknown, now);
        Assert.Equal("dialogue-hold", Assert.Single(deferred.Disposals).Reason); // speech.deferred carries the rule
        var expired = core.TakeNext(SpeechContext.Unknown, now.AddSeconds(30));

        Assert.Equal(SpeechEventKind.Expired, Assert.Single(expired.Disposals).Kind);
        Assert.Equal(0, item.Starts);
        Assert.Equal("rule:dialogue-hold", SpeechArbiterService.HeldBy(item, "briefing.arrival"));
    }

    [Fact]
    public void ExpiredBehindAnotherLine_NamesThatLine_AndATakenItemStarted()
    {
        var now = new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero);
        var core = new SpeechArbiterCore([]);
        var first = core.Enqueue(new SpeechRequest("Arrival briefing", SpeechPriority.Normal), now, default, out _);
        var waiting = core.Enqueue(new SpeechRequest("Flight deck, cabin.", SpeechPriority.Normal, TimeSpan.FromSeconds(20)), now, default, out _);

        Assert.Same(first, core.TakeNext(SpeechContext.Unknown, now).Next);

        Assert.Equal(1, first.Starts);
        Assert.Equal(0, waiting.Starts);
        Assert.Equal("speech:briefing.arrival", SpeechArbiterService.HeldBy(waiting, "briefing.arrival"));
        Assert.Null(SpeechArbiterService.HeldBy(waiting, null));
    }

    // ---- control sweep ----

    [Theory]
    [InlineData("system.analog.A_FC_FO_PITCH", 1, -1)]   // raw 1024 read input -1 on both flights
    [InlineData("system.analog.A_FC_FO_PITCH", -1, 1)]
    [InlineData("system.analog.A_FC_CAPT_PITCH", 1, -1)]
    [InlineData("system.analog.A_FC_FO_PITCH", 0, 0)]
    [InlineData("system.analog.A_FC_FO_ROLL", 1, 1)]
    [InlineData("system.analog.A_FC_FO_ROLL", -1, -1)]
    [InlineData("system.analog.A_FC_FO_RUDDER", 1, 1)]
    public void SweepStep_TargetInput_HasTheSignOfTheInput(string written, double target, double expected)
        => Assert.Equal(expected, ControlSweepService.TargetInput(written, target));

    // ---- LLM model check ----

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void ModelList_IsReadInBothApiShapes()
    {
        Assert.Equal(["qwen4:35b", "other"], OpenAiChatClient.ParseModelList(LlmApiKind.OpenAi, """{"object":"list","data":[{"id":"qwen4:35b"},{"id":"other"}]}"""));
        Assert.Equal(["qwen4:35b"], OpenAiChatClient.ParseModelList(LlmApiKind.Ollama, """{"models":[{"name":"qwen4:35b","size":1}]}"""));
        Assert.Empty(OpenAiChatClient.ParseModelList(LlmApiKind.OpenAi, "not json"));
        Assert.Equal("http://llm.test/v1/models", OpenAiChatClient.ModelListUrl(new BriefingOptions { LlmBaseUrl = "http://llm.test/v1/" }));
        Assert.Equal("http://llm.test/api/tags", OpenAiChatClient.ModelListUrl(new BriefingOptions { LlmBaseUrl = "http://llm.test", LlmApi = LlmApiKind.Ollama }));
    }

    [Theory]
    [InlineData("qwen4:35b", true)]
    [InlineData("QWEN4:35B", true)]
    [InlineData("llama", true)]         // matches the server's llama:latest
    [InlineData("qwen3.6:27b", false)]  // the owner's setting on 2026-12-18
    public void ModelIsServed_ByName(string configured, bool expected)
        => Assert.Equal(expected, OpenAiChatClient.IsModelServed(configured, ["qwen4:35b", "llama:latest"]));

    [Fact]
    public async Task ModelCheck_RecordsTheConfiguredNameAndTheServedList()
    {
        var log = Log();
        string? asked = null;
        var options = new BriefingOptions { LlmEnabled = true, LlmBaseUrl = "http://llm.test/v1", LlmModel = "qwen3.6:27b" };
        var client = new OpenAiChatClient(
            SpeechTestSupport.BriefingMonitor(options),
            new HttpClient(new StubHandler(request =>
            {
                asked = request.RequestUri?.ToString();
                return Json("""{"data":[{"id":"qwen4:35b"}]}""");
            })),
            new LlmHealthStore());
        using var service = new LlmHealthProbeService(client, new LlmHealthStore(), NullLogger<LlmHealthProbeService>.Instance, log);

        var check = await service.CheckModelAsync("startup", CancellationToken.None);

        Assert.Equal("http://llm.test/v1/models", asked);
        Assert.False(check.IsServed);
        Assert.Same(check, service.LastModelCheck);
        var payload = Assert.Single(await PayloadsAsync(log, "llm.model-check"));
        Assert.Equal("startup", payload.GetProperty("trigger").GetString());
        Assert.Equal("qwen3.6:27b", payload.GetProperty("configured").GetString());
        Assert.Equal("qwen4:35b", payload.GetProperty("served")[0].GetString());
        Assert.False(payload.GetProperty("isServed").GetBoolean());
    }

    [Fact]
    public async Task ModelCheck_WithNoList_IsNotKnown_NotWrong()
    {
        var log = Log();
        var options = new BriefingOptions { LlmEnabled = true, LlmBaseUrl = "http://llm.test/v1", LlmModel = "m" };
        var client = new OpenAiChatClient(
            SpeechTestSupport.BriefingMonitor(options),
            new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))),
            new LlmHealthStore());
        using var service = new LlmHealthProbeService(client, new LlmHealthStore(), NullLogger<LlmHealthProbeService>.Instance, log);

        var check = await service.CheckModelAsync("recovery", CancellationToken.None);

        Assert.Null(check.IsServed);
        Assert.NotNull(check.Error);
        var payload = Assert.Single(await PayloadsAsync(log, "llm.model-check"));
        Assert.False(payload.TryGetProperty("isServed", out _));
    }

    // ---- duty day ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfpLoaded_SaysIfADutyDayIsOpen(bool open)
    {
        var log = Log();
        var day = new DayStatusStore();
        if (open)
        {
            day.Update(new DaySnapshot(new DayView(true, "OnLeg", 0, 1, 0, "EFHK", "ESSA", 0, 0, null), [], null));
        }

        using var recorder = new OfpEventRecorder(new OfpStore(), log, NullLogger<OfpEventRecorder>.Instance, day);
        recorder.Record(new OfpData { RequestId = "197222255", OriginIcao = "EFHK", DestinationIcao = "ESSA" });

        var payload = Assert.Single(await PayloadsAsync(log, "ofp.loaded"));
        // With no day at all the store has no view, and the field is left out (not "false").
        Assert.Equal(open, payload.TryGetProperty("dutyDayOpen", out var value) && value.GetBoolean());
    }
}
