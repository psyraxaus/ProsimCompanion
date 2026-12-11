using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Crew;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Speech.Crew;
using Xunit;

namespace ProsimCompanion.Core.Tests.TechLog;

/// <summary>
/// The tech log never gets the same defect twice (LGTS 2026-12-12 on rc.16, FIN1898: 22:57:12Z
/// the FO briefed three open items, "Right navigation light unserviceable" among them, raised
/// by the walkaround at EFHK the day before and due 2026-12-21; 23:04:32Z the walkaround
/// "found" nav-light-us again; 23:04:48Z techlog.raised def-20261211230448229, a second CAT C
/// entry with the same title).
/// </summary>
public sealed class TechLogDuplicateTests : IAsyncDisposable
{
    private const string NavLight = "Right navigation light unserviceable";

    private readonly string _dir = Directory.CreateTempSubdirectory("pc-techlog-dup-").FullName;
    private readonly JsonlEventLog _eventLog;
    private readonly TechLogService _techLog;
    private readonly TestTimeProvider _time = new();

    /// <summary>A draft with its own id: ids are the clock's millisecond, and the test clock stands still.</summary>
    private TechLogDefect Draft(string source, string title, MelCategory category = MelCategory.C)
    {
        _time.Now = _time.Now.AddSeconds(1);
        return _techLog.NewDraft(source, title, category);
    }

    public TechLogDuplicateTests()
    {
        _eventLog = new JsonlEventLog(Path.Combine(_dir, "sessions"), NullLogger<JsonlEventLog>.Instance);
        _techLog = new TechLogService(
            OptionsSupport.Monitor(new TechLogOptions { Path = Path.Combine(_dir, "techlog.json") }),
            _eventLog, new FakePhaseSource(), NullLogger<TechLogService>.Instance, _time);
        _techLog.Start();
    }

