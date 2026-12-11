using ProsimCompanion.Gsx.Gate;
using ProsimCompanion.Gsx.Mirror;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

public sealed class GsxGateResolverTests
{
    [Theory]
    [InlineData("Gate B12", "GATEB12")]
    [InlineData("b-12", "B12")]
    [InlineData("  117L ", "117L")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalize_StripsNonAlphanumericsAndUppercases(string? input, string expected)
        => Assert.Equal(expected, GsxGateResolver.Normalize(input));

    [Fact]
    public void PickUniqueCandidate_ExactUiNameMatch_Wins()
    {
        var candidates = new[]
        {
            new GsxGateRef("B12", "Gate B12", 12, "BGL_B12"),
            new GsxGateRef("B12A", "Gate B12A", 12, "BGL_B12A"),
        };

        var picked = GsxGateResolver.PickUniqueCandidate(candidates, "B12");

        Assert.Equal("BGL_B12", picked?.ResendToken);
    }

    [Fact]
    public void PickUniqueCandidate_UniqueSuffixMatch_Wins()
    {
        var candidates = new[]
        {
            new GsxGateRef(null, "Terminal 1 Gate 34A", 34, "T1_34A"),
            new GsxGateRef(null, "Terminal 1 Gate 35", 35, "T1_35"),
        };

        var picked = GsxGateResolver.PickUniqueCandidate(candidates, "34A");

        Assert.Equal("T1_34A", picked?.ResendToken);
    }

    [Fact]
    public void PickUniqueCandidate_AmbiguousSuffix_ReturnsNull()
    {
        var candidates = new[]
        {
            new GsxGateRef(null, "West 34A", 34, "W34A"),
            new GsxGateRef(null, "East 34A", 34, "E34A"),
        };

        Assert.Null(GsxGateResolver.PickUniqueCandidate(candidates, "34A"));
    }

    [Fact]
    public void PickUniqueCandidate_ResendTokenPrefersBglName()
    {
        var candidate = new GsxGateRef("UI", "G", 1, "BGL");
        Assert.Equal("BGL", candidate.ResendToken);
        Assert.Equal("UI", (candidate with { BglName = null }).ResendToken);
        Assert.Equal("G", (candidate with { BglName = null, UiName = null }).ResendToken);
    }

    [Theory]
    [InlineData(0, 12, 0, null)]              // NONE names nothing
    [InlineData(14, 12, -1, null)]            // −1 on any of the three: no gate selected yet
    [InlineData(-1, 12, 0, null)]
    [InlineData(14, -1, 0, null)]
    [InlineData(-1, -1, -1, null)]            // GSX's default before a gate is selected (p.109)
    [InlineData(1, 12, 0, "Parking 12")]      // PARKING
    [InlineData(2, 12, 0, "N Parking 12")]    // N_PARKING
    [InlineData(9, 4, 0, "NW Parking 4")]     // NW_PARKING
    [InlineData(10, 7, 0, "Gate 7")]          // GATE, no letter
    [InlineData(11, 3, 0, "Dock 3")]          // DOCK
    [InlineData(12, 12, 0, "A12")]            // 12 = A
    [InlineData(19, 5, 0, "H5")]              // 19 = H (the manual prints "18 = GATE_H")
    [InlineData(37, 3, 0, "Z3")]              // 37 = Z
    [InlineData(38, 3, 0, null)]              // outside the enum
    [InlineData(10, 546, 29, "Gate 546R")]    // suffix 29 = R
    [InlineData(14, 29, 18, "C29G")]          // suffix 18 = G
    [InlineData(14, 29, 5, "C29")]            // a suffix that is not a letter is ignored
    public void FormatReadback_FormatsEveryParkingType_AndTheSuffix(int name, int number, int suffix, string? expected)
        => Assert.Equal(expected, GsxGateResolver.FormatReadback(name, number, suffix));

    [Theory]
    // LKPR 2026-10-04: gate.select {"gate":29} accepted as "Gate C 29", readback C29.
    [InlineData("29", "Gate C 29", 14, 29, 0, GsxReadbackRule.Number)]
    [InlineData("29", null, 14, 29, 0, GsxReadbackRule.Number)]         // rule (b) alone
    [InlineData("W40", "Gate C 29", 14, 29, 0, GsxReadbackRule.GsxName)] // rule (c) alone
    [InlineData("D5", null, 15, 5, 0, GsxReadbackRule.Token)]           // rule (a)
    [InlineData("gate 7", null, 10, 7, 0, GsxReadbackRule.Token)]       // normalized
    [InlineData("43", "Gate 43", 10, 43, 0, GsxReadbackRule.Number)]
    // A plain stand by number: the readback "Parking 546" has no gate letter, so GSX's own
    // word for it ("Stand 546") does not have to agree (owner decision 2026-12-08, option 2).
    [InlineData("546", null, 1, 546, 0, GsxReadbackRule.Number)]
    [InlineData("546", "Terminal 5B (531-548) | Parking 546", 1, 546, 0, GsxReadbackRule.Number)]
    [InlineData("546", "Terminal 5B (531-548) | Stand 546", 1, 546, 0, GsxReadbackRule.Number)]
    [InlineData("547", "Terminal 5B (531-548) | Stand 546", 1, 546, 0, null)]
    // The readback reads "Parking 546R" and GSX calls the stand "Stand": number + suffix confirms.
    [InlineData("546R", "Terminal 5B (531-548) | Stand 546R", 1, 546, 29, GsxReadbackRule.NumberAndSuffix)]
    [InlineData("546L", "Terminal 5B (531-548) | Stand 546R", 1, 546, 29, null)]   // another suffix
    [InlineData("546", null, 1, 546, 29, GsxReadbackRule.Number)]                  // no suffix asked for
    [InlineData("547R", null, 1, 546, 29, null)]
    [InlineData("29", "Gate C 29", 14, 30, 0, null)]                    // another number
    // Review 2026-12-08: a readback with a gate letter and GSX's name known — the number alone
    // is not enough, the readback must be the tail of that name. C29 and D29 are two gates.
    [InlineData("29", "Gate C 29", 15, 29, 0, null)]                    // readback D29
    [InlineData("29", "Gate C 29", 1, 29, 0, GsxReadbackRule.Number)]   // "Parking 29": no letter to be wrong
    [InlineData("29", "", 15, 29, 0, GsxReadbackRule.Number)]            // no name known: as before
    [InlineData("D5", null, 15, 6, 0, null)]
    [InlineData("29", "Gate C 29", -1, -1, -1, null)]                   // no readback yet
    [InlineData("29", "Gate C 29", 0, 29, 0, null)]
    [InlineData(null, "Gate C 29", 14, 29, 0, GsxReadbackRule.GsxName)]
    [InlineData(null, null, 14, 29, 0, null)]
    public void MatchReadback_ConfirmsByTokenNumberSuffixOrGsxName_AndNothingElse(
        string? requested, string? gsxName, int name, int number, int suffix, GsxReadbackRule? expected)
        => Assert.Equal(expected, GsxGateResolver.MatchReadback(requested, gsxName, name, number, suffix));

    [Fact]
    public void NearestNames_RanksExactThenSuffixThenContains_MaxThree()
    {
        var parkings = new List<GsxParking>
        {
            new("Stand 112", null, null, null, null, null),
            new(null, "12", null, 12, null, null),
            new("B12", null, null, null, null, null),
            new("Gate 12B", null, null, null, null, null),
            new("112", null, null, null, null, null),
        };

        var nearest = GsxGateResolver.NearestNames(parkings, "12");

        Assert.Equal(3, nearest.Count);
        Assert.Equal("12", nearest[0]);                       // exact
        Assert.Contains(nearest.Skip(1), n => n is "B12" or "112" or "Stand 112"); // suffix matches next
    }

    [Fact]
    public void NearestNames_NoMatches_ReturnsEmpty()
    {
        var parkings = new List<GsxParking> { new("A1", null, null, 1, null, null) };

        Assert.Empty(GsxGateResolver.NearestNames(parkings, "Z99"));
    }

    // ---- ResolveCanonical (issue #36: EHAM names gates " Gate D5", with prefix and space;
    //      issue #75, 2026-08-16: GSX refused its own leading-space name, so tokens are
    //      TRIMMED before sending) ----

    [Fact]
    public void ResolveCanonical_UniqueSuffixMatch_ReturnsTrimmedGsxDisplayName()
    {
        var parkings = new List<GsxParking>
        {
            new(" Gate D5", null, null, 5, null, null),
            new(" Gate D52", null, null, 52, null, null),
            new(" Gate D54", null, null, 54, null, null),
        };

        Assert.Equal("Gate D5", GsxGateResolver.ResolveCanonical(parkings, "D5"));
    }

    [Fact]
    public void ResolveCanonical_ExactNormalizedMatch_WinsOverSuffix()
    {
        var parkings = new List<GsxParking>
        {
            new("D5", null, null, 5, null, null),
            new("Stand D5", null, null, 5, null, null),
        };

        Assert.Equal("D5", GsxGateResolver.ResolveCanonical(parkings, "d 5"));
    }

    [Fact]
    public void ResolveCanonical_AmbiguousSuffix_ReturnsNull()
    {
        var parkings = new List<GsxParking>
        {
            new(" Gate D5", null, null, 5, null, null),
            new("Stand D5", null, null, 5, null, null),
        };

        Assert.Null(GsxGateResolver.ResolveCanonical(parkings, "D5"));
    }

    [Fact]
    public void ResolveCanonical_UnknownGateOrEmptyMirror_ReturnsNull()
    {
        Assert.Null(GsxGateResolver.ResolveCanonical([], "D5"));
        Assert.Null(GsxGateResolver.ResolveCanonical(
            [new GsxParking("B12", null, null, 12, null, null)], "D5"));
    }

    // ---- ResolveAnchorToken (issue #44: re-anchor GSX to the occupied stand at prep) ----

    [Fact]
    public void ResolveAnchorToken_MatchesGateContextKeyToParkingDisplayName_Trimmed()
    {
        var parkings = new List<GsxParking>
        {
            new("D-Pier =< Medium | Gate D27", " Gate D27", null, 27, null, null),
            new("D-Pier =< Medium | Gate D5", " Gate D5", null, 5, null, null),
        };

        // Trimmed (issue #75): the untrimmed " Gate D57" anchor token failed not_found live.
        Assert.Equal("Gate D27",
            GsxGateResolver.ResolveAnchorToken(parkings, "D-Pier =< Medium | Gate D27"));
    }

    [Fact]
    public void ResolveAnchorToken_FallsBackThroughNameFields()
    {
        var byUiNameOnly = new List<GsxParking> { new("Stand 545", null, null, 545, null, null) };

        Assert.Equal("Stand 545", GsxGateResolver.ResolveAnchorToken(byUiNameOnly, "Stand 545"));
    }

    [Fact]
    public void ResolveAnchorToken_UnknownKeyOrEmpty_ReturnsNull()
    {
        Assert.Null(GsxGateResolver.ResolveAnchorToken([], "D-Pier =< Medium | Gate D27"));
        Assert.Null(GsxGateResolver.ResolveAnchorToken(
            [new GsxParking("B-Pier | Gate B3", " Gate B3", null, 3, null, null)], "D-Pier =< Medium | Gate D27"));
        Assert.Null(GsxGateResolver.ResolveAnchorToken([], ""));
    }

    // ---- IsUnambiguousNearestMatch (issue #75: accept a not_found "nearest" suggestion only
    //      when it is trivially the requested gate — whitespace/case or a known facility
    //      prefix apart; anything looser would send services to the wrong stand) ----

    [Theory]
    [InlineData("313", "Stand 313", true)]        // bare number vs prefixed stand (live case)
    [InlineData(" Gate D57", "Gate D57", true)]   // whitespace-only difference (live case)
    [InlineData("31", "Stand 313", false)]        // partial number — never guess
    [InlineData("D5", "Gate D57", false)]         // partial gate — never guess
    [InlineData("D57", "Gate D57", true)]         // prefix-stripped equality
    [InlineData("7", "Ramp 7", true)]
    [InlineData("22", "Dock 22", true)]
    [InlineData("4", "Parking 4", true)]
    [InlineData("B12", "B12", true)]
    [InlineData("", "Stand 313", false)]
    [InlineData("313", "", false)]
    public void IsUnambiguousNearestMatch_AcceptsOnlyTrivialEquivalence(
        string requested, string nearest, bool expected)
        => Assert.Equal(expected, GsxGateResolver.IsUnambiguousNearestMatch(requested, nearest));

    [Fact]
    public void TrimToken_StripsOuterWhitespaceOnly()
    {
        Assert.Equal("Gate D57", GsxGateResolver.TrimToken(" Gate D57"));
        Assert.Equal("Gate D57", GsxGateResolver.TrimToken("Gate D57"));
    }

    // ---- The stand designator against GSX's own list (LGTS 2026-12-11) ----

    private static GsxParking Lgts(string gate, string facility = "Terminal/Main Apron")
        => new($"{facility} | {gate}", gate, gate, null, null, null);

    private static readonly GsxParking[] LgtsTens = [Lgts("Gate 10"), Lgts("Gate 10A"), Lgts(" Gate 10B"), Lgts("Gate 12A"), Lgts("Stand S7")];

    [Fact]
    public void StandsWithDesignator_Terminal2Gate10B_IsGate10B()
        => Assert.Equal(["Gate 10B"], GsxGateResolver.StandsWithDesignator(LgtsTens, "TERMINAL 2 GATE 10B"));

    [Fact]
    public void StandsWithDesignator_Terminal2Gate10_IsGate10_NotASuffixStand()
        => Assert.Equal(["Gate 10"], GsxGateResolver.StandsWithDesignator(LgtsTens, "TERMINAL 2 GATE 10"));

    [Fact]
    public void StandsWithDesignator_TwoFacilitiesWithA10B_AreBothReturned()
        => Assert.Equal(2, GsxGateResolver.StandsWithDesignator([.. LgtsTens, Lgts("Gate 10B", "Cargo Apron")], "TERMINAL 2 GATE 10B").Count);

    [Fact]
    public void StandsWithDesignator_TheSameStandMirroredTwice_IsOneStand()
        => Assert.Single(GsxGateResolver.StandsWithDesignator([.. LgtsTens, Lgts("Gate 10B")], "TERMINAL 2 GATE 10B"));

    [Fact]
    public void StandsWithDesignator_UnknownDesignator_IsEmpty()
        => Assert.Empty(GsxGateResolver.StandsWithDesignator(LgtsTens, "TERMINAL 2 GATE 11"));

    [Theory]
    [InlineData("Terminal/Main Apron|Gate 10B", "10B")]
    [InlineData("Terminal/Main Apron Gate 10B", "10B")]
    [InlineData("Terminal 5B (531-548) Stand 547 with Safedock©", "547")]
    [InlineData("Terminal 5B (531-548)|Stand 546R", "546R")]
    [InlineData("Apron 1W (Gates W34-W48)   Gate 36B with Safedock©", "36B")]
    [InlineData("Pier C | Gate C 29", "C29")]
    [InlineData("Gate W 36A", "W36A")]
    [InlineData(" Gate D57", "D57")]
    [InlineData("10B", "10B")]
    public void StandIn_ReadsTheStandOfAGsxText(string text, string designator)
        => Assert.Equal(designator, GsxGateResolver.StandIn(text)?.Designator);

    [Theory]
    [InlineData("Terminal 2A")]
    [InlineData("North apron")]
    [InlineData("Terminal 5B (531-548)")]
    [InlineData("")]
    public void StandIn_ATextWithoutAStand_IsNull(string text)
        => Assert.Null(GsxGateResolver.StandIn(text));

    [Theory]
    [InlineData("Terminal/Main Apron|Gate 10B", "TERMINAL 2 GATE 10B", true)]
    [InlineData("Terminal/Main Apron|Gate 10", "TERMINAL 2 GATE 10B", false)]
    [InlineData("Terminal/Main Apron|Gate 10A", "TERMINAL 2 GATE 10B", false)]
    [InlineData("Terminal/Main Apron|Gate 10B", "TERMINAL 2 GATE 10", false)]
    [InlineData("Apron 1W (Gates W34-W48) | Gate 40", "W40", true)] // GSX's template drops the gate letter
    [InlineData("Pier C | Gate C 29", "B29", false)]
    public void NamesSameStand_ComparesNumberSuffixAndLetter(string gsxText, string requested, bool same)
        => Assert.Equal(same, GsxGateResolver.NamesSameStand(gsxText, requested));
}
