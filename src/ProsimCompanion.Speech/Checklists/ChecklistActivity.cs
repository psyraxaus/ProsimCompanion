namespace ProsimCompanion.Speech.Checklists;

/// <summary>
/// Whether a spoken checklist is running right now - the one fact the app-started dialogues
/// need to stay out of its way (voice lock-out, LGTS 2026-12-12 on rc.16: the wrong-frequency
/// question was voiced between two Cockpit Preparation items). The checklist engine attaches
/// its own state; with no engine (tests, speech pillar off) nothing is ever busy. A held
/// checklist ("hold the checklist", "standby") is not busy: the captain parked it.
/// </summary>
public sealed class ChecklistActivity
{
    private volatile Func<bool>? _busy;

    /// <summary>True while a spoken checklist runs: an item is being read, awaits its answer,
    /// or the FO is between two items. False while it is held, and with none running.</summary>
    public bool Busy
    {
        get
        {
            try
            {
                return _busy?.Invoke() ?? false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <summary>The checklist engine's state; the last one attached wins.</summary>
    public void Attach(Func<bool> busy)
    {
        ArgumentNullException.ThrowIfNull(busy);
        _busy = busy;
    }
}
