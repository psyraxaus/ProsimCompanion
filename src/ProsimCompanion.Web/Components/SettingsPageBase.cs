using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;

namespace ProsimCompanion.Web.Components;

/// <summary>
/// Base for settings pages (campaign #84): a page declares one draft per option section it
/// edits and binds its inputs straight to the clones. Dirty tracking, the atomic diff save,
/// the DirtyBar messaging and the saved-message timer live here once — the per-page
/// LoadDraft/Snapshot/Save triples and hand-written JSON keys are gone. Extends the store
/// observer base (#86) so a settings page that also renders live state declares watches the
/// same way every other page does.
/// </summary>
public abstract class SettingsPageBase : StoreObserverComponent
{
    private readonly List<OptionsDraft> _drafts = [];
    private Timer? _savedMessageTimer;
    private bool _validityReset;

    [Inject]
    protected SettingsWriter Writer { get; set; } = default!;

    /// <summary>The bar's two sentences (ADR-0014). Private on purpose: every page injects
    /// its own <c>T</c>, and a protected member of the same name would shadow it.</summary>
    [Inject]
    private IStringLocalizer BarText { get; set; } = default!;

    /// <summary>The layout's tally of fields whose value can never work (option 2,
    /// 2026-10-13). Null outside <see cref="SettingsLayout"/>, where nothing blocks.</summary>
    [CascadingParameter]
    protected FieldValidity? Validity { get; set; }

    protected string? BarMessage { get; private set; }

    protected DirtyBar.MessageTone BarTone { get; private set; } = DirtyBar.MessageTone.Unsaved;

    protected bool IsDirty => _drafts.Any(d => d.IsDirty);

    protected bool BarVisible => IsDirty || BarMessage is not null;

    /// <summary>False while any field on the page is red. The DirtyBar greys its own Save
    /// from the same tally; this copy guards a stale click.</summary>
    protected bool CanSave => (Validity?.BlockingCount ?? 0) == 0;

    /// <summary>Resets the cascaded validity tally once it arrives: it lives in the layout,
    /// which outlives the page, and the fields of this page are about to report afresh. Done
    /// here rather than in OnInitialized because pages override that without calling base.</summary>
    public override async Task SetParametersAsync(ParameterView parameters)
    {
        await base.SetParametersAsync(parameters).ConfigureAwait(true);
        if (!_validityReset && Validity is not null)
        {
            Validity.Reset();
            _validityReset = true;
        }
    }

    /// <summary>Creates and registers this page's editable clone of one option section.
    /// Call once per section from <c>OnInitialized</c>.</summary>
    protected OptionsDraft<TOptions> Draft<TOptions>(IOptionsMonitor<TOptions> monitor)
        where TOptions : class, IOptionSection, new()
        => Draft(monitor, afterLoad: null);

    /// <summary>As <see cref="Draft{TOptions}(IOptionsMonitor{TOptions})"/>, with a rule that
    /// tidies the clone each time it is loaded (the open and each discard). The page must not
    /// change a draft in <c>OnInitialized</c> itself: that is an edit, and the page opens with
    /// "unsaved changes" (rc.21, DM; guard: SettingsPageOpenNotDirtyRc21Tests).</summary>
    protected OptionsDraft<TOptions> Draft<TOptions>(IOptionsMonitor<TOptions> monitor, Action<TOptions>? afterLoad)
        where TOptions : class, IOptionSection, new()
    {
        ArgumentNullException.ThrowIfNull(monitor);
        var draft = new OptionsDraft<TOptions>(() => monitor.CurrentValue, afterLoad);
        // An OptionField writes into the clone and raises this (C3); the page re-renders its
        // DirtyBar and the dependent fields, as @bind made it do when every field was its own.
        draft.Edited += StateHasChanged;
        _drafts.Add(draft);
        return draft;
    }

    /// <summary>Persists every dirty draft in one atomic settings-file write.</summary>
    protected void Save()
    {
        // The button is grey while a field is red; this guard covers a stale click.
        if (!CanSave)
        {
            return;
        }

        try
        {
            // The declared normalisation first (trims, case folds — one rule per property,
            // C3), then whatever the page still has to say (a coupling between two properties,
            // a list to prune); the diff decides what changed after both.
            foreach (var draft in _drafts)
            {
                draft.Normalize();
            }

            OnBeforeSave();
            Writer.Save(_drafts);
            OnAfterSave();
            BarMessage = BarText["fields.dirtyBar.saved"];
            BarTone = DirtyBar.MessageTone.Info;
            _savedMessageTimer?.Dispose();
            _savedMessageTimer = new Timer(_ => _ = InvokeAsync(() =>
            {
                BarMessage = null;
                BarTone = DirtyBar.MessageTone.Unsaved;
                StateHasChanged();
            }), null, TimeSpan.FromSeconds(1.5), Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BarMessage = BarText["fields.dirtyBar.saveFailed", ex.Message];
            BarTone = DirtyBar.MessageTone.Error;
        }
    }

    /// <summary>Discards edits on every draft and clears the bar.</summary>
    protected void Discard()
    {
        foreach (var draft in _drafts)
        {
            draft.Reload();
        }

        BarMessage = null;
        BarTone = DirtyBar.MessageTone.Unsaved;
        // The reloaded values are the saved ones, which never block; fields off screen would
        // otherwise keep their red entry.
        Validity?.Reset();
        OnDiscarded();
    }

    /// <summary>What the page itself still has to do before the diff decides what changed,
    /// AFTER every draft's declared normalisation ran: a rule between two properties (the FO
    /// voice filling its provider's fallback), a legacy blanking, a list to prune. Per-property
    /// trims and case folds belong on the property's <see cref="OptionFieldAttribute"/>, not here.</summary>
    protected virtual void OnBeforeSave()
    {
    }

    /// <summary>Page-specific follow-up after a successful save (e.g. mirroring the gsx block
    /// into the active aircraft profile).</summary>
    protected virtual void OnAfterSave()
    {
    }

    /// <summary>Re-derive page-local view state after a discard reload.</summary>
    protected virtual void OnDiscarded()
    {
    }

    public override void Dispose()
    {
        _savedMessageTimer?.Dispose();
        base.Dispose();
    }
}
