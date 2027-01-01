using System.Collections.Concurrent;
using System.Collections.Frozen;
using Watchpoint.Events.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>The in-memory catalogue of system events (spec EVT §6): those of the product, and those the scripts of the site declare.</summary>
internal sealed class SystemEventCatalogue : ISystemEventCatalogue, IScriptEventCatalogue
{
    private readonly ConcurrentDictionary<string, SystemEventDefinition> _definitions = new(StringComparer.Ordinal);
    private volatile FrozenDictionary<string, SystemEventDefinition> _scripts = FrozenDictionary<string, SystemEventDefinition>.Empty;

    public event EventHandler? Changed;

    public IReadOnlyList<SystemEventDefinition> All => [.. _definitions.Values.Concat(_scripts.Values).OrderBy(d => d.Kind, StringComparer.Ordinal)];

    public void Register(SystemEventDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!LogEnvelope.IsValidKind(definition.Kind) || !definition.Kind.Contains('.', StringComparison.Ordinal) || IsOfScript(definition.Kind))
        {
            throw new ArgumentException($"'{definition.Kind}' is not a valid system event kind (<module>.<name>).", nameof(definition));
        }

        _definitions[definition.Kind] = definition;
    }

    public void Replace(IReadOnlyList<SystemEventDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        if (definitions.FirstOrDefault(d => !IsOfScript(d.Kind)) is { } other)
        {
            throw new ArgumentException($"'{other.Kind}' is not the kind of an event of a script.", nameof(definitions));
        }

        var before = _scripts;

        // The last one counts: the list of a node that is behind for a moment can have a key twice.
        var after = definitions.Select(d => KeyValuePair.Create(d.Kind, d)).ToFrozenDictionary(StringComparer.Ordinal);
        _scripts = after;
        if (before.Count != after.Count || before.Keys.Any(k => !after.ContainsKey(k)))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public SystemEventDefinition? Find(string kind) => _definitions.GetValueOrDefault(kind) ?? _scripts.GetValueOrDefault(kind);

    private static bool IsOfScript(string kind) => kind.StartsWith(IScriptEventCatalogue.Prefix, StringComparison.Ordinal);
}
