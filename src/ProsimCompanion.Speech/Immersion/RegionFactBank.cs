using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Speech.Immersion;

/// <summary>
/// The curated offline facts (issue #122), file-backed by <c>region-facts.json</c> in the USER
/// config tree (ADR-0007: seeded from <c>{app}\config</c>, user edits kept) on the
/// <see cref="UserConfigFileBank{T}"/> contract. Format: a flat object of string arrays keyed by
/// the region key the atlas yields — the ISO 3166-1 alpha-2 country code ("FR", "GB") or
/// <c>sea:&lt;name&gt;</c> for open water ("sea:North Sea"). Keys starting with "_" are
/// comments. A missing or unparseable file means no curated tier: the model tier (when up)
/// still speaks, and the problem is reported on the web UI once.
/// <para>Extra packs (2026-12-05): every <c>*.json</c> in the folder <c>region-facts.d</c>
/// beside the file, same format, is merged after it in file-name order — facts for a region
/// are appended, a fact already there (trimmed, case ignored) is dropped. The owner adds
/// sourced packs there without touching <c>region-facts.json</c>, which so stays "not
/// user-edited" and keeps receiving shipped updates from the ADR-0007 seeder. The folder is
/// optional and never seeded; a bad pack is reported with its file name and the others load.</para>
/// </summary>
public sealed class RegionFactBank : UserConfigFileBank<Dictionary<string, string[]>>
{
    public const string FileName = "region-facts.json";

    /// <summary>The optional folder of extra packs, beside <see cref="FileName"/>.</summary>
    public const string PacksFolderName = "region-facts.d";

    private readonly ILogger<RegionFactBank> _logger;
    private readonly Core.State.ConfigProblemStore? _problems;
    private readonly object _mergeGate = new();
    private Dictionary<string, string[]> _merged = Empty();
    private bool _mainChanged = true;
    private string? _mainProblem;
    private string? _packStamp;
    private bool _packProblemsReported;

    public RegionFactBank(string configDirectory, ILogger<RegionFactBank> logger, Core.State.ConfigProblemStore? problems = null)
        : base(Path.Combine(configDirectory ?? throw new ArgumentNullException(nameof(configDirectory)), FileName), Core.State.ConfigAreas.RegionFacts, logger, problems, Empty())
    {
        _logger = logger;
        _problems = problems;
        PacksDirectory = Path.Combine(configDirectory, PacksFolderName);
    }

    /// <summary>Where the extra packs live (the folder need not exist).</summary>
    public string PacksDirectory { get; }

    /// <summary>The facts on file for a region key — the main file's, then the packs';
    /// empty when there are none.</summary>
    public IReadOnlyList<string> FactsFor(string regionKey)
    {
        if (string.IsNullOrWhiteSpace(regionKey))
        {
            return [];
        }

        return Merged.TryGetValue(regionKey, out var facts) ? facts : [];
    }

    /// <summary>How many regions the file and the packs cover together (for the log line and
    /// the settings hint).</summary>
    public int RegionCount => Merged.Count;

