namespace Watchpoint.Events.Contracts;

/// <summary>One entry of <c>GET /api/v1/event-types</c> (spec EVT §9).</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Source">Where the definition comes from: <c>device</c> or <c>system</c>.</param>
/// <param name="Severity">The default severity, lower camel case.</param>
/// <param name="TitleKey">The translation key of the title.</param>
/// <param name="TypeId">For device events, the device type; otherwise <see langword="null"/>.</param>
/// <param name="Title">For events that a script of the site declares, the title its author wrote: the argument <c>title</c> of the text; otherwise <see langword="null"/>.</param>
public sealed record EventTypeInfo(string Kind, string Source, string Severity, string TitleKey, string? TypeId, string? Title = null);

/// <summary>Lists the event definitions: device types and the system event catalogue.</summary>
public interface IEventTypeLister
{
    /// <summary>Lists all event types.</summary>
    /// <returns>The entries ordered by kind.</returns>
    IReadOnlyList<EventTypeInfo> List();
}
