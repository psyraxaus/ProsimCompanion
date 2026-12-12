using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ProsimCompanion.Core.Checklists;

/// <summary>One checklist file that failed to parse on the last (re)load.</summary>
/// <param name="File">The file's full path.</param>
/// <param name="Checklist">The name to say: the checklist (or set) name of the last good copy,
/// else the file name in words ("cockpit-preparation.json" → "Cockpit Preparation").</param>
/// <param name="UsingLastGoodCopy">True when the definition last loaded from the same file is
/// still in use; false when there was none and the checklist is not loaded.</param>
/// <param name="IsSet">True for a file of the <c>sets</c> folder (a whole checklist set).</param>
/// <param name="Message">The parser's message (it carries the line number).</param>
public sealed record ChecklistFileProblem(string File, string Checklist, bool UsingLastGoodCopy, bool IsSet, string Message)
{
    /// <summary>The web banner's text: the parser's message and what the app does meanwhile.</summary>
    public string BannerMessage
        => Message + (UsingLastGoodCopy ? " — using the last good copy" : " — not loaded");
}

/// <summary>The checklist files that failed on the last load, for whoever tells the pilot
/// (the web banner through <see cref="State.ConfigProblemStore"/>, the First Officer's voice).</summary>
public interface IChecklistFileProblems
{
    /// <summary>Raised after every (re)load.</summary>
    event EventHandler? Changed;

    /// <summary>The files that failed to parse on the last (re)load; empty when all loaded.</summary>
    IReadOnlyList<ChecklistFileProblem> FileProblems { get; }
}

/// <summary>
/// Reads the checklist files of one folder and keeps, per file path, the definition it last
/// parsed. A file that fails to parse on a reload keeps that last good copy (LGTS 2026-12-12 on
/// rc.16: the owner edited <c>cockpit-preparation.json</c> in flight, the reload logged "1
/// file(s) failed to parse", the Cockpit Preparation checklist was gone from voice and
/// "Cockpit preparation checklist." got "Say again?" with no hint why). With no earlier copy
/// - broken at the first load - the checklist is not loaded, as before. A fixed file replaces
/// the copy; a deleted file loses it. Not thread-safe: the owner runs one load at a time.
/// </summary>
public sealed class ChecklistFileLoader
{
    private readonly string _folder;
    private readonly string _setsFolder;
    private readonly ILogger _logger;
    private readonly Dictionary<string, ChecklistDefinition> _lastGood = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ChecklistSet> _lastGoodSets = new(StringComparer.OrdinalIgnoreCase);

    public ChecklistFileLoader(string folder, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(logger);
        _folder = folder;
        _setsFolder = Path.Combine(folder, "sets");
        _logger = logger;
    }

    /// <summary>The per-phase folder files (Prosim2FO-compatible, one checklist per file).</summary>
    public List<ChecklistDefinition> LoadDefaultSet(List<ChecklistFileProblem> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var loaded = new List<ChecklistDefinition>();
        try
        {
            if (Directory.Exists(_folder))
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in Directory.EnumerateFiles(_folder, "*.json", SearchOption.TopDirectoryOnly))
                {
                    seen.Add(file);
                    ChecklistDefinition? definition;
                    try
                    {
                        definition = JsonSerializer.Deserialize<ChecklistDefinition>(
                            File.ReadAllText(file), ChecklistDefinition.JsonOptions);
                        if (definition is null || string.IsNullOrWhiteSpace(definition.Checklist))
                        {
                            _logger.LogWarning("Checklist file {File} has no checklist name — skipped", file);
                            _lastGood.Remove(file);
                            continue;
                        }

                        _lastGood[file] = definition;
                    }
                    catch (JsonException ex)
                    {
                        if (_lastGood.TryGetValue(file, out definition))
                        {
                            _logger.LogWarning(
                                "Checklist file {File} failed to parse: {Message} — using the last good copy of \"{Checklist}\"",
                                file, ex.Message, definition.Checklist);
                            problems.Add(new ChecklistFileProblem(file, definition.Checklist, true, false, ex.Message));
                        }
                        else
                        {
                            _logger.LogWarning("Checklist file {File} failed to parse: {Message} — not loaded", file, ex.Message);
                            problems.Add(new ChecklistFileProblem(file, NameFromFile(file), false, false, ex.Message));
                            continue;
                        }
                    }

                    if (loaded.Any(existing => string.Equals(existing.Checklist, definition.Checklist, StringComparison.OrdinalIgnoreCase)))
                    {
                        _logger.LogWarning("Duplicate checklist name '{Name}' in {File} — first wins", definition.Checklist, file);
                        continue;
                    }

                    loaded.Add(definition);
                }

                Forget(_lastGood, seen);
            }
            else
            {
                _logger.LogInformation("Checklist folder {Folder} does not exist — no checklists loaded", _folder);
                _lastGood.Clear();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Checklist folder scan failed");
        }

