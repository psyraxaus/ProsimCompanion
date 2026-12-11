using System.Globalization;
using ProsimCompanion.Core.Speech;

namespace ProsimCompanion.Core.TechLog;

/// <summary>
/// "Is this defect already open?" (LGTS 2026-12-12 on rc.16: the walkaround drew "right
/// navigation light unserviceable" and raised a second CAT C entry, def-20261211230448229,
/// seven minutes after the FO had briefed the same open item raised at EFHK the day before).
/// Pure. Two defects are the same when their titles are - case and spacing aside - or when
/// both sources name the same origin ("walkaround:nav-light-us", "fromAbnormal:..."); a plain
/// source ("manual", "randomWear") names no origin and never matches.
/// </summary>
public static class TechLogDuplicates
{
    private static readonly string[] Months =
    [
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
    ];

    /// <summary>The open defect a raise of this title from this source would double; null when none.</summary>
    public static TechLogDefect? Match(IEnumerable<TechLogDefect> open, string? title, string? source)
    {
        ArgumentNullException.ThrowIfNull(open);
        var wantedTitle = NormalizeTitle(title);
        var wantedSource = NamesAnOrigin(source) ? source!.Trim() : null;
        if (wantedTitle.Length == 0 && wantedSource is null)
        {
            return null;
        }

        foreach (var defect in open)
        {
            if (!defect.IsOpen)
            {
                continue;
            }

            if (wantedTitle.Length > 0 && NormalizeTitle(defect.Title) == wantedTitle)
            {
                return defect;
            }

            if (wantedSource is not null && string.Equals(defect.Source?.Trim(), wantedSource, StringComparison.OrdinalIgnoreCase))
            {
                return defect;
            }
        }

        return null;
    }

    /// <summary>Lower case, one space between words, no outer space.</summary>
    public static string NormalizeTitle(string? title)
        => string.IsNullOrWhiteSpace(title)
            ? ""
            : string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static bool NamesAnOrigin(string? source)
        => !string.IsNullOrWhiteSpace(source) && source.Contains(':', StringComparison.Ordinal);

    /// <summary>"due the twenty-first of December" for a yyyy-MM-dd due date; null when the
    /// defect has none (or it does not parse). The month is always said: the speaker has no
    /// clock here, and "the twenty-first" alone is wrong across a month end.</summary>
    public static string? DuePhrase(string? dueDate)
        => DateOnly.TryParseExact(dueDate?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due)
            ? $"due the {NumberWords.Ordinal(due.Day)} of {Months[due.Month - 1]}"
            : null;
}
