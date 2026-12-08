using System.Text.Json.Nodes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Reduce;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// Coverage guard (2026-12-08): every top-level state entry the GSX manual documents is either
/// read by <see cref="GsxStateMirror.ApplyState"/> or named in
/// <see cref="GsxBootstrapService.KnownIgnoredKeys"/>. An entry in neither place makes a live
/// session log "GSX state model carries key … — protocol addition?" for something the manual
/// has described all along (<c>aircraft</c> did, until the same day). When a new manual
/// edition adds an entry, add it to <see cref="Documented"/> with its page and this test says
/// what is still to decide: read it, or list it as known and unconsumed.
/// </summary>
public sealed class GsxStateEntryCoverageTests
{
    /// <summary>
    /// The documented top-level state entries, from <c>manuals/4.1.2/remote-api/</c>
    /// (<c>08-8-state-model-snapshot-and-patch.md</c>, GSX manual 4.1.2 pp. 270-279), with a
    /// sample value of the documented shape. Names are case-sensitive.
    /// </summary>
    public static TheoryData<string, string> Documented => new()
    {
        // The API-owned entries of the snapshot example (p.270-271 §8), each with its section.
        { "services", """[ { "id": "Refueling", "state": "available" } ]""" },                     // p.271 §8.1
        { "menuShown", "false" },                                                                 // p.272 §8.2
        { "menu", """{ "title": "", "entries": [] }""" },                                         // p.272 §8.2
        { "message", """{ "text": "", "visible": false }""" },                                    // p.273 §8.3
        { "simbrief", """{ "status": "loaded", "error": "", "gen": 3 }""" },                      // p.273 §8.4 (lowercase: the reload status)
        { "commandIcons", """{ "RESTART_COUATL": "data:image/png;base64,QUJD" }""" },             // p.273 §8.5
        { "commandIconsSvg", """{ "RESTART_COUATL": "data:image/svg+xml;base64,QUJD" }""" },      // p.273 §8.5
        { "statusHtml", "\"<div class=\\\"status-line\\\">Parked</div>\"" },                      // p.273 §8.7
        { "receipt", "null" },                                                                    // p.273 §8.8
        { "settings", """{ "tabs": [] }""" },                                                     // p.274 §8.9
        { "prompt", "null" },                                                                     // p.274 §8.10
        { "search", """{ "active": false, "session": 0 }""" },                                    // p.275 §8.11
        { "startup", """{ "active": false, "bars": [], "sid": 123456 }""" },                      // p.275 §8.12
        { "handlerData", """{ "airport": { "icao": "KJFK" }, "gate": null }""" },                 // p.275 §8.13

        // The inherited status-page entries (p.273 §8.6; the first nine also in the p.271 example).
        { "state", "5" },
        { "stateText", "\"Boarding\"" },
        { "airport", """{ "icao": "KJFK" }""" },
        { "parking", "\"Gate A1\"" },
        { "gateProperties", "{}" },
        { "aircraft", "\"Boeing 737-800\"" },
        { "airline", "\"American Airlines\"" },
        { "simBrief", """{ "origin": "KJFK" }""" },                                               // camelCase: the flight-plan summary (p.273 §8.7)
        { "operators", "{}" },
        { "billing", "{}" },
    };

    /// <summary>What the mirror reads today. A documented entry outside this set must be in
    /// the known-unconsumed list; one inside it must not raise "unknown".</summary>
    private static readonly HashSet<string> ReadByTheMirror = new(StringComparer.Ordinal)
    {
        "services", "menuShown", "menu", "message", "simbrief", "startup", "handlerData", "airport", "parking",
    };

    /// <summary>Entries in the known-unconsumed list that the manual does NOT document as state:
    /// <c>prompts</c> is a channel and a capability (p.270 §6-§7), kept for a build that sends it.</summary>
    private static readonly HashSet<string> ListedButNotDocumented = new(StringComparer.Ordinal) { "prompts" };

    private static bool MirrorCallsItUnknown(string entry, string sampleJson)
    {
        var mirror = new GsxStateMirror();
        var unknown = new List<string>();
        mirror.UnknownKeySeen += unknown.Add;
        mirror.ApplyState(entry, JsonNode.Parse(sampleJson));
        return unknown.Contains(entry);
    }

    [Theory]
    [MemberData(nameof(Documented))]
    public void EveryDocumentedEntry_IsReadByTheMirror_OrListedAsKnownAndUnconsumed(string entry, string sampleJson)
    {
        var unknownToTheMirror = MirrorCallsItUnknown(entry, sampleJson);

        Assert.Equal(!ReadByTheMirror.Contains(entry), unknownToTheMirror);
        if (unknownToTheMirror)
        {
            Assert.True(
                GsxBootstrapService.KnownIgnoredKeys.Contains(entry),
                $"'{entry}' is documented in the GSX manual, the mirror does not read it, and it is not in GsxBootstrapService.KnownIgnoredKeys — a live session would log it as a protocol addition.");
        }
    }

    [Fact]
    public void TheSimbriefPair_IsTwoEntries_OneReadAndOneListed()
    {
        // GSX manual 4.1.2 p.273 §8.7: "simBrief (camelCase) is the inherited flight-plan
        // summary …; simbrief (lowercase) is the API's reload status … They are different objects."
        Assert.False(MirrorCallsItUnknown("simbrief", """{ "status": "loaded", "error": "", "gen": 3 }"""));
        Assert.True(MirrorCallsItUnknown("simBrief", """{ "origin": "KJFK" }"""));

        // The list is case-insensitive, so it is the mirror's exact-case read that keeps the
        // two apart; the list must spell the one it means — the summary.
        Assert.Contains("simBrief", GsxBootstrapService.KnownIgnoredKeys.AsEnumerable(), StringComparer.Ordinal);
        Assert.DoesNotContain("simbrief", GsxBootstrapService.KnownIgnoredKeys.AsEnumerable(), StringComparer.Ordinal);

        // And the lowercase entry is read: the summary arriving after it changes nothing.
        var mirror = new GsxStateMirror();
        mirror.ApplyState("simbrief", JsonNode.Parse("""{ "status": "loaded", "error": "", "gen": 3 }"""));
        mirror.ApplyState("simBrief", JsonNode.Parse("""{ "origin": "KJFK" }"""));
        Assert.Equal(3, mirror.SimbriefGen);
    }

    [Fact]
    public void TheKnownUnconsumedList_HoldsOnlyDocumentedEntries_PlusTheNamedExceptions()
    {
        var documented = Documented.Select(row => (string)row[0]).ToHashSet(StringComparer.Ordinal);

        var strays = GsxBootstrapService.KnownIgnoredKeys
            .Where(entry => !documented.Contains(entry) && !ListedButNotDocumented.Contains(entry))
            .ToList();
        Assert.Empty(strays);

        // Nothing is both read and listed: a listed entry the mirror reads is a stale line.
        var readAndListed = GsxBootstrapService.KnownIgnoredKeys
            .Where(entry => ReadByTheMirror.Contains(entry))
            .ToList();
        Assert.Empty(readAndListed);
    }

    [Fact]
    public void TheReducersDocumentedSet_IsTheSameList()
    {
        // tools/ProsimCompanion.Reduce names the same entries to report "unknownStateEntries"
        // from a wire trace; the two lists come from the same manual pages and must not drift.
        var documented = Documented.Select(row => (string)row[0]).ToList();

        Assert.Equal(documented.Order(StringComparer.Ordinal), GsxWireReducer.DocumentedStateEntries.Order(StringComparer.Ordinal));
        Assert.Equal(24, documented.Count);
    }
}
