using ProsimCompanion.Core.State;

namespace ProsimCompanion.Web.Settings;

/// <summary>
/// The lines of the model list on the Language Model page (rc.20, B5). The pilot picks the
/// model from what the server has, so a name is not typed wrong (owner's server, 2026-12-18:
/// a server that does not know the name answers with another model and says nothing).
/// <para>
/// A model that is in the settings and not on the server is not lost: it has its own line
/// with a mark, and the page shows a warning. The last line lets the pilot type a name, for
/// a server that has no list or a model that is not loaded yet.
/// </para>
/// </summary>
public static class LlmModelPicker
{
    /// <summary>The value of the line "Type a name…". No server gives this name. Plain
    /// printable characters only: a browser removes a control character from an option's
    /// value, and the page then reads the line as a model name (seen on the running app,
    /// 2026-12-19).</summary>
    public const string TypeAName = "::type-a-name::";

    /// <summary>The lines of the list: "Pick a model" (only with no model set), the set model
    /// when the server does not have it, the server's models in A to Z order, "Type a name…".</summary>
    /// <param name="configured">The model name in the settings; can be empty.</param>
    /// <param name="served">The model names of the server.</param>
    /// <param name="pickText">The text of the empty line.</param>
    /// <param name="notServedText">The text for a model the server does not have; <c>{0}</c> is its name.</param>
    /// <param name="typeText">The text of the last line.</param>
    public static IReadOnlyList<(string Value, string Label)> Lines(
        string configured, IReadOnlyList<string> served, string pickText, string notServedText, string typeText)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(served);
        var lines = new List<(string Value, string Label)>();
        var set = configured.Trim();
        if (set.Length == 0)
        {
            lines.Add(("", pickText));
        }
        else if (LlmModelNames.Match(set, served) is null)
        {
            lines.Add((set, string.Format(System.Globalization.CultureInfo.InvariantCulture, notServedText, set)));
        }

        foreach (var name in served.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add((name, name));
        }

        lines.Add((TypeAName, typeText));
        return lines;
    }

    /// <summary>The line that shows as picked: the server's own spelling of the set model
    /// ("qwen4" in the settings shows the line "qwen4:latest"), else the set name. The
    /// settings are not changed by this: nothing is written until the pilot picks a line.</summary>
    public static string Picked(string configured, IReadOnlyList<string> served)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(served);
        var set = configured.Trim();
        return LlmModelNames.Match(set, served) ?? set;
    }

    /// <summary>True when a model is set and the server's list (not empty) does not have it.</summary>
    public static bool IsMissing(string configured, IReadOnlyList<string> served)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(served);
        return configured.Trim().Length > 0 && served.Count > 0 && LlmModelNames.Match(configured, served) is null;
    }
}
