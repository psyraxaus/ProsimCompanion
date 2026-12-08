namespace ProsimCompanion.Gsx.Protocol;

/// <summary>
/// Which refused commands deserve a Warning: a verb this client sends that GSX answers with
/// <c>unknown_verb</c> or <c>bad_args</c> (GSX manual 4.1.2 p.281-282 §11) means the protocol
/// moved under us — a verb removed or renamed, or an args shape changed. Reported once per
/// verb and code per GSX session (a new hello starts a new session), so a refusal that
/// repeats on every tick does not flood the log. Every other code is ordinary operation and
/// is never reported here.
/// </summary>
internal sealed class GsxProtocolRefusalLatch
{
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    /// <summary>True for the two codes that point at the protocol, not at the situation.</summary>
    public static bool IsProtocolRefusal(string? code)
        => code is "unknown_verb" or "bad_args";

    /// <summary>True the first time this verb is refused with this code in the session.</summary>
    public bool ShouldWarn(string verb, string? code)
    {
        if (!IsProtocolRefusal(code))
        {
            return false;
        }

        lock (_reported)
        {
            return _reported.Add($"{verb}|{code}");
        }
    }

    /// <summary>A new GSX session (hello): everything may be reported again.</summary>
    public void Reset()
    {
        lock (_reported)
        {
            _reported.Clear();
        }
    }
}
