using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Checklists;

/// <summary>What the First Officer says about a checklist file that failed to parse. Pure.</summary>
public static class ChecklistFileErrorLine
{
    public static string Text(ChecklistFileProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        var what = problem.IsSet ? "checklist set" : "checklist";
        return problem.UsingLastGoodCopy
            ? $"The {problem.Checklist} {what} file has an error — I'm using the last good copy."
            : $"The {problem.Checklist} {what} file has an error and is not loaded.";
    }
}

/// <summary>
/// Says a checklist file's parse failure aloud, once per failing file (LGTS 2026-12-12 on
/// rc.16: the owner's edit of <c>cockpit-preparation.json</c> failed to parse, the checklist
/// was gone from voice, and "Cockpit preparation checklist." got "Say again?" / "Didn't catch
/// that." - only the web banner knew). A fix: no option. The line waits for a running spoken
/// checklist, a borrowed microphone and the walkaround - the rules of the captain's
/// questions since 2026-12-12 - and is withdrawn when the file is fixed meanwhile. A file
/// that is fixed and breaks again is said again; a file that keeps failing across reloads is
/// said once.
/// </summary>
public sealed class ChecklistFileErrorAnnouncer : Core.Hosting.IStartupModule, IDisposable
{
    public const string Event = "checklist.file-error";
    public const string Tag = "checklist.file-error";

    internal static readonly TimeSpan WaitSlice = TimeSpan.FromSeconds(1);

    private readonly IChecklistFileProblems _files;
    private readonly ISpeechArbiter _arbiter;
    private readonly IMicOwnership _mic;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<ChecklistFileErrorAnnouncer> _logger;
    private readonly ChecklistActivity? _checklist;
    private readonly FoAvailabilityStore? _foAvailability;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    // File path → the state that was said (true = last good copy in use). Guarded by itself.
    private readonly Dictionary<string, bool> _said = new(StringComparer.OrdinalIgnoreCase);

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public ChecklistFileErrorAnnouncer(
        IChecklistFileProblems files,
        ISpeechArbiter arbiter,
        IMicOwnership mic,
        JsonlEventLog eventLog,
        ILogger<ChecklistFileErrorAnnouncer> logger,
        ChecklistActivity? checklist = null,
        FoAvailabilityStore? foAvailability = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _arbiter = arbiter;
        _mic = mic;
        _eventLog = eventLog;
        _logger = logger;
        _checklist = checklist;
        _foAvailability = foAvailability;
    }

    public void Start()
    {
        _files.Changed += OnChanged;
        OnChanged(this, EventArgs.Empty); // a file broken at the first load
    }

    public void Dispose()
    {
        _files.Changed -= OnChanged;
        _stopping.Cancel();
    }

    private void OnChanged(object? sender, EventArgs e) => _ = RunSafeAsync();

    private async Task RunSafeAsync()
    {
        try
        {
            await AnnounceAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Checklist file error announcement failed");
        }
    }

    /// <summary>Says every failing file that was not said yet; internal so tests can await it.</summary>
    internal async Task AnnounceAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (NextUnsaid() is { } problem)
            {
                string? reason = null;
                var waited = TimeSpan.Zero;
                var withdrawn = false;
                while (WaitReason() is { } now)
                {
                    reason ??= now;
                    await Delay(WaitSlice, cancellationToken).ConfigureAwait(false);
                    waited += WaitSlice;
                    if (!StillFailing(problem))
                    {
                        withdrawn = true;
                        break;
                    }
                }

                if (withdrawn)
                {
                    _logger.LogInformation(
                        "Checklist file {File} was fixed while its announcement waited ({Reason}) - not said", problem.File, reason);
                    Record(problem, "withdrawn", reason, waited);
                    continue;
                }

                lock (_said)
                {
                    _said[problem.File] = problem.UsingLastGoodCopy;
                }

                Record(problem, "announced", reason, waited);
                await _arbiter.EnqueueAsync(
                    new SpeechRequest(ChecklistFileErrorLine.Text(problem), SpeechPriority.Normal, Tag: Tag), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private void Record(ChecklistFileProblem problem, string outcome, string? reason, TimeSpan waited)
        => _eventLog.Record(Event, new
        {
            file = Path.GetFileName(problem.File),
            checklist = problem.Checklist,
            usingLastGoodCopy = problem.UsingLastGoodCopy,
            isSet = problem.IsSet,
            outcome,
            waitReason = reason,
            waitedMs = (int)waited.TotalMilliseconds,
        });

    /// <summary>Why the line cannot be said right now; null when it can.</summary>
    private string? WaitReason()
        => _checklist?.Busy == true ? "checklist"
            : _mic.IsBorrowed ? "microphone"
            : _foAvailability?.IsAway == true ? "fo-away"
            : null;

    private ChecklistFileProblem? NextUnsaid()
    {
        var problems = _files.FileProblems;
        lock (_said)
        {
            // A file that loads again is forgotten: when it breaks again it is said again.
            foreach (var fixedFile in _said.Keys.Where(file => !problems.Any(p => SameFile(p, file))).ToList())
            {
                _said.Remove(fixedFile);
            }

            return problems.FirstOrDefault(p => !_said.TryGetValue(p.File, out var said) || said != p.UsingLastGoodCopy);
        }
    }

    private bool StillFailing(ChecklistFileProblem problem)
        => _files.FileProblems.Any(p => SameFile(p, problem.File) && p.UsingLastGoodCopy == problem.UsingLastGoodCopy);

    private static bool SameFile(ChecklistFileProblem problem, string file)
        => string.Equals(problem.File, file, StringComparison.OrdinalIgnoreCase);
}
