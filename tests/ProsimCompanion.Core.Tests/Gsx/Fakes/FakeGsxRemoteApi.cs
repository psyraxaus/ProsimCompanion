using System.Text.Json.Nodes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Mirror;

namespace ProsimCompanion.Core.Tests.Gsx.Fakes;

/// <summary>
/// The one in-memory <see cref="IGsxRemoteApi"/> for tests (2026-12-08; it replaced ten private
/// <c>FakeGsxApi</c> copies — the "one GSX API fake" follow-up of the 2026-11-03 review). A real
/// <see cref="GsxStateMirror"/>, a log of every command sent, and three ways to answer a
/// command, tried in this order: a result queued for the verb (<see cref="Enqueue"/>), the
/// <see cref="OnCommand"/> script, then plain <c>ok</c>. Whatever answers, the hooks added with
/// <see cref="OnVerb"/> run first, so a menu walk can be scripted as "on menu.open, show this
/// menu" without a result of its own.
/// <para>Defaults are the ten copies' behaviour: Ready, every capability advertised, every
/// command answered <c>ok</c>, and setting <see cref="Readiness"/> raises nothing — use
/// <see cref="RaiseReadiness"/> for the event.</para>
/// </summary>
internal sealed class FakeGsxRemoteApi : IGsxRemoteApi
{
    private readonly Dictionary<string, Queue<GsxCommandResult>> _queued = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<JsonObject?>>> _hooks = new(StringComparer.Ordinal);

    public event Action<GsxReadiness>? ReadinessChanged;

    /// <summary>Settable without an event (a state the test starts from). To move the
    /// readiness the way the client does — value, then event — use <see cref="RaiseReadiness"/>.</summary>
    public GsxReadiness Readiness { get; set; } = GsxReadiness.Ready;

    public GsxStateMirror Mirror { get; } = new();

    /// <summary>Every command sent, in order. Lock the list when a test reads it while the
    /// service under test may still be sending.</summary>
    public List<(string Verb, JsonObject? Args)> Commands { get; } = [];

    /// <summary>The script for commands no queued result answers: verb and args in, result
    /// out; null = <c>ok</c>. Runs on the sender's thread, after the <see cref="OnVerb"/> hooks.</summary>
    public Func<string, JsonObject?, GsxCommandResult>? OnCommand { get; set; }

    /// <summary>The capability tokens of the hello. Null (the default) = every token is
    /// advertised; an empty set = none.</summary>
    public ISet<string>? Capabilities { get; set; }

    public bool HasCapability(string token) => Capabilities is null || Capabilities.Contains(token);

    /// <summary>Sets the readiness and raises <see cref="ReadinessChanged"/>, as the client does.</summary>
    public void RaiseReadiness(GsxReadiness readiness)
    {
        Readiness = readiness;
        ReadinessChanged?.Invoke(readiness);
    }

    /// <summary>The verbs sent so far, in order (a copy; safe while the service still sends).</summary>
    public IReadOnlyList<string> SentVerbs
    {
        get
        {
            lock (Commands)
            {
                return [.. Commands.Select(c => c.Verb)];
            }
        }
    }

    /// <summary>The commands sent so far as "verb args-json" lines (args empty when none).</summary>
    public IReadOnlyList<string> SentLines
    {
        get
        {
            lock (Commands)
            {
                return [.. Commands.Select(c => c.Args is null ? c.Verb : $"{c.Verb} {c.Args.ToJsonString()}")];
            }
        }
    }

    /// <summary>How many times <paramref name="verb"/> was sent.</summary>
    public int CountOf(string verb)
    {
        lock (Commands)
        {
            return Commands.Count(c => c.Verb == verb);
        }
    }

    /// <summary>Queues the next answer(s) to <paramref name="verb"/>; once the queue is empty
    /// the verb is answered by <see cref="OnCommand"/> / <c>ok</c> again.</summary>
    public FakeGsxRemoteApi Enqueue(string verb, params GsxCommandResult[] results)
    {
        lock (_queued)
        {
            if (!_queued.TryGetValue(verb, out var queue))
            {
                _queued[verb] = queue = new Queue<GsxCommandResult>();
            }

            foreach (var result in results)
            {
                queue.Enqueue(result);
            }
        }

        return this;
    }

    /// <summary>Queues a failure by code — a server refusal (<c>not_found</c>, <c>disabled</c>,
    /// <c>unknown_verb</c> …) or one the client makes itself (<see cref="Timeout"/>,
    /// <see cref="NotConnected"/>).</summary>
    public FakeGsxRemoteApi EnqueueFailure(string verb, string code)
        => Enqueue(verb, GsxCommandResult.Synthetic(code));

    /// <summary>Runs <paramref name="effect"/> each time <paramref name="verb"/> is sent, before
    /// the command is answered — typically a mirror patch ("on menu.open, show this menu").</summary>
    public FakeGsxRemoteApi OnVerb(string verb, Action<JsonObject?> effect)
    {
        lock (_hooks)
        {
            if (!_hooks.TryGetValue(verb, out var list))
            {
                _hooks[verb] = list = [];
            }

            list.Add(effect);
        }

        return this;
    }

    /// <summary>Applies one state key from a JSON snippet, as a coarse patch does
    /// (<c>Patch("menuShown", "true")</c>); null JSON removes the key.</summary>
    public FakeGsxRemoteApi Patch(string stateEntry, string? json)
    {
        Mirror.ApplyState(stateEntry.TrimStart('/'), json is null ? null : JsonNode.Parse(json));
        return this;
    }

    /// <summary>Applies every top-level member of a JSON object, as a snapshot does.</summary>
    public FakeGsxRemoteApi Snapshot(string json)
    {
        if (JsonNode.Parse(json) is JsonObject root)
        {
            foreach (var (name, value) in root.ToList())
            {
                Mirror.ApplyState(name, value?.DeepClone());
            }
        }

        return this;
    }

    /// <summary>Shows a menu: the <c>menu</c> key, then <c>menuShown</c> true.</summary>
    public FakeGsxRemoteApi ShowMenu(string title, params string[] entries)
    {
        Mirror.ApplyState("menu", new JsonObject
        {
            ["title"] = title,
            ["entries"] = new JsonArray([.. entries.Select(e => JsonValue.Create(e))]),
        });
        Mirror.ApplyState("menuShown", JsonValue.Create(true));
        return this;
    }

    public static GsxCommandResult Ok() => new(true, "ok", null, null);

    /// <summary>The client's own "no result in time" (never a server code).</summary>
    public static GsxCommandResult Timeout() => GsxCommandResult.Synthetic("timeout");

    /// <summary>The client's own "socket not open" (never a server code).</summary>
    public static GsxCommandResult NotConnected() => GsxCommandResult.Synthetic("not_connected");

    public Task<GsxCommandResult> SendCommandAsync(string verb, JsonObject? args, CancellationToken cancellationToken = default)
    {
        lock (Commands)
        {
            Commands.Add((verb, args));
        }

        Action<JsonObject?>[] hooks;
        lock (_hooks)
        {
            hooks = _hooks.TryGetValue(verb, out var list) ? [.. list] : [];
        }

        foreach (var hook in hooks)
        {
            hook(args);
        }

        lock (_queued)
        {
            if (_queued.TryGetValue(verb, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(queue.Dequeue());
            }
        }

        return Task.FromResult(OnCommand?.Invoke(verb, args) ?? Ok());
    }
}
