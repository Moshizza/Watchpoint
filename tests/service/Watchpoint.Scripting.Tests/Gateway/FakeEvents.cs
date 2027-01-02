using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The log as the events of scripts see it.</summary>
internal sealed class FakeEvents : IScriptEvents
{
    public List<(Guid Id, SystemEventDefinition Type, IReadOnlyDictionary<string, WpValue> Payload, ScriptCause Cause)> Emitted { get; } = [];

    /// <summary>What happens in the place of writing, by the number of the attempt.</summary>
    public Func<int, CancellationToken, ValueTask> Writes { get; set; } = (_, _) => ValueTask.CompletedTask;

    public async ValueTask EmitAsync(Guid eventId, SystemEventDefinition definition, IReadOnlyDictionary<string, WpValue> payload, ScriptCause cause, CancellationToken ct)
    {
        Emitted.Add((eventId, definition, payload, cause));
        await Writes(Emitted.Count, ct);
    }
}

/// <summary>The events of the scripts as the site knows them.</summary>
internal sealed class FakeEventCatalogue : IScriptEventCatalogue
{
    public event EventHandler? Changed;

    public IReadOnlyList<string> Kinds { get; private set; } = [];

    public void Replace(IReadOnlyList<SystemEventDefinition> definitions)
    {
        Kinds = [.. definitions.Select(d => d.Kind).Order(StringComparer.Ordinal)];
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