    public async ValueTask DisposeAsync()
    {
        _techLog.Dispose();
        await _eventLog.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<List<JsonElement>> Events(string type)
    {
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload"))];
    }

    private TechLogDefect RaiseNavLight()
        => _techLog.RaiseDefect(Draft("walkaround:nav-light-us", NavLight));

    // ---- the raise path ----

    [Fact]
    public async Task TheFlightsOwnCase_ASecondRaiseOfTheOpenNavLight_CreatesNothing_AndReturnsTheOpenOne()
    {
        var first = RaiseNavLight();

        var second = RaiseNavLight();

        Assert.Same(first, second);
        Assert.Single(_techLog.OpenDefects);
        var ignored = Assert.Single(await Events("techlog.duplicate-ignored"));
        Assert.Equal(NavLight, ignored.GetProperty("title").GetString());
        Assert.Equal(first.Id, ignored.GetProperty("existingId").GetString());
        Assert.Equal("walkaround:nav-light-us", ignored.GetProperty("source").GetString());
        Assert.Single(await Events("techlog.raised"));
    }

    [Theory]
    [InlineData("right navigation light unserviceable", "manual")]            // case
    [InlineData("  Right  navigation   light unserviceable ", "manual")]       // spacing
    [InlineData("RIGHT NAVIGATION LIGHT UNSERVICEABLE", "randomWear")]
    [InlineData("Nav light, right, inop", "walkaround:nav-light-us")]          // another title, the same finding
    [InlineData("Nav light, right, inop", "WALKAROUND:NAV-LIGHT-US")]
    public void TheSameTitle_OrTheSameOrigin_IsADuplicate(string title, string source)
    {
        var open = RaiseNavLight();

        Assert.Same(open, _techLog.OpenDuplicateOf(title, source));
        Assert.Same(open, _techLog.RaiseDefect(Draft(source, title, MelCategory.B)));
        Assert.Single(_techLog.Defects);
    }

    [Theory]
    [InlineData("Left navigation light unserviceable", "manual")]
    [InlineData("Right navigation light", "manual")]                           // a part of the title is not the title
    [InlineData("Taxi light unserviceable", "walkaround:taxi-light-us")]
    [InlineData("Taxi light unserviceable", "manual")]
    public void AnotherDefect_IsRaised(string title, string source)
    {
        RaiseNavLight();

        Assert.Null(_techLog.OpenDuplicateOf(title, source));
        _techLog.RaiseDefect(Draft(source, title));
        Assert.Equal(2, _techLog.OpenDefects.Count);
    }

    [Fact]
    public void APlainSource_NamesNoOrigin_TwoManualDefectsAreTwo()
    {
        _techLog.RaiseDefect(Draft("manual", "APU inoperative"));
        _techLog.RaiseDefect(Draft("manual", "Cabin door seal worn"));

        Assert.Equal(2, _techLog.OpenDefects.Count);
    }

    [Fact]
    public void ARectifiedDefect_IsNotInTheWay_TheSameFindingCanBeRaisedAgain()
    {
        var first = RaiseNavLight();
        Assert.True(_techLog.RectifyDefect(first.Id));

        var second = RaiseNavLight();

        Assert.NotEqual(first.Id, second.Id);
        Assert.Same(second, Assert.Single(_techLog.OpenDefects));
    }

    [Fact]
    public void AnUpdateOfAnEntryByItsOwnId_IsNotADuplicate()
    {
        var open = RaiseNavLight();
        open.Placard = "NAV LT R INOP";

        Assert.Same(open, _techLog.RaiseDefect(open));
        Assert.Equal("NAV LT R INOP", Assert.Single(_techLog.Defects).Placard);
    }

    [Fact]
    public void ExistingDuplicates_AreLeftAlone()
    {
        // Today's state on the sim PC: two open entries with one title. Nothing is merged or
        // deleted; a third raise returns the first.
        var first = RaiseNavLight();
        // Made the way such a pair exists in memory: a second entry whose title is then the same.
        var second = _techLog.RaiseDefect(Draft("manual", "a second entry"));
        second.Id = "def-20261211230448229";
        second.Title = NavLight;
        second.Source = "walkaround:nav-light-us";

        Assert.Equal(2, _techLog.OpenDefects.Count);
        Assert.Same(first, RaiseNavLight());
        Assert.Equal(2, _techLog.OpenDefects.Count);
        Assert.True(_techLog.RemoveDefect("def-20261211230448229"));   // the owner's Remove button
        Assert.Single(_techLog.OpenDefects);
    }

    [Fact]
    public async Task IgnoreDuplicate_LogsOnlyWhenThereIsOne()
    {
        Assert.Null(_techLog.IgnoreDuplicate(NavLight, "manual"));
        var open = RaiseNavLight();

        Assert.Same(open, _techLog.IgnoreDuplicate("right navigation light unserviceable", "manual"));
        Assert.Null(_techLog.IgnoreDuplicate("  ", null));

        Assert.Single(await Events("techlog.duplicate-ignored"));
    }

    // ---- the voice raise ----

    [Fact]
    public async Task ThePrefilledRaise_OfAnOpenDefect_SaysSo_AndAsksNothing()
    {
        RaiseNavLight();
        var io = new FakeDialogueIo();
        var core = new ProsimCompanion.Speech.TechLog.TechLogDialogueCore(_techLog, io, _eventLog);
        io.Replies.Enqueue("affirm");                                           // the "Yes, please." of 23:04:39Z

        Assert.False(await core.RunPrefilledRaiseAsync(NavLight, MelCategory.C, "walkaround:nav-light-us", CancellationToken.None));

        Assert.Equal(["That's already in the tech log."], io.Spoken);
        Assert.Empty(io.Listens);
        Assert.Single(_techLog.OpenDefects);
        Assert.Empty(await Events("techlog.prefilledRaise"));
    }

    [Fact]
    public async Task TheSpokenRaise_OfAnOpenDefect_StopsAfterTheTitle()
    {
        RaiseNavLight();
        var io = new FakeDialogueIo();
        var core = new ProsimCompanion.Speech.TechLog.TechLogDialogueCore(_techLog, io, _eventLog);
        io.Replies.Enqueue("right navigation light unserviceable");
        io.Replies.Enqueue("charlie");
        io.Replies.Enqueue("affirm");

        await core.RunRaiseAsync(CancellationToken.None);

        Assert.Equal(["Go ahead with the defect.", "That's already in the tech log."], io.Spoken);
        Assert.Single(io.Listens);                                             // no category, no confirm
        Assert.Single(_techLog.OpenDefects);
    }

    [Fact]
    public async Task AnAbnormalWhoseDefectIsStillOpen_IsOfferedOnALaterFlight_ButNotEnteredTwice()
    {
        _techLog.RaiseDefect(Draft("fromAbnormal:apu-fault", "APU fault"));
        _time.Now = _time.Now.AddSeconds(1);
        var io = new FakeDialogueIo();
        var core = new ProsimCompanion.Speech.TechLog.TechLogDialogueCore(_techLog, io, _eventLog);
        io.Replies.Enqueue("affirm");

        await core.RunAbnormalOffersAsync([new("apu-fault", "APU fault")], "session-of-the-next-flight", CancellationToken.None);

        Assert.Equal("That's already in the tech log.", io.Spoken[^1]);
        Assert.Equal(2, io.Spoken.Count);                                      // the offer (kept), then the line
        Assert.Single(_techLog.OpenDefects);
    }

    // ---- the walkaround's report ----

    private static WalkaroundFinding Finding(string? knownSpoken = "The right navigation light is still out.")
        => new("nav-light-us", "The right navigation light is unserviceable — the lens is cracked.", WalkaroundSeverity.Deferrable,
            NavLight, MelCategory.C, WalkaroundConditions.None, 2, KnownSpoken: knownSpoken);

    [Fact]
    public void AKnownFinding_IsReportedAsKnown_WithTheDueDate()
    {
        var open = RaiseNavLight();
        open.DueDate = "2026-12-21";

        Assert.Equal(
            WalkaroundService.ReportTemplate + " The right navigation light is still out - that's already in the tech log, due the twenty-first of December.",
            WalkaroundService.KnownReportText(Finding(), open));
    }

    [Fact]
    public void AKnownFinding_WithoutItsOwnLine_SaysTheTitle_AndWithoutADueDateNoDate()
    {
        var open = RaiseNavLight();
        open.DueDate = "";

        Assert.Equal(
            WalkaroundService.ReportTemplate + " Right navigation light unserviceable, as before - that's already in the tech log.",
            WalkaroundService.KnownReportText(Finding(knownSpoken: null), open));
    }

    [Fact]
    public void TheFindingsFile_ReadsKnownSpoken_AndTheShippedFileHasOneForEveryTechLogFinding()
    {
        var parsed = WalkaroundFindingsFile.Parse("""
            { "findings": [
              { "id": "a", "spoken": "A is broken.", "knownSpoken": " A is still broken. ", "severity": "deferrable", "techLogTitle": "A broken" },
              { "id": "b", "spoken": "B is broken.", "severity": "deferrable", "techLogTitle": "B broken" } ] }
            """);
        Assert.Equal("A is still broken.", parsed.Findings[0].KnownSpoken);
        Assert.Null(parsed.Findings[1].KnownSpoken);

        var shipped = WalkaroundFindingsFile.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "src", "ProsimCompanion.App", "config", "walkaround-findings.json")));
        Assert.Empty(shipped.Problems);
        Assert.All(shipped.Findings.Where(f => f.TechLogTitle is not null), f => Assert.False(string.IsNullOrWhiteSpace(f.KnownSpoken), f.Id));
        Assert.Equal("The right navigation light is still out.", shipped.Findings.Single(f => f.Id == "nav-light-us").KnownSpoken);
    }

    // ---- the words ----

    [Theory]
    [InlineData("2026-12-21", "due the twenty-first of December")]
    [InlineData("2026-12-01", "due the first of December")]
    [InlineData("2027-01-02", "due the second of January")]
    [InlineData("2027-01-03", "due the third of January")]
    [InlineData("2027-02-12", "due the twelfth of February")]
    [InlineData("2027-03-20", "due the twentieth of March")]
    [InlineData("2027-03-30", "due the thirtieth of March")]
    [InlineData("2027-03-31", "due the thirty-first of March")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("21/12/2026", null)]
    public void TheDueDate_InWords(string? dueDate, string? expected)
        => Assert.Equal(expected, TechLogDuplicates.DuePhrase(dueDate));

    [Theory]
    [InlineData(1, "first")]
    [InlineData(5, "fifth")]
    [InlineData(9, "ninth")]
    [InlineData(11, "eleventh")]
    [InlineData(19, "nineteenth")]
    [InlineData(22, "twenty-second")]
    [InlineData(40, "fortieth")]
    [InlineData(99, "ninety-ninth")]
    [InlineData(100, "one hundred")]
    public void Ordinals(int value, string expected) => Assert.Equal(expected, NumberWords.Ordinal(value));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProsimCompanion.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root not found");
    }
}
