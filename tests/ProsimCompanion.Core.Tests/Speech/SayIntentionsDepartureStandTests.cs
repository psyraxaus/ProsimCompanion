using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The stand the ATC request names when SayIntentions has none (2026-12-10, EGLL 545L
/// on rc.13): GSX's own stand name first, the pushback advisor's only when GSX has none. The
/// advisor had answered "Gate 545W" (the scenery's nearest parking) while GSX showed 545L.</summary>
public sealed class SayIntentionsDepartureStandTests
{
    private const string Callsign = "Finnair-one-three-three-eight";
    private const string PushIcao = "Ground, {callsign}, stand {gate}, request push and start";

    [Fact]
    public void GsxContext_WinsOverTheAdvisorsStand()
    {
        var stand = SayIntentionsService.DepartureStandName("Terminal 5B (531-548)|Stand 545L", "Gate 545W");

        Assert.Equal(("Stand 545L", SayIntentionsService.StandFromGateContext), stand);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoGsxContext_FallsBackToTheAdvisorsStand(string? context)
    {
        var stand = SayIntentionsService.DepartureStandName(context, "Gate 545W");

        Assert.Equal(("Gate 545W", SayIntentionsService.StandFromPushbackAdvisor), stand);
    }

    [Fact]
    public void GsxContext_WithSpacesAroundTheBar_IsTrimmed()
        => Assert.Equal(
            ("Stand 546R", SayIntentionsService.StandFromGateContext),
            SayIntentionsService.DepartureStandName("Terminal 5B (531-548) | Stand 546R", null));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", "  ")]
    public void NeitherSource_GivesNoStand(string? context, string? advisor)
        => Assert.Null(SayIntentionsService.DepartureStandName(context, advisor));

    [Fact]
    public void GsxContext_WithoutABar_IsTheStandName()
        => Assert.Equal(
            ("Stand 546R", SayIntentionsService.StandFromGateContext),
            SayIntentionsService.DepartureStandName("Stand 546R", "Gate 545W"));

    [Fact]
    public void PushAndStartRequest_NamesTheStandGsxShows()
    {
        var stand = SayIntentionsService.DepartureStandName("Terminal 5B (531-548)|Stand 545L", "Gate 545W");

        var text = AtcRequestTemplate.Fill(PushIcao, new AtcRequestValues(Callsign, stand?.Name, null, null, null));

        Assert.Equal("Ground, Finnair-one-three-three-eight, stand five-four-five-Lima, request push and start", text);
    }
}
