using System.Text.Json;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Configuration.Internal;

/// <summary>The registered object types (spec CFG §4): lookup by name, registration order kept (the order publishing applies them in).</summary>
internal sealed class ObjectTypeRegistry : IConfigObjectTypeRegistry
{
    private readonly Lock _gate = new();
    private readonly List<IConfigurableObjectType> _types = [];
    private readonly Dictionary<string, IConfigurableObjectType> _byName = new(StringComparer.Ordinal);

    public IReadOnlyList<IConfigurableObjectType> All
    {
        get
        {
            lock (_gate)
            {
                return [.. _types];
            }
        }
    }

    public void Register(IConfigurableObjectType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        lock (_gate)
        {
            if (!_byName.TryAdd(type.Type, type))
            {
                throw new InvalidOperationException($"Object type '{type.Type}' is already registered.");
            }

            _types.Add(type);
        }
    }

    public IConfigurableObjectType? Find(string name)
    {
        lock (_gate)
        {
            return _byName.GetValueOrDefault(name);
        }
    }
}

/// <summary>What the registry does with a document.</summary>
internal static class ObjectTypeDocuments
{
    /// <summary>The document in the spelling of its type; as it is when the type is not known (a module that is not installed).</summary>
    /// <param name="types">The types.</param>
    /// <param name="type">The type name.</param>
    /// <param name="content">The document.</param>
    /// <returns>The document.</returns>
    public static JsonElement? Respell(this IConfigObjectTypeRegistry types, string type, JsonElement? content) =>
        content is { } document && types.Find(type) is { } found ? found.Respell(document) : content;
}