        loaded.Sort((left, right) =>
        {
            var byOrder = (left.Order ?? int.MaxValue).CompareTo(right.Order ?? int.MaxValue);
            return byOrder != 0 ? byOrder : string.Compare(left.Checklist, right.Checklist, StringComparison.OrdinalIgnoreCase);
        });
        return loaded;
    }

    /// <summary>One set per Prosim2GSX-format file under <c>config/checklists/sets</c> — the
    /// files stay in their native shape so a user's own Prosim2GSX checklist drops straight in.</summary>
    public List<ChecklistSet> LoadSets(List<ChecklistFileProblem> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var sets = new List<ChecklistSet>();
        try
        {
            if (!Directory.Exists(_setsFolder))
            {
                _lastGoodSets.Clear();
                return sets;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(_setsFolder, "*.json", SearchOption.TopDirectoryOnly))
            {
                seen.Add(file);
                ChecklistSet? set;
                try
                {
                    set = Prosim2GsxChecklistSetLoader.Parse(
                        File.ReadAllText(file), Path.GetFileNameWithoutExtension(file), _logger);
                    if (set is null)
                    {
                        _logger.LogWarning("Checklist set file {File} has no sections — skipped", file);
                        _lastGoodSets.Remove(file);
                        continue;
                    }

                    _lastGoodSets[file] = set;
                }
                catch (JsonException ex)
                {
                    if (_lastGoodSets.TryGetValue(file, out set))
                    {
                        _logger.LogWarning(
                            "Checklist set file {File} failed to parse: {Message} — using the last good copy of \"{Set}\"",
                            file, ex.Message, set.Name);
                        problems.Add(new ChecklistFileProblem(file, set.Name, true, true, ex.Message));
                    }
                    else
                    {
                        _logger.LogWarning("Checklist set file {File} failed to parse: {Message} — not loaded", file, ex.Message);
                        problems.Add(new ChecklistFileProblem(file, NameFromFile(file), false, true, ex.Message));
                        continue;
                    }
                }

                if (sets.Any(existing => string.Equals(existing.Name, set.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogWarning("Duplicate checklist set name '{Name}' in {File} — first wins", set.Name, file);
                    continue;
                }

                sets.Add(set);
            }

            Forget(_lastGoodSets, seen);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Checklist sets folder scan failed");
        }

        return sets;
    }

    /// <summary>"cockpit-preparation.json" → "Cockpit Preparation": the name to say for a file
    /// that never parsed.</summary>
    public static string NameFromFile(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var words = Path.GetFileNameWithoutExtension(file)
            .Split(['-', '_', ' ', '.'], StringSplitOptions.RemoveEmptyEntries);
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(string.Join(' ', words).ToLowerInvariant());
    }

    // A deleted file's copy goes with it: the checklist must not come back from memory.
    private static void Forget<T>(Dictionary<string, T> lastGood, HashSet<string> seen)
    {
        foreach (var gone in lastGood.Keys.Where(file => !seen.Contains(file)).ToList())
        {
            lastGood.Remove(gone);
        }
    }
}
