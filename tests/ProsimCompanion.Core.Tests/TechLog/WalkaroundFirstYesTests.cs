using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Speech.TechLog;
using Xunit;

namespace ProsimCompanion.Core.Tests.TechLog;

/// <summary>
/// Commit BA (rc.19, 2026-12-15; W1). 2026-12-14 00:45:31-00:45:55Z: the walkaround's nav
/// light, "shall I raise it?" - "Yes, please." - "Logging ... Confirm?" - 8 s of silence -
/// "Disregarded — nothing entered." With the option on, the first yes raises it.
/// </summary>
public sealed class WalkaroundFirstYesTests : IDisposable
{
    private const string NavLight = "Right navigation light unserviceable";
    private const string Source = "walkaround:nav-light-right";

    private readonly string _dir;
    private readonly JsonlEventLog _eventLog;
    private readonly TechLogService _techLog;
    private readonly FakeDialogueIo _io = new();
    private readonly TechLogDialogueCore _core;

    public WalkaroundFirstYesTests()
    {
        _dir = Directory.CreateTempSubdirectory("pc-first-yes-").FullName;
        _eventLog = SpeechTestSupport.TempEventLog();
        _techLog = new TechLogService(
            OptionsSupport.Monitor(new TechLogOptions { Path = Path.Combine(_dir, "techlog.json") }), _eventLog, new FakePhaseSource(),
            NullLogger<TechLogService>.Instance, new TestTimeProvider());
        _techLog.Start();
        _core = new TechLogDialogueCore(_techLog, _io, _eventLog);
    }

    public void Dispose()
    {
        _techLog.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void OptionDefaultsOff()
        => Assert.False(new TechLogOptions().RaiseWalkaroundOnFirstYes);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]   // option on, but no yes from the captain for this item
    [InlineData(false, true, false)]   // the captain's yes, option off: the confirm is kept
    [InlineData(false, false, false)]
    public void TheRule_NeedsTheOptionAndTheCaptainsYes(bool optionOn, bool agreed, bool expected)
        => Assert.Equal(expected, TechLogDialogueService.RaisesOnFirstYes(new TechLogOptions { RaiseWalkaroundOnFirstYes = optionOn }, agreed));

    [Fact]
    public async Task Yes_RaisesAtOnce_WithOneStatement_AndNoQuestion()
    {
        var raised = await _core.RunPrefilledRaiseAsync(NavLight, MelCategory.C, Source, CancellationToken.None, alreadyAgreed: true);

        Assert.True(raised);
        var defect = Assert.Single(_techLog.OpenDefects);
        Assert.Equal((NavLight, Source, MelCategory.C), (defect.Title, defect.Source, defect.Category));

        var line = Assert.Single(_io.Spoken);
        Assert.Equal("Logged: Right navigation light unserviceable. M E L category Charlie, 10 day interval.", line);
        Assert.DoesNotContain("?", line);
        Assert.Empty(_io.Listens); // nothing is asked, so silence cannot disregard it
    }

    [Fact]
    public async Task Yes_OnAnItemAlreadyOpen_SaysSo_AndRaisesNoSecondOne()
    {
        await _core.RunPrefilledRaiseAsync(NavLight, MelCategory.C, Source, CancellationToken.None, alreadyAgreed: true);
        _io.Spoken.Clear();

        var raised = await _core.RunPrefilledRaiseAsync(NavLight, MelCategory.C, Source, CancellationToken.None, alreadyAgreed: true);

        Assert.False(raised);
        Assert.Single(_techLog.OpenDefects);
        Assert.Equal(TechLogDialogueCore.AlreadyInTheTechLog, Assert.Single(_io.Spoken));
    }

    [Fact]
    public async Task WithoutTheFlag_TheConfirmIsKept_AndSilenceDisregards()
    {
        // The option off, or another caller of the prefilled path: as before.
        var raised = await _core.RunPrefilledRaiseAsync(NavLight, MelCategory.C, Source, CancellationToken.None);

        Assert.False(raised);
        Assert.Empty(_techLog.OpenDefects);
        Assert.EndsWith("Confirm?", _io.Spoken[0], StringComparison.Ordinal);
        Assert.Equal("Disregarded — nothing entered.", _io.Spoken[^1]);
        Assert.Single(_io.Listens);
    }

    [Fact]
    public async Task WithoutTheFlag_AffirmStillRaises_WithTheOldLines()
    {
        _io.Replies.Enqueue("affirm");

        Assert.True(await _core.RunPrefilledRaiseAsync(NavLight, MelCategory.C, Source, CancellationToken.None));

        Assert.Single(_techLog.OpenDefects);
        Assert.Equal("Tech log entry made. 10 days to rectify.", _io.Spoken[^1]);
    }

    [Fact]
    public async Task TheGuidedRaise_KeepsItsConfirm()
    {
        // "raise a defect" by voice: title, category, then the read-back confirm.
        _io.Replies.Enqueue("cabin door seal worn");
        _io.Replies.Enqueue("bravo");
        _io.Replies.Enqueue(null); // no answer to "Confirm?"

        await _core.RunRaiseAsync(CancellationToken.None);

        Assert.Empty(_techLog.OpenDefects);
        Assert.Contains(_io.Spoken, s => s.EndsWith("Confirm?", StringComparison.Ordinal));
        Assert.Equal(3, _io.Listens.Count);
    }
}
