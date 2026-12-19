using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Core.State;

/// <summary>
/// Reads the model list of a language-model server for the settings page (rc.20, B5): the
/// page shows the model as a list to pick from, so a model name is not typed wrong. The read
/// uses the settings it is given, not the saved ones: the pilot changes the address on the
/// page and reads the list before the save.
/// </summary>
public interface ILlmModelList
{
    /// <summary>Asks the server named in <paramref name="settings"/> for its models. Never
    /// throws for a server that is off, slow or has no list: the result carries the reason.</summary>
    Task<LlmModelListing> ListAsync(BriefingOptions settings, CancellationToken cancellationToken);
}

/// <summary>The models a server lists, or why there is no list.</summary>
/// <param name="Models">The model names, as the server gives them. Empty with an error.</param>
/// <param name="Error">Null for a read that worked; else the reason, for the page to show.</param>
public sealed record LlmModelListing(IReadOnlyList<string> Models, string? Error);

/// <summary>The one rule that says "the server has this model" (start-up model check of
/// rc.19, and the model list of the settings page).</summary>
public static class LlmModelNames
{
    /// <summary>The name in <paramref name="served"/> that <paramref name="configured"/>
    /// means, or null. Case is ignored, and a name without a tag matches the server's
    /// <c>:latest</c> (Ollama's own rule).</summary>
    public static string? Match(string configured, IReadOnlyList<string> served)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(served);
        var wanted = configured.Trim();
        if (wanted.Length == 0)
        {
            return null;
        }

        foreach (var name in served)
        {
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, wanted + ":latest", StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>True when the server lists <paramref name="configured"/>.</summary>
    public static bool IsServed(string configured, IReadOnlyList<string> served) => Match(configured, served) is not null;
}
