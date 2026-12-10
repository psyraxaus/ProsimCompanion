using System.Text.RegularExpressions;

namespace ProsimCompanion.Gsx.Menu;

/// <summary>What the app's own jetway trigger wants from GSX's jetway submenu.</summary>
public enum JetwayMenuAction
{
    /// <summary>A removal: pick the "Undock …" entries.</summary>
    Undock,

    /// <summary>A connect: pick the "Dock …" entries.</summary>
    Dock,
}

/// <summary>
/// Remembers, for a few seconds, that the app itself just triggered OperateJetways — so the
/// question catalogue answers GSX's "Operate Jetways" submenu only when the app opened it
/// (EGLL 545L, 2026-12-10 00:32:16Z: the removal trigger opened the submenu ["Undock Door
/// Front Left", "Back"], nobody picked, GSX closed it after 30 s and the jetway stayed until
/// the pushback request). A pilot who opens the same submenu by hand is left alone.
/// Thread-safe.
/// </summary>
public sealed class GsxJetwayMenuExpectation
{
    /// <summary>How long after the trigger the submenu is still the trigger's.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(20);

    /// <summary>How long after a pick a jetway handler event is reported against it.</summary>
    public static readonly TimeSpan HandlerWindow = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private (JetwayMenuAction Action, DateTimeOffset At)? _expected;
    private (JetwayMenuAction Action, DateTimeOffset At)? _lastPick;

    public GsxJetwayMenuExpectation(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>The app is about to send an OperateJetways trigger for this action.</summary>
    public void Expect(JetwayMenuAction action)
    {
        lock (_gate)
        {
            _expected = (action, _time.GetUtcNow());
        }
    }

    /// <summary>The trigger did not go out, or the submenu was handled.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _expected = null;
        }
    }

    /// <summary>The action a submenu shown now belongs to; null when the app sent no trigger
    /// inside <see cref="Window"/>.</summary>
    public JetwayMenuAction? Current
    {
        get
        {
            lock (_gate)
            {
                return _expected is { } expected && _time.GetUtcNow() - expected.At <= Window ? expected.Action : null;
            }
        }
    }

    /// <summary>An entry was picked for this action.</summary>
    public void NotePick(JetwayMenuAction action)
    {
        lock (_gate)
        {
            _lastPick = (action, _time.GetUtcNow());
        }
    }

    /// <summary>The decision text for a GSX handler event that answers the last pick
    /// ("jetwayDisconnected 9 s after the 'Undock' pick"), once; null for any other event or
    /// with no pick inside <see cref="HandlerWindow"/>.</summary>
    public string? HandlerSeen(string handlerEvent)
    {
        lock (_gate)
        {
            if (_lastPick is not { } pick)
            {
                return null;
            }

            var wanted = pick.Action == JetwayMenuAction.Undock ? "jetwayDisconnected" : "jetwayConnected";
            var after = _time.GetUtcNow() - pick.At;
            if (!string.Equals(handlerEvent, wanted, StringComparison.Ordinal) || after > HandlerWindow)
            {
                return null;
            }

            _lastPick = null;
            return $"{wanted} {Math.Max(0, after.TotalSeconds):F0} s after the '{GsxJetwayMenuPicker.Verb(pick.Action)}' pick";
        }
    }
}

/// <summary>
/// Answers GSX's jetway submenu after the app's own OperateJetways trigger: every "Undock …"
/// entry after a removal (every "Dock …" entry after a connect) is picked, one at a time,
/// re-reading the menu after each pick, through the safe-fail intent executor — exact entry
/// text, never an ordinal. A submenu with no such entry is left as it is, and so is one the
/// app did not open.
/// </summary>
public sealed class GsxJetwayMenuPicker
{
    /// <summary>GSX's submenu title ("Operate Jetways"); the main menu's entry is "Operate Jetway".</summary>
    public const string TitlePrefix = "Operate Jetway";

    /// <summary>The decision name of every record this class writes.</summary>
    public const string DecisionName = "jetway menu";

    /// <summary>No stand has more doors on jetways than this; a menu that keeps offering the
    /// same entry must not be picked for ever.</summary>
    public const int MaxPicks = 4;

