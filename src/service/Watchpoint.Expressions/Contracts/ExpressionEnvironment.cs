using Watchpoint.Model.Contracts;

namespace Watchpoint.Expressions.Contracts;

/// <summary>Declares the variables, device types, and available environment for expression checking (spec EXP §4.5).</summary>
public sealed class ExpressionEnvironment
{
    /// <summary>Initializes a new empty <see cref="ExpressionEnvironment"/>.</summary>
    public ExpressionEnvironment()
    {
        DeviceTypes = [];
        Variables = new Dictionary<string, ExprType>(StringComparer.Ordinal);
        Refs = new Dictionary<string, IReadOnlyList<DeviceTypeDefinition>>(StringComparer.Ordinal);
        KnownCalendars = new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>Gets or sets the device types in scope for the <c>device</c> variable (e.g. types matched by an alarm rule).</summary>
    public IReadOnlyList<DeviceTypeDefinition> DeviceTypes { get; init; }

    /// <summary>
    /// Gets a value indicating whether <c>device.attributes.&lt;key&gt;</c> is not checked, neither the key nor its type, nor what <c>has(...)</c>, <c>quality(...)</c> and <c>changedAgo(...)</c> name (spec EXP §4.5). Only for
    /// something stored that does not compile with the real types: it is evaluated as it always was, and its module reports it.
    /// </summary>
    public bool AttributesUnchecked { get; init; }

    /// <summary>
    /// Gets the members of <c>device</c> (or <c>device</c> itself, where there is none), <c>event</c> and the function <c>inSchedule</c>, that the place where the expression runs does not know (spec EXP §4.5): using one is an error, because it
    /// would do nothing.
    /// </summary>
    public IReadOnlySet<string> Unavailable { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>What a plan does not know: its expressions run in the browser, which has the state and the type of a device, but not its registry entry or the calendars.</summary>
    private static readonly HashSet<string> _notInPlans = new(StringComparer.Ordinal) { "attributes", "tags", "location", "maintenance", "enabled", "inSchedule", "event" };

    /// <summary>An element that shows no device.</summary>
    private static readonly HashSet<string> _withoutDevice = new(StringComparer.Ordinal) { "device", "inSchedule", "event" };

    /// <summary>Gets or sets the event definition if evaluating in an event trigger context.</summary>
    public EventDefinition? Event { get; init; }

    /// <summary>Gets or sets declared reference device types (e.g. <c>refs.mainDoor</c> in synoptics or automations).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DeviceTypeDefinition>> Refs { get; init; }

    /// <summary>Gets or sets extra declared variable types (e.g. <c>vars</c> or <c>trigger</c> in automations).</summary>
    public IReadOnlyDictionary<string, ExprType> Variables { get; init; }

    /// <summary>Gets or sets the set of known calendar keys (from scheduling) to validate against.</summary>
    public IReadOnlySet<string> KnownCalendars { get; init; }

    /// <summary>
    /// Gets the functions this environment adds to the standard ones (spec ALM §6: <c>linkedState</c>), by name. A call is checked
    /// against the declared argument count and typed as the declared result; it is evaluated by <see cref="IEvaluationContext.TryCallFunction"/>.
    /// </summary>
    public IReadOnlyDictionary<string, ExprFunction> Functions { get; init; } = new Dictionary<string, ExprFunction>(StringComparer.Ordinal);

    /// <summary>Creates an environment for an alarm rule evaluated against a device of one or more device types.</summary>
    /// <param name="deviceTypes">The device types in scope.</param>
    /// <param name="knownCalendars">Known calendar keys.</param>
    /// <returns>The configured environment.</returns>
    public static ExpressionEnvironment ForAlarm(
        IReadOnlyList<DeviceTypeDefinition> deviceTypes,
        IReadOnlySet<string>? knownCalendars = null)
    {
        return new ExpressionEnvironment
        {
            DeviceTypes = deviceTypes ?? [],
            KnownCalendars = knownCalendars ?? new HashSet<string>(StringComparer.Ordinal),
        };
    }

    /// <summary>Creates an environment for an alarm rule triggered by an event on a device.</summary>
    /// <param name="deviceTypes">The device types in scope.</param>
    /// <param name="eventDef">The event definition in scope.</param>
    /// <param name="knownCalendars">Known calendar keys.</param>
    /// <returns>The configured environment.</returns>
    public static ExpressionEnvironment ForEventAlarm(
        IReadOnlyList<DeviceTypeDefinition> deviceTypes,
        EventDefinition eventDef,
        IReadOnlySet<string>? knownCalendars = null)
    {
        return new ExpressionEnvironment
        {
            DeviceTypes = deviceTypes ?? [],
            Event = eventDef,
            KnownCalendars = knownCalendars ?? new HashSet<string>(StringComparer.Ordinal),
        };
    }

    /// <summary>Creates an environment for a synoptic element binding.</summary>
    /// <param name="boundDeviceTypes">Device types for the bound device; none for an element that shows no device.</param>
    /// <param name="refs">Named referenced device definitions.</param>
    /// <returns>The configured environment.</returns>
    public static ExpressionEnvironment ForSynoptic(
        IReadOnlyList<DeviceTypeDefinition> boundDeviceTypes,
        IReadOnlyDictionary<string, IReadOnlyList<DeviceTypeDefinition>>? refs = null)
    {
        return new ExpressionEnvironment
        {
            DeviceTypes = boundDeviceTypes ?? [],
            Unavailable = boundDeviceTypes is { Count: > 0 } ? _notInPlans : _withoutDevice,
            Refs = refs ?? new Dictionary<string, IReadOnlyList<DeviceTypeDefinition>>(StringComparer.Ordinal),
        };
    }
}
