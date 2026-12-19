using System.Text.RegularExpressions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Localization;

/// <summary>
/// <see cref="EveryIdARazorFileAsksFor_ExistsInEnglish"/> sees an id only when it is the whole
/// text inside <c>T["…"]</c>. A page also builds ids (<c>T["settings.nav.gsx." + section]</c>,
/// <c>T[$"ofp.diversion.reasons.{reason}"]</c>) and passes ids in a field or a table (the rail,
/// the search, the choice lists). rc.20 removed 60 texts from each pack, and a removed text
/// that a built id still asks for shows its id on the page. This guard reads each word of the
/// web project that has the shape of an id and starts with a root of the pack: it must be an
/// id of the English pack, or the start of one (the fixed part of a built id).
/// <see cref="EveryPageFile_HasExactlyTheEnglishIds_AndNoIdTwice"/> then holds for the other
/// six languages.
/// </summary>
public sealed partial class ShippedLanguagePackGuardTests
{
    [Fact]
    public void EveryIdShapedTextOfTheWebProject_IsAnIdOrTheStartOfAnId_InEnglish()
    {
        var ids = English.Strings.Keys.ToList();
        var known = ids.ToHashSet(StringComparer.Ordinal);
        var roots = ids.Select(id => id[..id.IndexOf('.', StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();
        var seen = 0;
        var webRoot = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Web");
        foreach (var file in Directory.EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories)
                     .Concat(Directory.EnumerateFiles(webRoot, "*.cs", SearchOption.AllDirectories))
                     .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                var start = line.TrimStart();
                if (start.StartsWith("//", StringComparison.Ordinal) || start.StartsWith('*') || start.StartsWith("@*", StringComparison.Ordinal))
                {
                    continue; // a comment
                }

                foreach (Match match in IdShapedText().Matches(line))
                {
                    var text = match.Groups["id"].Value;
                    if (!roots.Contains(text[..text.IndexOf('.', StringComparison.Ordinal)]))
                    {
                        continue; // not a text of the pack (a file name, a settings path, an event name)
                    }

                    seen++;
                    var lead = text.EndsWith('.') ? text : text + ".";
                    if (!known.Contains(text) && !ids.Exists(id => id.StartsWith(lead, StringComparison.Ordinal)))
                    {
                        missing.Add($"{Path.GetRelativePath(webRoot, file)}:{lineNumber}: {text}");
                    }
                }
            }
        }

        Assert.True(missing.Count == 0, "The web project names ids (or starts of ids) the en folder does not have:\n" + string.Join('\n', missing));
        Assert.True(seen > 2000, $"Only {seen} id-shaped texts were found: the pattern is wrong, so this test checks nothing.");
    }

    // "a.b", "a.b.c", "a.b." — a quoted word with dots that starts with a small letter.
    [GeneratedRegex("""(?:"|\$")(?<id>[a-z][A-Za-z0-9]*(?:\.[A-Za-z0-9]+)+\.?)(?:"|\{)""")]
    private static partial Regex IdShapedText();
}
