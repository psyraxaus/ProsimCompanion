using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// Non-generic view of a page draft so <see cref="SettingsWriter"/> can save a mixed set of
/// sections in one atomic file write.
/// </summary>
public abstract class OptionsDraft
{
    /// <summary>True when the draft differs from the values it was loaded from.</summary>
    public abstract bool IsDirty { get; }

    /// <summary>Raised after a field component wrote into the draft (candidate C3): the page
    /// re-renders the DirtyBar and the dependent fields, as <c>@bind</c> made it do
    /// implicitly when the page's own markup held every field.</summary>
    public event Action? Edited;

    /// <summary>Discards edits: re-clones the draft from the live options and re-baselines.</summary>
    public abstract void Reload();

    /// <summary>Applies every described property's save-time normalisation
    /// (<see cref="OptionFieldNormalizer"/>) — the trims and case folds the pages' own
    /// <c>OnBeforeSave</c> overrides used to spell out one line per property.</summary>
    public abstract void Normalize();

    /// <summary>Tells the page a field wrote into the draft.</summary>
    public void MarkEdited() => Edited?.Invoke();

    internal abstract string Section { get; }

    internal abstract JsonObject SerializeDraft();

    internal abstract JsonObject Baseline { get; }

    internal abstract void Rebaseline(JsonObject serialized);
}

/// <summary>
/// An editable clone of one option section for a settings page (campaign #84). The page binds
/// its inputs straight to <see cref="Value"/>'s properties; dirty tracking and persistence are
/// JSON diffs against the load-time baseline, so a save writes exactly the keys the user
/// changed — keys co-owned by services (e.g. <c>gsx.fuelFobSaved</c>) and hand edits made while
/// the page was open are never clobbered, and there are no hand-written key strings anywhere.
/// </summary>
public sealed class OptionsDraft<TOptions> : OptionsDraft, IOptionsDraft<TOptions>
    where TOptions : class, IOptionSection, new()
{
    private readonly Func<TOptions> _current;
    private readonly Action<TOptions>? _afterLoad;
    private JsonObject _baseline = [];

    public OptionsDraft(Func<TOptions> current)
        : this(current, afterLoad: null)
    {
    }

    /// <summary>A draft whose clone is tidied each time it is loaded (the first load and each
    /// <see cref="Reload"/>), before the baseline is taken. rc.21, DM: the Audio page tidied
    /// the names of its mapping dictionary after the load, so with a settings file whose names
    /// were not in that form the page showed "unsaved changes" with no edit. What
    /// <paramref name="afterLoad"/> changes is a view of the file, not an edit: it is saved
    /// only together with an edit of that same value.</summary>
    public OptionsDraft(Func<TOptions> current, Action<TOptions>? afterLoad)
    {
        ArgumentNullException.ThrowIfNull(current);
        _current = current;
        _afterLoad = afterLoad;
        Value = Clone(out _baseline);
    }

    /// <summary>The editable clone. Mutating it never touches the live bound options; only
    /// <see cref="SettingsWriter.Save"/> persists.</summary>
    public TOptions Value { get; private set; }

    /// <summary>The section's out-of-the-box values (a fresh instance — every option class
    /// carries its defaults as property initializers). Settings pages show them beside the
    /// numeric fields and reset to them (ADR-0010).</summary>
    public TOptions Defaults { get; } = new();

    public override bool IsDirty => !JsonNode.DeepEquals(SerializeDraft(), _baseline);

    public override void Reload() => Value = Clone(out _baseline);

    public override void Normalize() => OptionFieldNormalizer.Apply(Value);

    internal override string Section => TOptions.SectionName;

    internal override JsonObject SerializeDraft()
        => JsonSerializer.SerializeToNode(Value, SettingsJson.DraftOptions) as JsonObject ?? [];

    internal override JsonObject Baseline => _baseline;

    internal override void Rebaseline(JsonObject serialized) => _baseline = serialized;

    private TOptions Clone(out JsonObject baseline)
    {
        baseline = JsonSerializer.SerializeToNode(_current(), SettingsJson.DraftOptions) as JsonObject ?? [];
        var value = baseline.Deserialize<TOptions>(SettingsJson.DraftOptions)
            ?? throw new InvalidOperationException(
                $"Options type {typeof(TOptions).Name} did not survive a JSON round-trip.");
        if (_afterLoad is not null)
        {
            _afterLoad(value);
            baseline = JsonSerializer.SerializeToNode(value, SettingsJson.DraftOptions) as JsonObject ?? [];
        }

        return value;
    }
}
