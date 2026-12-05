using System.Collections.Concurrent;
using Watchpoint.Events.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>The in-memory catalogue of system events (spec EVT §6).</summary>
internal sealed class SystemEventCatalogue : ISystemEventCatalogue
{
    private readonly ConcurrentDictionary<string, SystemEventDefinition> _definitions = new(StringComparer.Ordinal);

    public IReadOnlyList<SystemEventDefinition> All => [.. _definitions.Values.OrderBy(d => d.Kind, StringComparer.Ordinal)];

    public void Register(SystemEventDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!LogEnvelope.IsValidKind(definition.Kind) || !definition.Kind.Contains('.', StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{definition.Kind}' is not a valid system event kind (<module>.<name>).", nameof(definition));
        }

        _definitions[definition.Kind] = definition;
    }

    public SystemEventDefinition? Find(string kind) => _definitions.GetValueOrDefault(kind);
}
