using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Web.Settings;

/// <summary>
/// The Setup page's own rules (candidate C3). Per-property trims (host, SDK path, DFD path,
/// the wake rows) are on the properties; this is what is left. The move of the old
/// <c>briefing.llmWakeOnLan</c> block into the list is done by settings version 5.
/// </summary>
public static class SetupPageRules
{
    /// <summary>A MAC with its separators and spaces removed, for comparing two spellings.</summary>
    public static string NormalizeMac(string mac)
    {
        ArgumentNullException.ThrowIfNull(mac);
        return mac.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).Trim();
    }
}
