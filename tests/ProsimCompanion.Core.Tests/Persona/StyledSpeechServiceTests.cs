using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.Persona;
using Xunit;

namespace ProsimCompanion.Core.Tests.Persona;

/// <summary>
/// The styled-line cache never answers with another text's line (2026-12-10, EGLL→EFHK on
/// rc.13: the second ISA note, "ISA minus 13 today…", was answered from the cache with the first
/// one's styled line and the FO said "minus 10" — FlowMonitor styles every ISA note under the
/// one name "isaDeviation").
/// </summary>
public sealed class StyledSpeechServiceTests
{
    private const string Minus10 = "ISA minus 10 today — colder than standard.";
    private const string Minus13 = "ISA minus 13 today — colder than standard.";

    private readonly Queue<string> _replies = new();
    private readonly StreamHandler _handler;
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly StyledSpeechService _styled;

    public StyledSpeechServiceTests()
    {
        _handler = new StreamHandler(() => LlmWire.Whole(JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = _replies.Dequeue() } } },
        })));

        var briefing = SpeechTestSupport.BriefingMonitor(new BriefingOptions
        {
            LlmEnabled = true,
            LlmModel = "test-model",
            LlmBaseUrl = "http://llm.invalid/api", // never resolved — the handler answers
        });
        var personaOptions = new PersonaOptions { Enabled = true };
        var monitor = new Mock<IOptionsMonitor<PersonaOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(personaOptions);
        _styled = new StyledSpeechService(
            SpeechTestSupport.Persona(personaOptions), monitor.Object, briefing, _eventLog,
            NullLogger<StyledSpeechService>.Instance,
            new OpenAiChatClient(briefing, new HttpClient(_handler)));
    }

    [Fact]
    public async Task SameName_OtherText_IsNotAnsweredFromTheCache()
    {
        _replies.Enqueue("Temperature is ISA minus 10 today, colder than standard.");
        _replies.Enqueue("Temperature is ISA minus 13 today, colder than standard.");

        var first = await _styled.StyleAsync(Minus10, PersonaStyleCategory.Advisory, "isaDeviation");
        var second = await _styled.StyleAsync(Minus13, PersonaStyleCategory.Advisory, "isaDeviation");

        Assert.Equal("Temperature is ISA minus 10 today, colder than standard.", first);
        Assert.Equal("Temperature is ISA minus 13 today, colder than standard.", second);
        Assert.Equal(2, _handler.RequestBodies.Count);
    }

    [Fact]
    public async Task SameName_SameText_IsAnsweredFromTheCache()
    {
        _replies.Enqueue("Temperature is ISA minus 10 today, colder than standard.");

        var first = await _styled.StyleAsync(Minus10, PersonaStyleCategory.Advisory, "isaDeviation");
        var second = await _styled.StyleAsync(Minus10, PersonaStyleCategory.Advisory, "isaDeviation");

        Assert.Equal(first, second);
        Assert.Single(_handler.RequestBodies);
    }

    [Fact]
    public async Task CacheHit_WhoseNumbersDoNotVerify_IsAMiss_AndIsStyledAfresh()
    {
        // A cached line that carries a figure the text does not have: never spoken.
        _styled.Remember(PersonaStyleCategory.Advisory, "fuelCheck", "Fuel on board 5400 kilos.", "We have 5900 kilos on board.");
        _replies.Enqueue("We have 5400 kilos on board.");

        var styled = await _styled.StyleAsync("Fuel on board 5400 kilos.", PersonaStyleCategory.Advisory, "fuelCheck");

        Assert.Equal("We have 5400 kilos on board.", styled);
        Assert.Single(_handler.RequestBodies);
    }

    [Fact]
    public async Task CacheHit_WhoseNumbersDoNotVerify_AndNoUsableRestyle_SpeaksTheDeterministicText()
    {
        _styled.Remember(PersonaStyleCategory.Advisory, "fuelCheck", "Fuel on board 5400 kilos.", "We have 5900 kilos on board.");
        _replies.Enqueue("We have 5900 kilos on board.");
        _replies.Enqueue("We have 5900 kilos on board."); // the strict re-ask fails too

        var styled = await _styled.StyleAsync("Fuel on board 5400 kilos.", PersonaStyleCategory.Advisory, "fuelCheck");

        Assert.Equal("Fuel on board 5400 kilos.", styled);
    }

    // ---- Every number, any length (the fresh-rewording path; commit B closed only the cache) ----

    [Fact]
    public async Task AFreshRewording_ThatChangesATwoDigitNumber_IsNotSpoken()
    {
        _replies.Enqueue("It is ISA minus 10 today, colder than standard.");
        _replies.Enqueue("It is ISA minus 10 today, colder than standard."); // the strict re-ask too

        var styled = await _styled.StyleAsync(Minus13, PersonaStyleCategory.Advisory, "isaDeviation");

        Assert.Equal(Minus13, styled);
        Assert.Equal(2, _handler.RequestBodies.Count);
    }

    [Fact]
    public async Task AFreshRewording_ThatWritesTheNumberAsWords_GetsTheReAsk_AndTheDigitsLineIsSpoken()
    {
        _replies.Enqueue("It is ISA minus thirteen today, colder than standard.");
        _replies.Enqueue("It is ISA minus 13 today, colder than standard.");

        var styled = await _styled.StyleAsync(Minus13, PersonaStyleCategory.Advisory, "isaDeviation");

        Assert.Equal("It is ISA minus 13 today, colder than standard.", styled);
        Assert.Contains("Use ALL of these numbers", _handler.RequestBodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheInstruction_AsksForDigits()
    {
        _replies.Enqueue("It is ISA minus 13 today, colder than standard.");

        await _styled.StyleAsync(Minus13, PersonaStyleCategory.Advisory, "isaDeviation");

        Assert.Contains("Write every number as digits exactly as given.", _handler.RequestBodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACachedLine_WithAChangedTwoDigitNumber_IsAMiss()
    {
        _styled.Remember(PersonaStyleCategory.Advisory, "isaDeviation", Minus13, "It is ISA minus 10 today.");
        _replies.Enqueue("It is ISA minus 13 today.");

        var styled = await _styled.StyleAsync(Minus13, PersonaStyleCategory.Advisory, "isaDeviation");

        Assert.Equal("It is ISA minus 13 today.", styled);
    }
}