    private readonly IGsxRemoteApi _api;
    private readonly GsxMenuIntentExecutor _executor;
    private readonly GsxJetwayMenuExpectation _expectation;
    private readonly Action<string, string> _record;
    private readonly TimeSpan _settle;

    /// <param name="record">Writes one decision (name, reason) — the catalogue's own recorder.</param>
    /// <param name="settle">How long GSX gets to show the submenu again after a pick.</param>
    public GsxJetwayMenuPicker(
        IGsxRemoteApi api,
        GsxMenuIntentExecutor executor,
        GsxJetwayMenuExpectation expectation,
        Action<string, string> record,
        TimeSpan? settle = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(expectation);
        ArgumentNullException.ThrowIfNull(record);

        _api = api;
        _executor = executor;
        _expectation = expectation;
        _record = record;
        _settle = settle ?? TimeSpan.FromMilliseconds(800);
    }

    /// <summary>The word an entry for the action starts with.</summary>
    public static string Verb(JetwayMenuAction action) => action == JetwayMenuAction.Undock ? "Undock" : "Dock";

    /// <summary>The first entry of the menu for the action, or null.</summary>
    public static string? EntryFor(Mirror.GsxMenuInfo menu, JetwayMenuAction action)
    {
        ArgumentNullException.ThrowIfNull(menu);
        var verb = Verb(action);
        for (var i = 0; i < menu.Entries.Count; i++)
        {
            var entry = menu.Entries[i].Trim();
            var disabled = i < menu.Disabled.Count && menu.Disabled[i];
            if (!disabled && (entry.Equals(verb, StringComparison.OrdinalIgnoreCase)
                || entry.StartsWith(verb + " ", StringComparison.OrdinalIgnoreCase)))
            {
                return menu.Entries[i];
            }
        }

        return null;
    }

    /// <summary>The submenu was shown. Returns the number of entries picked.</summary>
    public async Task<int> HandleAsync(CancellationToken cancellationToken)
    {
        if (_expectation.Current is not { } action)
        {
            _record(DecisionName, "left for the user (not opened by an app jetway trigger)");
            return 0;
        }

        var picks = 0;
        while (picks < MaxPicks && ShownMenu() is { } menu)
        {
            var entry = EntryFor(menu, action);
            if (entry is null)
            {
                if (picks == 0)
                {
                    _record(DecisionName, $"left as it is — no '{Verb(action)}' entry in [{string.Join(", ", menu.Entries)}]");
                }

                break;
            }

            var result = await _executor.ExecuteAsync(
                new GsxMenuIntent
                {
                    Name = DecisionName,
                    TitlePrefixes = [TitlePrefix],
                    EntryPattern = new Regex("^\\s*" + Regex.Escape(entry.Trim()) + "\\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                    // Done when the menu went away, moved on, or no longer offers this entry
                    // (GSX may show the submenu again with the doors still docked).
                    Verify = m => !m.MenuShown || m.Menu is not { } now
                        || !now.Title.StartsWith(TitlePrefix, StringComparison.InvariantCultureIgnoreCase)
                        || !now.Entries.Contains(entry),
                },
                cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _record(DecisionName, $"{result.Outcome}: {result.Detail}");
                break;
            }

            picks++;
            _expectation.NotePick(action);
            _record(DecisionName, $"picked '{entry.Trim()}'");
            await Task.Delay(_settle, cancellationToken).ConfigureAwait(false);
        }

        if (picks > 0)
        {
            _expectation.Clear();
            if (ShownMenu() is not null)
            {
                // Still on the submenu with nothing left for us: close it, as after any answered question.
                _ = await _api.SendCommandAsync("menu.close", null, cancellationToken).ConfigureAwait(false);
            }
        }

        return picks;
    }

    private Mirror.GsxMenuInfo? ShownMenu()
    {
        var mirror = _api.Mirror;
        return mirror.MenuShown && mirror.Menu is { } menu
            && menu.Title.StartsWith(TitlePrefix, StringComparison.InvariantCultureIgnoreCase)
            ? menu
            : null;
    }
}
