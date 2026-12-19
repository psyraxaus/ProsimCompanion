using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Web.Settings;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// The Language Model page and the Radio &amp; ATC pages (rc.20, B5): the model is a list of
/// what the server has, read with the settings on the page; each feature that uses the model
/// has its switch on the Language Model page and on no other page.
/// </summary>
public sealed class LanguageModelPageTests
{
    // ---- the name rule ----

    [Theory]
    [InlineData("qwen4:35b", "qwen4:35b")]
    [InlineData("QWEN4:35B", "qwen4:35b")]          // case is ignored
    [InlineData(" qwen4:35b ", "qwen4:35b")]
    [InlineData("llama3", "llama3:latest")]         // no tag = the server's :latest
    [InlineData("qwen4", null)]                     // another tag is another model
    [InlineData("gpt-4o-mini", null)]
    [InlineData("", null)]
    public void Match_GivesTheServersOwnName(string configured, string? expected)
        => Assert.Equal(expected, LlmModelNames.Match(configured, ["qwen4:35b", "llama3:latest"]));

    // ---- the lines of the list ----

    [Fact]
    public void Lines_NoModelSet_StartWithPickAModel_AndEndWithTypeAName()
    {
        var lines = LlmModelPicker.Lines("", ["zeta", "Alpha", "mid"], "Pick", "{0} (not on the server)", "Type…");

        Assert.Equal(["", "Alpha", "mid", "zeta", LlmModelPicker.TypeAName], lines.Select(l => l.Value));
        Assert.Equal("Pick", lines[0].Label);
        Assert.Equal("Type…", lines[^1].Label);
        Assert.Equal("", LlmModelPicker.Picked("", ["zeta"]));
        // The value goes through an HTML attribute and back: printable ASCII only.
        Assert.All(LlmModelPicker.TypeAName, c => Assert.InRange(c, '!', '~'));
    }

    [Fact]
    public void Lines_AServedModel_HasNoPickLine_AndShowsTheServersSpelling()
    {
        IReadOnlyList<string> served = ["qwen4:35b", "llama3:latest"];
        var lines = LlmModelPicker.Lines("llama3", served, "Pick", "{0} (not on the server)", "Type…");

        Assert.Equal(["llama3:latest", "qwen4:35b", LlmModelPicker.TypeAName], lines.Select(l => l.Value));
        Assert.Equal("llama3:latest", LlmModelPicker.Picked("llama3", served));
        Assert.False(LlmModelPicker.IsMissing("llama3", served));
    }

    /// <summary>The owner's case (2026-12-18): the settings name a model the server does not
    /// have. The name is not lost and not silently changed: it has its own marked line.</summary>
    [Fact]
    public void Lines_AModelTheServerDoesNotHave_KeepsItsOwnMarkedLine()
    {
        IReadOnlyList<string> served = ["qwen4:35b"];
        var lines = LlmModelPicker.Lines("qwen3.6:27b", served, "Pick", "{0} (not on the server)", "Type…");

        Assert.Equal(("qwen3.6:27b", "qwen3.6:27b (not on the server)"), lines[0]);
        Assert.Equal("qwen3.6:27b", LlmModelPicker.Picked("qwen3.6:27b", served));
        Assert.True(LlmModelPicker.IsMissing("qwen3.6:27b", served));
        // No list (server off) is "not known", not "missing": no warning then.
        Assert.False(LlmModelPicker.IsMissing("qwen3.6:27b", []));
        Assert.False(LlmModelPicker.IsMissing("", served));
    }

    // ---- the read ----