    protected override (Dictionary<string, string[]> Value, IReadOnlyList<string> Problems) Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, JsonConfigText.DocumentOptions);
            _mainProblem = null;
            return (Parse(document.RootElement), []);
        }
        catch (JsonException ex)
        {
            // Kept so a pack reload can put the main file's problem back after it cleared the area.
            _mainProblem = ex.Message;
            throw;
        }
    }

    /// <summary>An unreadable file yields no curated facts — not the last good set.</summary>
    protected override Dictionary<string, string[]> OnUnreadable(Dictionary<string, string[]> lastGood)
    {
        _mainProblem ??= "unreadable";
        _mainChanged = true;
        return Empty();
    }

    protected override void OnAbsent()
    {
        _mainProblem = null;
        _mainChanged = true;
    }

    protected override void OnLoaded(Dictionary<string, string[]> value)
    {
        _mainChanged = true;
        _logger.LogInformation("{File} loaded: {Regions} regions, {Facts} facts", FileName, value.Count, value.Values.Sum(f => f.Length));
    }

    private static Dictionary<string, string[]> Empty() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The main file with the packs merged in, rebuilt when the main file was
    /// re-read or the pack folder's stamp (names, write times, sizes) moved — the same
    /// "look at the write time on the next access" rule as the base class, no watcher.</summary>
    private Dictionary<string, string[]> Merged
    {
        get
        {
            lock (_mergeGate)
            {
                var main = Current; // may re-read the main file; the hooks above then set _mainChanged
                var packs = PackFiles();
                var stamp = Stamp(packs);
                if (!_mainChanged && string.Equals(stamp, _packStamp, StringComparison.Ordinal))
                {
                    return _merged;
                }

                var packsMoved = !string.Equals(stamp, _packStamp, StringComparison.Ordinal);
                _mainChanged = false;
                _packStamp = stamp;
                _merged = Merge(main, packs, packsMoved);
                return _merged;
            }
        }
    }

    private Dictionary<string, string[]> Merge(Dictionary<string, string[]> main, List<FileInfo> packs, bool packsMoved)
    {
        // The base class clears the whole area on a clean main load; a pack reload must clear
        // it too (a fixed pack's problem has to go) and then put the main file's problem back.
        if (packsMoved && _packProblemsReported)
        {
            _problems?.ClearArea(Core.State.ConfigAreas.RegionFacts);
            if (_mainProblem is not null)
            {
                _problems?.Report(Core.State.ConfigAreas.RegionFacts, FilePath, _mainProblem);
            }
        }

        _packProblemsReported = false;
        if (packs.Count == 0)
        {
            return main;
        }

        var merged = Empty();
        foreach (var (region, facts) in main)
        {
            merged[region] = facts;
        }

        foreach (var pack in packs)
        {
            var name = pack.Name.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(pack.FullName), JsonConfigText.DocumentOptions);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("the pack is not a JSON object of string arrays");
                }

                var parsed = Parse(document.RootElement);
                var added = 0;
                foreach (var (region, facts) in parsed)
                {
                    added += Append(merged, region, facts);
                }

                _logger.LogInformation(
                    "{Folder}\\{File} loaded: {Regions} regions, {Facts} facts ({Added} new)",
                    PacksFolderName, name, parsed.Count, parsed.Values.Sum(f => f.Length), added);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "{Folder}\\{File} unreadable — the pack is skipped", PacksFolderName, name);
                _problems?.Report(Core.State.ConfigAreas.RegionFacts, pack.FullName, ex.Message);
                _packProblemsReported = true;
            }
        }

        _logger.LogInformation(
            "Region facts in all: {Regions} regions, {Facts} facts ({File} + {Packs} pack file(s))",
            merged.Count, merged.Values.Sum(f => f.Length), FileName, packs.Count);
        return merged;
    }

    /// <summary>Appends the facts the region does not have yet (trimmed, case ignored);
    /// returns how many were new.</summary>
    private static int Append(Dictionary<string, string[]> merged, string region, string[] facts)
    {
        var list = merged.TryGetValue(region, out var existing) ? new List<string>(existing) : [];
        var seen = new HashSet<string>(list.Select(f => f.Trim()), StringComparer.OrdinalIgnoreCase);
        var before = list.Count;
        foreach (var fact in facts)
        {
            if (seen.Add(fact.Trim()))
            {
                list.Add(fact);
            }
        }

        if (list.Count > 0)
        {
            merged[region] = [.. list];
        }

        return list.Count - before;
    }

    /// <summary>The pack files in file-name order; none when the folder is absent or cannot
    /// be listed (an optional folder is silent).</summary>
    private List<FileInfo> PackFiles()
    {
        try
        {
            var folder = new DirectoryInfo(PacksDirectory);
            if (!folder.Exists)
            {
                return [];
            }

            // "*.json" also matches ".jsonx" on Windows (the three-character extension rule).
            return [.. folder.EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                .Where(f => string.Equals(f.Extension, ".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Names, write times and sizes: a pack added, removed or changed moves it.</summary>
    private static string Stamp(List<FileInfo> packs)
    {
        var stamp = new StringBuilder();
        foreach (var pack in packs)
        {
            stamp.Append(pack.Name).Append('|')
                .Append(pack.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(pack.Length.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return stamp.ToString();
    }

    /// <summary>The flat-object parse, public for the tests: every string-array property
    /// whose name does not start with "_", blank entries dropped.</summary>
    public static Dictionary<string, string[]> Parse(JsonElement root)
    {
        var facts = Empty();
        if (root.ValueKind != JsonValueKind.Object)
        {
            return facts;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.StartsWith('_') || property.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var list = property.Value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!.Trim())
                .Where(text => text.Length > 0)
                .ToArray();
            if (list.Length > 0)
            {
                facts[property.Name.Trim()] = list;
            }
        }

        return facts;
    }
}
