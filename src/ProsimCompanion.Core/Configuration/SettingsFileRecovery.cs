using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProsimCompanion.Core.Configuration;

/// <summary>What the start did with a settings file that was not valid JSON.</summary>
/// <param name="Error">Where the file is wrong ("line 4, position 23: ...").</param>
/// <param name="CorruptCopyName">The file name of the copy of the bad file, in the same
/// folder; null when the copy could not be made (the bad file is then still in its place).</param>
/// <param name="FromLastGood">True: the settings of the last good start are back. False: the
/// app starts with default settings.</param>
public sealed record SettingsFileRecoveryResult(string Error, string? CorruptCopyName, bool FromLastGood)
{
    /// <summary>One line for the log and for the banner of the web UI.</summary>
    public string Describe()
    {
        var kept = CorruptCopyName is null
            ? "A copy of it could not be made"
            : $"It is kept as {CorruptCopyName}";
        var now = FromLastGood
            ? $"the app started with the settings of the last good start ({SettingsFileRecovery.LastGoodSuffix[1..]})"
            : "the app started with default settings";
        return $"The settings file was not valid JSON ({Error}). {kept}; {now}.";
    }
}

/// <summary>
/// A settings file that is not valid JSON must not stop the app (rc.21 release check R0: a
/// hand edit with a Windows path in one backslash, <c>"C:\Users"</c>, was an unhandled
/// exception in the first read of the start). Runs first in the start, before any reader of
/// the file:
/// <list type="bullet">
/// <item>The bad file is moved to <c>settings.json.corrupt-&lt;utc&gt;.bak</c> beside it - the
/// name the state files use (<see cref="JsonStateFile{T}"/>). Nothing of the pilot is lost.</item>
/// <item>The copy of the last good start (<c>settings.json.last-good.bak</c>) takes its place
/// when there is one and it is valid; else there is no file and each option has its default.</item>
/// </list>
/// <see cref="KeepLastGood"/> writes that copy at each start, after the migration and after
/// the secrets are protected, and after each write of the running app
/// (<see cref="JsonSettingsFile.KeepLastGoodCopy"/>: a save in the web UI), so it never holds
/// a plain secret and it has the last save. At most <see cref="CorruptCopiesKept"/> copies of
/// bad files stay in the folder; the oldest go.
/// </summary>
public static class SettingsFileRecovery
{
    /// <summary>The name part of the copy of the last good start.</summary>
    public const string LastGoodSuffix = ".last-good.bak";

    /// <summary>How many <c>settings.json.corrupt-*.bak</c> files stay in the folder.</summary>
    public const int CorruptCopiesKept = 5;

    /// <summary>Null = the file is absent, empty or valid: nothing was done.</summary>
    public static SettingsFileRecoveryResult? RecoverIfMalformed(string path, Func<DateTime>? utcNow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Malformed(path) is not { } error)
        {
            return null;
        }

        var stamp = (utcNow?.Invoke() ?? DateTime.UtcNow).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var corrupt = $"{path}.corrupt-{stamp}.bak";
        try
        {
            File.Move(path, corrupt, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder cannot be written: the bad file stays, and so does the fault of the start.
            return new SettingsFileRecoveryResult(error, null, false);
        }

        RemoveOldCorruptCopies(path);
        var lastGood = path + LastGoodSuffix;
        var fromLastGood = false;
        try
        {
            if (File.Exists(lastGood) && Malformed(lastGood) is null)
            {
                File.Copy(lastGood, path, overwrite: true);
                fromLastGood = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // no copy back: the app starts with default settings
        }

        return new SettingsFileRecoveryResult(error, Path.GetFileName(corrupt), fromLastGood);
    }

    /// <summary>Keeps the file as it is now as the last good one. Call it when the start has
    /// read, migrated and protected the file. A file that is absent or not valid is not
    /// kept; a copy that cannot be written does not stop the start.</summary>
    /// <returns>True when the copy was written.</returns>
    public static bool KeepLastGood(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            if (!File.Exists(path) || string.IsNullOrWhiteSpace(File.ReadAllText(path)) || Malformed(path) is not null)
            {
                return false;
            }

            var temp = path + LastGoodSuffix + ".tmp";
            File.Copy(path, temp, overwrite: true);
            File.Move(temp, path + LastGoodSuffix, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Keeps the newest <see cref="CorruptCopiesKept"/> copies of bad files. The
    /// time in the name is UTC in a form that sorts, so the order of the names is the order
    /// of the times. A copy that cannot be deleted stays.</summary>
    private static void RemoveOldCorruptCopies(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            var prefix = Path.GetFileName(path) + ".corrupt-";
            var old = Directory.EnumerateFiles(folder, prefix + "*.bak")
                .Where(file => Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                .Skip(CorruptCopiesKept)
                .ToList();
            foreach (var file in old)
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an old copy more in the folder: no reason to stop the start
        }
    }

    /// <summary>Where the file is wrong; null when it is absent, empty or a valid JSON object.</summary>
    private static string? Malformed(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text) is JsonObject ? null : "the top level is not a JSON object";
        }
        catch (JsonException ex)
        {
            // The parser's own text ends with the same position, zero-based, and can have a
            // line end in it: the first sentence is enough beside the position.
            var what = (ex.Message ?? "").Split(" LineNumber:", 2)[0].ReplaceLineEndings(" ").Trim();
            var line = (ex.LineNumber ?? 0) + 1;
            var position = (ex.BytePositionInLine ?? 0) + 1;
            return string.Create(CultureInfo.InvariantCulture, $"line {line}, position {position}: {what}");
        }
    }
}