    private static (LlmModelListService Service, List<HttpRequestMessage> Asked) Reader(BriefingOptions saved, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var asked = new List<HttpRequestMessage>();
        var client = new OpenAiChatClient(
            SpeechTestSupport.BriefingMonitor(saved),
            new HttpClient(new Stub(request =>
            {
                asked.Add(request);
                return respond(request);
            })));
        return (new LlmModelListService(client, NullLogger<LlmModelListService>.Instance), asked);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>The pilot types a new address and reads the list before the save: the read
    /// goes to the address on the page, not to the saved one.</summary>
    [Fact]
    public async Task List_UsesTheSettingsOfThePage_NotTheSavedOnes()
    {
        var saved = new BriefingOptions { LlmEnabled = true, LlmBaseUrl = "http://saved.test/v1" };
        var (service, asked) = Reader(saved, _ => Json("""{"data":[{"id":"qwen4:35b"},{"id":"llama3:latest"}]}"""));
        var page = new BriefingOptions { LlmEnabled = true, LlmBaseUrl = "http://page.test/v1/", LlmApiKey = "test-token" };

        var listing = await service.ListAsync(page, CancellationToken.None);

        Assert.Null(listing.Error);
        Assert.Equal(["qwen4:35b", "llama3:latest"], listing.Models);
        var request = Assert.Single(asked);
        Assert.Equal("http://page.test/v1/models", request.RequestUri?.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task List_Ollama_AsksTheTagsAddress_AndSendsNoHeaderWithoutAnApiKey()
    {
        var (service, asked) = Reader(new BriefingOptions(), _ => Json("""{"models":[{"name":"qwen4:35b"}]}"""));
        var page = new BriefingOptions { LlmEnabled = true, LlmApi = LlmApiKind.Ollama, LlmBaseUrl = "http://page.test:11434" };

        var listing = await service.ListAsync(page, CancellationToken.None);

        Assert.Equal(["qwen4:35b"], listing.Models);
        Assert.Equal("http://page.test:11434/api/tags", Assert.Single(asked).RequestUri?.ToString());
        Assert.Null(asked[0].Headers.Authorization);
    }

    [Theory]
    [InlineData("http://page.test/v1")]   // the server answers 404: it has no list address
    [InlineData("not an address")]
    [InlineData("")]
    public async Task List_NoList_GivesTheReason_AndDoesNotThrow(string baseUrl)
    {
        var (service, _) = Reader(new BriefingOptions(), _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var listing = await service.ListAsync(new BriefingOptions { LlmEnabled = true, LlmBaseUrl = baseUrl }, CancellationToken.None);

        Assert.Empty(listing.Models);
        Assert.False(string.IsNullOrWhiteSpace(listing.Error));
    }

    [Fact]
    public async Task List_AServerThatIsOff_GivesTheReason()
    {
        var (service, _) = Reader(new BriefingOptions(), _ => throw new HttpRequestException("No connection could be made"));

        var listing = await service.ListAsync(new BriefingOptions { LlmBaseUrl = "http://page.test/v1" }, CancellationToken.None);

        Assert.Empty(listing.Models);
        Assert.Equal("No connection could be made", listing.Error);
    }

    /// <summary>The read is not a health result: the saved-settings read of the start-up
    /// check and the page's read are the same call, and neither writes the health store.</summary>
    [Fact]
    public async Task TheStartUpCheck_StillReadsWithTheSavedSettings()
    {
        var saved = new BriefingOptions { LlmEnabled = true, LlmBaseUrl = "http://saved.test/v1" };
        var asked = new List<string?>();
        var client = new OpenAiChatClient(SpeechTestSupport.BriefingMonitor(saved),
            new HttpClient(new Stub(request =>
            {
                asked.Add(request.RequestUri?.ToString());
                return Json("""{"data":[{"id":"qwen4:35b"}]}""");
            })));

        Assert.Equal(["qwen4:35b"], await client.ListModelsAsync());
        Assert.Equal(["http://saved.test/v1/models"], asked);
    }

    // ---- the page ----

    private static string Page(string name)
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web", "Pages", name));

    /// <summary>The text of one <c>@if (Shows("x")) { … }</c> block of the speech page.</summary>
    private static string Block(string page, string block)
    {
        var start = page.IndexOf($"@if (Shows(\"{block}\"))", StringComparison.Ordinal);
        Assert.True(start >= 0, block);
        var next = page.IndexOf("@if (Shows(\"", start + 10, StringComparison.Ordinal);
        return next < 0 ? page[start..] : page[start..next];
    }

    /// <summary>Owner decision (2026-12-19): a switch of a feature that uses the model is on
    /// the Language Model page and on no other page; the feature's own page has a line with
    /// a link.</summary>
    [Theory]
    [InlineData("Draft=\"_speech\" For=\"o => o.IntentTier\"", "listening")]
    [InlineData("Draft=\"_briefing\" For=\"o => o.VerifyNumbers\"", "briefing")]
    [InlineData("Draft=\"_debrief\" For=\"o => o.UseLlm\"", "company")]
    public void ASwitchOfAFeatureThatUsesTheModel_IsOnTheLanguageModelPageOnly(string field, string ownPage)
    {
        var page = Page("SpeechSettings.razor");

        Assert.Equal(1, page.Split(field).Length - 1);
        Assert.Contains(field, Block(page, "llm"), StringComparison.Ordinal);
        Assert.Contains("<a href=\"@LlmHref\">", Block(page, ownPage), StringComparison.Ordinal);
    }

    [Fact]
    public void TheModel_IsAListWithTheTypedFieldAsTheOtherWay()
    {
        var llm = Block(Page("SpeechSettings.razor"), "llm");

        Assert.Contains("@if (ModelListShown)", llm, StringComparison.Ordinal);
        Assert.Contains("ValueChanged=\"PickModel\" Options=\"ModelLines()\"", llm, StringComparison.Ordinal);
        Assert.Contains("<OptionField Draft=\"_briefing\" For=\"o => o.LlmModel\" />", llm, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"ReadModelListAsync\"", llm, StringComparison.Ordinal);
        // A new address or API shape makes the list old.
        Assert.Contains("For=\"o => o.LlmBaseUrl\" Changed=\"ForgetModelList\"", llm, StringComparison.Ordinal);
        Assert.Contains("For=\"o => o.LlmApi\" Changed=\"ForgetModelList\"", llm, StringComparison.Ordinal);
    }

    [Fact]
    public void RadioAndAtc_EachSettingHasOnePlace()
    {
        var speech = Page("SpeechSettings.razor");
        var setup = Page("SetupSettings.razor");

        // "Wait for ATC" is in the card "First Officer works the radios" (owner, 2026-12-19).
        Assert.Equal(1, speech.Split("o.WaitForAtcBeforeSpeaking").Length - 1);
        Assert.Contains("o.WaitForAtcBeforeSpeaking", Block(speech, "foRadios"), StringComparison.Ordinal);
        Assert.Contains("o.FoSpeaksTransmission", Block(speech, "sayIntentions"), StringComparison.Ordinal);
        Assert.Contains("o.CommsHandover.Enabled", Block(speech, "handover"), StringComparison.Ordinal);
        Assert.DoesNotContain("CommsHandover", Block(speech, "sayIntentions"), StringComparison.Ordinal);
        // The SayIntentions weather card is on the Weather page, with the weather sources.
        Assert.DoesNotContain("o.WeatherEnabled", speech, StringComparison.Ordinal);
        Assert.DoesNotContain("o.WeatherCacheMinutes", speech, StringComparison.Ordinal);
        Assert.Contains("Draft=\"_sayIntentions\" For=\"o => o.WeatherEnabled\"", setup, StringComparison.Ordinal);
        Assert.Contains("Draft=\"_sayIntentions\" For=\"o => o.WeatherCacheMinutes\"", setup, StringComparison.Ordinal);
        Assert.Contains("Draft=\"_sayIntentions\" For=\"o => o.WeatherRefreshDebounceSeconds\"", setup, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
