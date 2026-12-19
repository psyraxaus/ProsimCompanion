using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Issue #140: the request text with and without a stand. The templates are the
/// shipped atc-requests.json strings; the callsign is the 2026-10-10 flight's.</summary>
public sealed class AtcRequestTemplateTests
{
    private const string Callsign = "Testair-one-three-four-one";
    private const string PushIcao = "Ground, {callsign}, stand {gate}, request push and start";
    private const string PushFaa = "Ground, {callsign}, gate {gate}, request push and start";
    private const string TaxiIcao = "Ground, {callsign}, stand {gate}, request taxi";
    private const string StartIcao = "Ground, {callsign}, stand {gate}, request start up";
    private const string TakeoffIcao = "Tower, {callsign}, holding short runway {runway}, ready for departure";
    private const string ClearanceIcao = "Delivery, {callsign}, request clearance";

    [Theory]
    [InlineData(PushIcao, "Ground, Testair-one-three-four-one, request push and start")]
    [InlineData(TaxiIcao, "Ground, Testair-one-three-four-one, request taxi")]
    [InlineData(StartIcao, "Ground, Testair-one-three-four-one, request start up")]
    [InlineData(PushFaa, "Ground, Testair-one-three-four-one, request push and start")]
    public void NoStandAnywhere_DropsTheStandClauseWhole(string template, string expected)
    {
        var text = AtcRequestTemplate.Fill(template, new AtcRequestValues(Callsign, null, "04R", "EGCC", "EGCC"));

        Assert.Equal(expected, text);
        Assert.DoesNotContain("stand ,", text, StringComparison.Ordinal);
        Assert.DoesNotContain(", ,", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SayIntentionsStand_KeepsItsWords_AndSpellsTheNumber()
    {
        var text = AtcRequestTemplate.Fill(PushIcao, new AtcRequestValues(Callsign, "PIER 2 GATE STAND 208", null, null, null));

        // A facility-prefixed SI name keeps its words and spells the trailing number (EGLL 2026-10-31).
        Assert.Equal("Ground, Testair-one-three-four-one, stand PIER 2 GATE STAND two-zero-eight, request push and start", text);
    }

    // The stand is spelled digit by digit (owner 2026-10-29: "stand 311" was voiced "three
    // hundred and eleven" by SI's ATC and by the FO); a GSX "Dock 4" is not a compact designator.
    [Theory]
    [InlineData(PushIcao, "Gate 208", "Ground, Testair-one-three-four-one, stand two-zero-eight, request push and start")]
    [InlineData(PushIcao, "Stand 546R", "Ground, Testair-one-three-four-one, stand five-four-six-Romeo, request push and start")]
    [InlineData(PushIcao, "Stand 311", "Ground, Testair-one-three-four-one, stand three-one-one, request push and start")]
    [InlineData(PushFaa, "Gate 35", "Ground, Testair-one-three-four-one, gate three-five, request push and start")]
    [InlineData(PushFaa, "Dock 4", "Ground, Testair-one-three-four-one, gate Dock 4, request push and start")]
    public void GsxStandName_DropsItsOwnLabel_AndSpellsTheDigits(string template, string gsxStand, string expected)
        => Assert.Equal(expected, AtcRequestTemplate.Fill(template, new AtcRequestValues(Callsign, gsxStand, null, null, null)));

    [Fact]
    public void SpelledStand_IsSpokenWithSpaces_ByTheFoVoice()
        => Assert.Equal("Ground, Testair one three four one, stand three one one, request push and start",
            RadioSpeech.Spoken(AtcRequestTemplate.Fill(PushIcao, new AtcRequestValues(Callsign, "Stand 311", null, null, null))));

    [Fact]
    public void Runway_Filled_AndDroppedWhenUnknown()
    {
        Assert.Equal(
            "Tower, Testair-one-three-four-one, holding short runway 04R, ready for departure",
            AtcRequestTemplate.Fill(TakeoffIcao, new AtcRequestValues(Callsign, null, "04R", null, null)));
        Assert.Equal(
            "Tower, Testair-one-three-four-one, ready for departure",
            AtcRequestTemplate.Fill(TakeoffIcao, new AtcRequestValues(Callsign, null, "  ", null, null)));
    }

    [Fact]
    public void Callsign_Missing_DropsOnlyItsClause()
        => Assert.Equal("Delivery, request clearance", AtcRequestTemplate.Fill(ClearanceIcao, new AtcRequestValues(null, null, null, null, null)));

    [Fact]
    public void UnknownToken_IsLeftForTheUserToSee()
        => Assert.Equal("Ground, X, via {taxiway}", AtcRequestTemplate.Fill("Ground, {callsign}, via {taxiway}", new AtcRequestValues("X", null, null, null, null)));

    [Fact]
    public void LegacyTowerLine_StillFills()
        => Assert.Equal("Contact tower, Testair-one-three-four-one", AtcRequestTemplate.Fill("Contact tower, {callsign}", new AtcRequestValues(Callsign, null, null, null, null)));
}
