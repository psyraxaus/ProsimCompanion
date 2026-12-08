using System.Reflection;
using System.Runtime.CompilerServices;
using ProsimCompanion.Core.State;
using Xunit;

namespace ProsimCompanion.Core.Tests.State;

/// <summary>
/// Guard for <see cref="GsxDiagnosticsStore.Update(GsxDiagnosticsSnapshot)"/> (2026-12-08): the
/// GSX layer replaces the mirror-derived part of the snapshot on every GSX state update, and
/// every property a FEATURE pushes must be carried over by hand. <c>SimbriefReload</c> was not
/// (2026-10-11 … 2026-12-08), so the "SimBrief reload: …" line and issue #174's note vanished
/// with the next patch. The test sets every property, publishes a mirror update, and requires
/// each property that is not in the explicit mirror-derived list to have survived — a new
/// feature row that is forgotten in the carry-over list fails here by name.
/// </summary>
public sealed class GsxDiagnosticsStoreCarryOverTests
{
    /// <summary>What the mirror publish itself supplies (GsxBootstrapService.PublishDiagnostics):
    /// these are REPLACED by an update, by design. Everything else is a feature's.</summary>
    private static readonly HashSet<string> MirrorDerived = new(StringComparer.Ordinal)
    {
        nameof(GsxDiagnosticsSnapshot.Readiness),
        nameof(GsxDiagnosticsSnapshot.Capabilities),
        nameof(GsxDiagnosticsSnapshot.AirportIcao),
        nameof(GsxDiagnosticsSnapshot.GateContextKey),
        nameof(GsxDiagnosticsSnapshot.StartupSid),
        nameof(GsxDiagnosticsSnapshot.MenuShown),
        nameof(GsxDiagnosticsSnapshot.MenuTitle),
        nameof(GsxDiagnosticsSnapshot.MenuEntries),
        nameof(GsxDiagnosticsSnapshot.Services),
        nameof(GsxDiagnosticsSnapshot.AutomationPhase),
        nameof(GsxDiagnosticsSnapshot.MenuDisabled),
        nameof(GsxDiagnosticsSnapshot.GateRequest),
    };

    private static IEnumerable<PropertyInfo> SnapshotProperties()
        => typeof(GsxDiagnosticsSnapshot)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0);

    /// <summary>A value that is not the property's default, whatever its type: true, a
    /// non-empty text, a one-element list, or an instance of the view record.</summary>
    private static object Sentinel(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(bool))
        {
            return true;
        }

        if (underlying == typeof(string))
        {
            return "sentinel";
        }

        if (underlying.IsGenericType && underlying.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            var element = underlying.GetGenericArguments()[0];
            var array = Array.CreateInstance(element, 1);
            array.SetValue(Sentinel(element), 0);
            return array;
        }

        Assert.True(underlying.IsClass, $"add a sentinel for the type {underlying.Name}");
        return RuntimeHelpers.GetUninitializedObject(underlying);
    }

    private static GsxDiagnosticsSnapshot Filled(out Dictionary<string, object> sentinels)
    {
        // A copy of Empty with every property set to its own sentinel.
        var snapshot = GsxDiagnosticsSnapshot.Empty with { };
        sentinels = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in SnapshotProperties())
        {
            var value = Sentinel(property.PropertyType);
            property.SetValue(snapshot, value);
            sentinels[property.Name] = value;
        }

        return snapshot;
    }

    [Fact]
    public void AMirrorUpdate_KeepsEveryFeaturePushedProperty()
    {
        var store = new GsxDiagnosticsStore();
        var filled = Filled(out var sentinels);
        store.Update(_ => filled);

        store.Update(GsxDiagnosticsSnapshot.Empty); // what GsxBootstrapService publishes on a GSX patch

        var after = store.Snapshot();
        var lost = SnapshotProperties()
            .Where(p => !MirrorDerived.Contains(p.Name))
            .Where(p => !Equals(p.GetValue(after), sentinels[p.Name]))
            .Select(p => p.Name)
            .ToList();

        Assert.True(
            lost.Count == 0,
            $"GsxDiagnosticsStore.Update(GsxDiagnosticsSnapshot) does not carry over: {string.Join(", ", lost)}. "
            + "Add '<Property> = current.<Property>' to its list — or, if the mirror publish supplies the property, name it in MirrorDerived here.");
    }

    [Fact]
    public void AMirrorUpdate_ReplacesTheMirrorDerivedProperties()
    {
        var store = new GsxDiagnosticsStore();
        var filled = Filled(out var sentinels);
        store.Update(_ => filled);

        store.Update(GsxDiagnosticsSnapshot.Empty);

        var after = store.Snapshot();
        var kept = SnapshotProperties()
            .Where(p => MirrorDerived.Contains(p.Name))
            .Where(p => Equals(p.GetValue(after), sentinels[p.Name]))
            .Select(p => p.Name)
            .ToList();
        Assert.True(kept.Count == 0, $"listed as mirror-derived but carried over: {string.Join(", ", kept)}");
    }

    [Fact]
    public void TheMirrorDerivedList_NamesOnlyRealProperties()
    {
        var names = SnapshotProperties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(MirrorDerived.Where(name => !names.Contains(name)));
        Assert.Equal(25, names.Count); // a new property: decide above whose it is, then raise this
    }

    [Fact]
    public void TheSimbriefReloadVerdict_SurvivesAGsxUpdate()
    {
        // The case that was lost: the reload service reports, then GSX patches its state.
        var store = new GsxDiagnosticsStore();
        var verdict = new GsxSimbriefReloadView(DateTimeOffset.UtcNow, "NotPerformed", "This GSX version shows no SimBrief row", RowMissing: true);
        store.UpdateSimbriefReload(verdict);

        store.Update(GsxDiagnosticsSnapshot.Empty with { Readiness = "Ready", MenuShown = true });

        Assert.Same(verdict, store.Snapshot().SimbriefReload);
        Assert.Equal("Ready", store.Snapshot().Readiness);
    }
}
