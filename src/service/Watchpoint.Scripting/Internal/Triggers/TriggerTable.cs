using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Hooks;

namespace Watchpoint.Scripting.Internal.Triggers;

/// <summary>What the scripts that run on this node listen to (SCR §8). It stays while the script host restarts: what happens then waits for it.</summary>
internal sealed class TriggerTable(ScriptSchemas schemas, ILogger<TriggerTable> logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, IReadOnlyList<Listener>> _scripts = [];
    private readonly Dictionary<Guid, IReadOnlyList<string>> _hooks = [];
    private TaskCompletionSource _changed = New();
    private volatile TriggerIndex _index = TriggerIndex.Empty;

    /// <summary>Raised after <see cref="Current"/> changed.</summary>
    public event Action? Replaced;

    /// <summary>Gets who listens to what.</summary>
    public TriggerIndex Current => _index;

    /// <summary>Gets the scripts that run here, with the names of the webhooks in their code, also of those that never start.</summary>
    public IReadOnlyList<KeyValuePair<Guid, IReadOnlyList<string>>> Hooks
    {
        get
        {
            lock (_gate)
            {
                return [.. _hooks];
            }
        }
    }

    /// <summary>Gets what ends with the next change. Read it before <see cref="Current"/>.</summary>
    public Task Changed
    {
        get
        {
            lock (_gate)
            {
                return _changed.Task;
            }
        }
    }

    /// <summary>A version runs: its handlers take the place of those of the version before.</summary>
    /// <param name="script">The version.</param>
    /// <param name="handlers">What its code outside of functions registered, as the script host says.</param>
    public void Set(ScriptDocument script, IReadOnlyList<string> handlers)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(handlers);
        List<Listener> listeners = [];
        List<string> hooks = [];
        foreach (var handler in handlers)
        {
            JsonDocument registration;
            try
            {
                registration = JsonDocument.Parse(handler);
            }
            catch (JsonException)
            {
                ScriptingLog.TriggerRefused(logger, script.Key, script.Version, "?", "its arguments are nested more than 64 deep");
                continue;
            }

            using var read = registration;
            var kind = registration.RootElement.GetProperty("kind").GetString()!;
            if (kind == "export")
            {
                continue;
            }

            var arguments = registration.RootElement.GetProperty("args").Clone();
            if (!AreTexts(arguments))
            {
                ScriptingLog.TriggerRefused(logger, script.Key, script.Version, kind, "a text in its arguments has half a character");
                continue;
            }

            if (kind == HookRuns.Kind && arguments.GetArrayLength() > 0 && arguments[0].ValueKind == JsonValueKind.String)
            {
                hooks.Add(arguments[0].GetString()!);
            }

            HookSchema? schema = null;
            var refusal = Refusal(kind, arguments);
            if (refusal is null && kind == HookRuns.Kind)
            {
                refusal = listeners.Exists(l => l.Kind == kind && l.Filter.GetString() == arguments[0].GetString()) ? "/0: there is another webhook with this name"
                    : arguments[1].TryGetProperty("schema", out var given) && (schema = HookSchema.Read(given, out var wrong)) is null ? "/1/schema" + wrong : null;
            }

            if (refusal is not null)
            {
                ScriptingLog.TriggerRefused(logger, script.Key, script.Version, kind, refusal);
                continue;
            }

            listeners.Add(new Listener(script, registration.RootElement.GetProperty("id").GetString()!, kind, arguments[0], schema));
        }

        lock (_gate)
        {
            (_scripts[script.ScriptId], _hooks[script.ScriptId]) = (listeners, hooks);
            Publish();
        }

        Replaced?.Invoke();
    }

    /// <summary>The script does not run here any more.</summary>
    /// <param name="script">The script.</param>
    public void Remove(Guid script)
    {
        lock (_gate)
        {
            if (!_scripts.Remove(script))
            {
                return;
            }

            _hooks.Remove(script);
            Publish();
        }

        Replaced?.Invoke();
    }

    /// <summary>Why a handler never starts; <see langword="null"/> when it can.</summary>
    private string? Refusal(string kind, JsonElement arguments)
    {
        if (!TriggerIndex.Knows(kind) || schemas.Trigger(kind, arguments) is not { } wrong)
        {
            return "there is no such trigger";
        }

        if (wrong.Count > 0)
        {
            return string.Join(", ", wrong.Select(w => $"{w.Path}: {w.Code.Value}"));
        }

        var filter = arguments[0];
        return kind == "property" && filter.TryGetProperty("device", out _) == filter.TryGetProperty("scope", out _)
            ? $"/0/device: {CommonErrorCodes.ValueRequired.Value}" // exactly one of device and scope
            : null;
    }

    /// <summary>Whether every text can be read: JSON can hold half a character, as an escape, which whoever reads it later stumbles over.</summary>
    private static bool AreTexts(JsonElement value)
    {
        try
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() is not null,
                JsonValueKind.Array => value.EnumerateArray().All(AreTexts),
                JsonValueKind.Object => value.EnumerateObject().All(m => m.Name is not null && AreTexts(m.Value)),
                _ => true,
            };
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void Publish()
    {
        _index = new TriggerIndex([.. _scripts.Values.SelectMany(l => l)]);
        var changed = _changed;
        _changed = New();
        changed.SetResult();
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Who listens to what, by what a record says first.</summary>
internal sealed class TriggerIndex
{
    public static readonly TriggerIndex Empty = new([]);

    /// <summary>The triggers that come from the log, and the member of their filter that says what of it.</summary>
    private static readonly FrozenDictionary<string, string> _members = new Dictionary<string, string>
    {
        ["event"] = "path",
        ["property"] = "property",
        ["alarm"] = "transition",
        ["commandResult"] = "outcome",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly FrozenDictionary<(string Kind, string Of), Listener[]> _listeners;

    public TriggerIndex(IReadOnlyList<Listener> listeners)
    {
        _listeners = listeners.SelectMany(l => WordsOf(l).Distinct(StringComparer.Ordinal).Select(word => (l, word)))
            .GroupBy(x => (x.l.Kind, x.word), x => x.l).ToFrozenDictionary(g => g.Key, g => g.ToArray());
        var kinds = _listeners.Keys.SelectMany(k => RecordsOf(k.Kind, k.Of)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        Log = kinds;
        Sys = [.. kinds.Where(k => k == HistoryRecordKinds.SysEvent || k.StartsWith("alarm.", StringComparison.Ordinal))];
    }

    /// <summary>Gets the kinds of records wanted of the log of the devices; empty when nobody listens.</summary>
    public IReadOnlyList<string> Log { get; }

    /// <summary>Gets those of the log of the system.</summary>
    public IReadOnlyList<string> Sys { get; }

    /// <summary>Whether there is such a trigger.</summary>
    /// <param name="kind">The member of <c>on</c>.</param>
    /// <returns>Whether there is.</returns>
    public static bool Knows(string kind) => _members.ContainsKey(kind) || kind is ScheduleTriggers.Kind or MessagesArea.Kind or HookRuns.Kind;

    /// <summary>Who listens.</summary>
    /// <param name="kind">The member of <c>on</c>.</param>
    /// <param name="of">The path, the property, the transition, the outcome, the channel or the webhook; empty for a schedule.</param>
    /// <returns>The handlers.</returns>
    public IReadOnlyList<Listener> Of(string kind, string of) => _listeners.TryGetValue((kind, of), out var found) ? found : [];

    private static IEnumerable<string> WordsOf(Listener listener) =>
        listener.Kind == ScheduleTriggers.Kind ? [string.Empty]
        : listener.Kind is MessagesArea.Kind or HookRuns.Kind ? [listener.Filter.GetString()!]
        : !listener.Filter.TryGetProperty(_members[listener.Kind], out var words) ? TriggerMatcher.Outcomes.Values.Distinct()
        : words.ValueKind == JsonValueKind.Array ? words.EnumerateArray().Select(w => w.GetString()!) : [words.GetString()!];

    private static IEnumerable<string> RecordsOf(string kind, string of) => kind switch
    {
        "event" => [RecordKinds.Event, HistoryRecordKinds.SysEvent],
        "property" => [RecordKinds.Property],
        "alarm" => ["alarm." + of],
        ScheduleTriggers.Kind or MessagesArea.Kind or HookRuns.Kind => [],
        _ => TriggerMatcher.Outcomes.Where(o => o.Value == of).Select(o => o.Key),
    };
}
