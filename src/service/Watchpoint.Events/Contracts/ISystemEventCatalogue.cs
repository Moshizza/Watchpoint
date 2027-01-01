using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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
    bool DeviceBound)
{
    /// <summary>
    /// Gets the payload fields that name what the event is about (the connection, the disk…): two events of a kind that differ in one of them are
    /// about different things, and each is notified (NOT §4). Empty when only the related entity tells them apart.
    /// </summary>
    public IReadOnlyList<string> SubjectFields { get; init; } = [];

    /// <summary>Gets the title of an event that the site declares itself, as its author wrote it; <see langword="null"/> when <see cref="TitleKey"/> has the texts.</summary>
    public string? Title { get; init; }

    /// <summary>Returns the definition with the payload fields that name its subject.</summary>
    /// <param name="fields">The fields; each is a field of the payload.</param>
    /// <returns>The definition.</returns>
    /// <exception cref="ArgumentException">The payload has no such field.</exception>
    public SystemEventDefinition About(params string[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var unknown = fields.FirstOrDefault(f => !Payload.RawElement.TryGetProperty("properties", out var properties) || !properties.TryGetProperty(f, out _));
        return unknown is null ? this with { SubjectFields = fields } : throw new ArgumentException($"The payload of '{Kind}' has no field '{unknown}'.", nameof(fields));
    }

    /// <summary>Creates the definition of an event of the system stream, titled <c>events.&lt;kind&gt;.title</c> as the journal and HIS title it.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="severity">The severity.</param>
    /// <param name="personal">The payload fields that carry personal data.</param>
    /// <param name="fields">The payload fields and their JSON types.</param>
    /// <returns>The definition.</returns>
    public static SystemEventDefinition Create(string kind, Severity severity, IReadOnlyList<string> personal, params (string Name, string Type)[] fields)
    {
        var properties = fields.ToDictionary(f => f.Name, f => new { type = f.Type });
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties });
        return new SystemEventDefinition(kind, severity, new ParameterSchema(schema), $"events.{kind}.title", personal, DeviceBound: false);
    }
}

/// <summary>Registration of the system events of a module (spec EVT §6).</summary>
public static class SystemEventServiceCollectionExtensions
{
    /// <summary>
    /// Declares system events of a module. The catalogue holds them from its creation, so a background service can publish
    /// them whatever the order of the start-up tasks.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="definitions">The definitions.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSystemEvents(this IServiceCollection services, params SystemEventDefinition[] definitions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(definitions);
        foreach (var definition in definitions)
        {
            services.AddSingleton(definition);
        }

        return services;
    }
}

/// <summary>
/// The catalogue of system events. It holds the definitions modules declare with
/// <see cref="SystemEventServiceCollectionExtensions.AddSystemEvents"/> from its creation; more can be registered later.
/// </summary>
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
