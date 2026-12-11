namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// The one gate for the STANDING listening window - the window of whoever owns recognition
/// when nobody has borrowed the microphone: the idle grammar, a checklist item's answers, a
/// held checklist's resume words (voice lock-out, LGTS 2026-12-12 on rc.16: the checklist
/// opened its next item's window directly on <see cref="IRecognitionWindow"/> while a
/// captain's question held the mic; the question's listen closed it, the release put back
/// the "closed" it had captured between two items, and recognition never listened again).
/// While the mic is borrowed a request is remembered, not applied; the release applies the
/// last one. Nobody but <see cref="MicOwnership"/> itself calls
/// <see cref="IRecognitionWindow.OpenListeningWindow"/> directly.
/// </summary>
public interface IStandingWindow
{
    /// <summary>Opens the standing window with this grammar - now, or at the release of the
    /// current borrow.</summary>
    void OpenStandingWindow(IReadOnlyList<string> grammar);

    /// <summary>Closes the standing window - now, or at the release of the current borrow.</summary>
    void CloseStandingWindow();
}

/// <summary>Resolves the gate: the mic ownership when it is one (production, and every test on
/// the real <see cref="MicOwnership"/>), else the window itself (tests with a mocked mic,
/// where nothing borrows behind the caller).</summary>
public static class StandingWindow
{
    public static IStandingWindow For(IMicOwnership mic, IRecognitionWindow window)
    {
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(window);
        return mic as IStandingWindow ?? new Direct(window);
    }

    private sealed class Direct(IRecognitionWindow window) : IStandingWindow
    {
        public void OpenStandingWindow(IReadOnlyList<string> grammar) => window.OpenListeningWindow(grammar);

        public void CloseStandingWindow() => window.CloseListeningWindow();
    }
}
