using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The First Officer says a checklist file's parse failure once (LGTS 2026-12-12 on rc.16:
/// "Cockpit preparation checklist." got "Say again?" / "Didn't catch that." after the edited
/// file failed to parse; only the web banner showed why).
/// </summary>
public sealed class ChecklistFileErrorAnnouncerTests : IDisposable
{
    private static readonly ChecklistFileProblem LastGood =
        new(@"C:\cfg\cockpit-preparation.json", "Cockpit Preparation", true, false, "bad comma");

    private static readonly ChecklistFileProblem NotLoaded =
        new(@"C:\cfg\landing.json", "Landing", false, false, "bad brace");

    private readonly Mock<IChecklistFileProblems> _files = new();
    private readonly Mock<IMicOwnership> _mic = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly ChecklistActivity _checklist = new();
    private readonly FoAvailabilityStore _fo = new();
    private List<ChecklistFileProblem> _problems = [];
    private bool _checklistBusy;
    private Action? _onDelay;
    private int _delays;

    public ChecklistFileErrorAnnouncerTests()
    {
        _files.SetupGet(f => f.FileProblems).Returns(() => _problems);
        _checklist.Attach(() => _checklistBusy);
    }

    public void Dispose() => _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private ChecklistFileErrorAnnouncer Announcer()
        => new(_files.Object, _arbiter, _mic.Object, _eventLog, NullLogger<ChecklistFileErrorAnnouncer>.Instance, _checklist, _fo)
        {
            Delay = (_, _) =>
            {
                _delays++;
                _onDelay?.Invoke();
                return Task.CompletedTask;
            },
        };

    private string[] Spoken => [.. _arbiter.Requests.Select(r => r.Text)];

    private List<JsonElement> Events()
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == ChecklistFileErrorAnnouncer.Event)
            .Select(e => e.GetProperty("payload"))
            .ToList();
    }

    [Fact]
    public void TheLines()
    {
        Assert.Equal(
            "The Cockpit Preparation checklist file has an error — I'm using the last good copy.",
            ChecklistFileErrorLine.Text(LastGood));
        Assert.Equal("The Landing checklist file has an error and is not loaded.", ChecklistFileErrorLine.Text(NotLoaded));
        Assert.Equal(
            "The My Airline checklist set file has an error — I'm using the last good copy.",
            ChecklistFileErrorLine.Text(new ChecklistFileProblem(@"C:\cfg\sets\a.json", "My Airline", true, true, "x")));
    }

    [Fact]
    public async Task AFailingFile_IsSaidOnce_HoweverManyReloadsFail()
    {
        var announcer = Announcer();
        _problems = [LastGood];

        await announcer.AnnounceAsync(CancellationToken.None);
        await announcer.AnnounceAsync(CancellationToken.None);
        _problems = [LastGood with { Message = "another error" }];
        await announcer.AnnounceAsync(CancellationToken.None);

        Assert.Equal(["The Cockpit Preparation checklist file has an error — I'm using the last good copy."], Spoken);
        Assert.Equal(ChecklistFileErrorAnnouncer.Tag, _arbiter.Requests[0].Tag);

        var logged = Assert.Single(Events());
        Assert.Equal("cockpit-preparation.json", logged.GetProperty("file").GetString());
        Assert.Equal("Cockpit Preparation", logged.GetProperty("checklist").GetString());
        Assert.True(logged.GetProperty("usingLastGoodCopy").GetBoolean());
        Assert.Equal("announced", logged.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task EachFailingFile_GetsItsOwnLine()
    {
        var announcer = Announcer();
        _problems = [LastGood, NotLoaded];

        await announcer.AnnounceAsync(CancellationToken.None);

        Assert.Equal(
            [
                "The Cockpit Preparation checklist file has an error — I'm using the last good copy.",
                "The Landing checklist file has an error and is not loaded.",
            ],
            Spoken);
    }

    [Fact]
    public async Task AFileThatIsFixedAndBreaksAgain_IsSaidAgain()
    {
        var announcer = Announcer();
        _problems = [LastGood];
        await announcer.AnnounceAsync(CancellationToken.None);

        _problems = [];
        await announcer.AnnounceAsync(CancellationToken.None);
        _problems = [LastGood];
        await announcer.AnnounceAsync(CancellationToken.None);

        Assert.Equal(2, Spoken.Length);
    }

    [Fact]
    public async Task NoProblem_SaysNothing()
    {
        await Announcer().AnnounceAsync(CancellationToken.None);

        Assert.Empty(Spoken);
    }

    [Fact]
    public async Task ARunningChecklist_IsNotInterrupted_TheLineComesAfterIt()
    {
        var announcer = Announcer();
        _problems = [LastGood];
        _checklistBusy = true;
        _onDelay = () =>
        {
            Assert.Empty(Spoken); // nothing while the checklist runs
            if (_delays == 3)
            {
                _checklistBusy = false;
            }
        };

        await announcer.AnnounceAsync(CancellationToken.None);

        Assert.Single(Spoken);
        var logged = Assert.Single(Events());
        Assert.Equal("checklist", logged.GetProperty("waitReason").GetString());
        Assert.Equal(3000, logged.GetProperty("waitedMs").GetInt32());
    }

    [Fact]
    public async Task ABorrowedMicrophone_AndTheWalkaround_AreWaitedForToo()
    {
        var announcer = Announcer();
        _problems = [LastGood];
        var borrowed = true;
        _mic.SetupGet(m => m.IsBorrowed).Returns(() => borrowed);
        _fo.SetAway(FoAvailabilityStore.WalkaroundReason, DateTimeOffset.UtcNow);
        _onDelay = () =>
        {
            Assert.Empty(Spoken);
            if (_delays == 1)
            {
                borrowed = false;
            }
            else if (_delays == 2)
            {
                _fo.Clear();
            }
        };

        await announcer.AnnounceAsync(CancellationToken.None);

        Assert.Single(Spoken);
        Assert.Equal(2, _delays);
    }

    [Fact]
    public async Task AFileFixedWhileTheLineWaits_IsNotSaid()
    {
        var announcer = Announcer();
        _problems = [LastGood];
        _checklistBusy = true;
        _onDelay = () => _problems = [];

        await announcer.AnnounceAsync(CancellationToken.None);

        Assert.Empty(Spoken);
        Assert.Equal("withdrawn", Assert.Single(Events()).GetProperty("outcome").GetString());
    }

    [Fact]
    public void Start_SaysAFileBrokenAtTheFirstLoad_AndAReloadRaisesTheNext()
    {
        using var announcer = Announcer();
        _problems = [NotLoaded];

        announcer.Start();
        Assert.Equal(["The Landing checklist file has an error and is not loaded."], Spoken);

        _problems = [NotLoaded, LastGood];
        _files.Raise(f => f.Changed += null, EventArgs.Empty);
        Assert.Equal(2, Spoken.Length);
    }
}
