using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Events.Contracts;

/// <summary>A system event a module registers (spec EVT §6).</summary>
/// <param name="Kind">The kind, <c>&lt;module&gt;.&lt;name&gt;</c> in lower camel case.</param>
/// <param name="Severity">The severity.</param>
/// <param name="Payload">The schema of the payload.</param>
/// <param name="TitleKey">The translation key of the title.</param>
/// <param name="PersonalDataFields">The payload fields that carry personal data.</param>
/// <param name="DeviceBound">Whether the event belongs to a device partition (otherwise the system stream).</param>
public sealed record SystemEventDefinition(
    string Kind,
    Severity Severity,
    ParameterSchema Payload,
    string TitleKey,
    IReadOnlyList<string> PersonalDataFields,
    bool DeviceBound);

/// <summary>The catalogue of system events; modules register into it at start-up.</summary>
public interface ISystemEventCatalogue
{
    /// <summary>Registers a definition; registering the same kind twice replaces it.</summary>
    /// <param name="definition">The definition.</param>
    /// <exception cref="ArgumentException">The kind is malformed.</exception>
    void Register(SystemEventDefinition definition);

    /// <summary>Gets the registered definitions ordered by kind.</summary>
    IReadOnlyList<SystemEventDefinition> All { get; }

    /// <summary>Finds a definition.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The definition, or <see langword="null"/>.</returns>
    SystemEventDefinition? Find(string kind);
}
