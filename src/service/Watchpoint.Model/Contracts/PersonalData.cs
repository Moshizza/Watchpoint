using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Model.Contracts;

/// <summary>
/// What is personal in the values of a device (spec MOD §4.6): what an event declares as personal data is personal in a property of the same capability
/// too. The one place that decides it, for every way a value leaves the node. What no known type declares counts as personal. Thread-safe.
/// </summary>
/// <param name="catalog">The type catalogue.</param>
public sealed class PersonalData(ITypeCatalog catalog)
{
    /// <summary>The right to see personal data, asked for the device.</summary>
    public const string Permission = "operate.personalData.view";

    /// <summary>The text in place of a personal value.</summary>
    public const string MaskText = "•••";

    /// <summary>Gets the members that refer to a person without a name. They are not hidden, but they go where personal data is cleared.</summary>
    public static IReadOnlyList<string> References { get; } = ["holderRef", "credentialRef"];

    private static readonly Rule _undeclared = new(FrozenSet<string>.Empty, FrozenSet<string>.Empty, Whole: false, Undeclared: true);

    private volatile Declared? _declared;

    /// <summary>Whether a property can hold personal data.</summary>
    /// <param name="type">The type of the device; <see langword="null"/> when it is not known.</param>
    /// <param name="path">The property.</param>
    /// <returns>Whether its value has to go through <see cref="Mask"/> or <see cref="Remove"/>.</returns>
    public bool In(TypeRef? type, PropertyPath path) => RuleOf(type, path) is not null;

    /// <summary>A value for a reader who may not see personal data: every personal member is there, as <see cref="MaskText"/>.</summary>
    /// <param name="type">The type of the device; <see langword="null"/> when it is not known.</param>
    /// <param name="path">The property.</param>
    /// <param name="value">The value.</param>
    /// <returns>The value to show; the same one when nothing in it is personal.</returns>
    public WpValue Mask(TypeRef? type, PropertyPath path, WpValue value) => RuleOf(type, path) is { } rule ? Apply(rule, value, mask: true) : value;

    /// <summary>A value without what is personal in it: for what is kept, and for automations, to which it is then not known.</summary>
    /// <param name="type">The type of the device; <see langword="null"/> when it is not known.</param>
    /// <param name="path">The property.</param>
    /// <param name="value">The value.</param>
    /// <returns>The value without its personal members; null when all of it is personal.</returns>
    public WpValue Remove(TypeRef? type, PropertyPath path, WpValue value) => RuleOf(type, path) is { } rule ? Apply(rule, value, mask: false) : value;

    /// <summary>A value whose personal data is cleared (spec STA §6.7): without what is personal in it and without the references to a person.</summary>
    /// <param name="type">The type of the device; <see langword="null"/> when it is not known.</param>
    /// <param name="path">The property.</param>
    /// <param name="value">The value.</param>
    /// <returns>The value that may stay; an equal one when there was nothing to clear.</returns>
    public WpValue Clear(TypeRef? type, PropertyPath path, WpValue value) =>
        References.Contains(path.Member.Value) ? WpValue.Null : WithoutReferences(Remove(type, path, value));

    /// <summary>Whether a value refers to a person.</summary>
    /// <param name="path">The property.</param>
    /// <param name="value">The value.</param>
    /// <param name="person">The reference the access system gives, of a holder or a credential.</param>
    /// <returns>Whether one of the <see cref="References"/> in it is that one.</returns>
    public static bool RefersTo(PropertyPath path, WpValue value, string person) =>
        value.TryAsString(out var text) ? References.Contains(path.Member.Value) && string.Equals(text, person, StringComparison.Ordinal)
        : value.TryAsList(out var items) ? items.Any(i => RefersTo(path, i, person))
        : value.TryAsObject(out var element) && RefersTo(element, person);

    /// <summary>
    /// The personal fields of an event: those the type declares; when it does not know the event, those any type declares for it; when none does, all.
    /// </summary>
    /// <param name="type">The type of the device; <see langword="null"/> when it is not known.</param>
    /// <param name="kind">The event, <c>capability.member</c>.</param>
    /// <param name="fields">The names of the fields the event has.</param>
    /// <returns>The names of the personal fields.</returns>
    public IReadOnlyCollection<string> OfEvent(TypeRef? type, string kind, IEnumerable<string> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (type is not null && EventPath.Parse(kind).TryGetValue(out var path, out _) && catalog.Get(type).TryGetValue(out var definition, out _)
            && definition.Events.TryGetValue(path, out var known))
        {
            return known.PersonalDataFields;
        }

        return Current().Events.TryGetValue(kind, out var any) ? any : [.. fields];
    }

    private static bool RefersTo(JsonElement element, string person) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(m => m.Value.ValueKind == JsonValueKind.String
            ? References.Contains(m.Name) && m.Value.ValueEquals(person)
            : RefersTo(m.Value, person)),
        JsonValueKind.Array => element.EnumerateArray().Any(i => RefersTo(i, person)),
        _ => false,
    };
    /// <summary>A value without the references to persons in it, at any depth.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The value itself when it has none.</returns>
    public static WpValue WithoutReferences(WpValue value)
    {
        if (value.TryAsList(out var items))
        {
            return WpValue.List([.. items.Select(WithoutReferences)]);
        }

        if (!value.TryAsObject(out var element))
        {
            return value;
        }

        var node = JsonObject.Create(element)!;
        if (!Drop(node))
        {
            return value;
        }

        using var json = JsonDocument.Parse(node.ToJsonString());
        return WpValue.Object(json.RootElement.Clone());

        static bool Drop(JsonNode? node)
        {
            var changed = false;
            switch (node)
            {
                case JsonObject members:
                    foreach (var name in References)
                    {
                        changed |= members.Remove(name);
                    }

                    foreach (var (_, member) in members)
                    {
                        changed |= Drop(member);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        changed |= Drop(item);
                    }

                    break;
            }

            return changed;
        }
    }

    private static WpValue Apply(Rule rule, WpValue value, bool mask)
    {
        if (value.IsNull)
        {
            return value;
        }

        if (rule.Whole || (rule.Undeclared && value.Kind == WpValueKind.String))
        {
            return mask ? WpValue.String(MaskText) : WpValue.Null;
        }

        if (value.TryAsList(out var items))
        {
            return WpValue.List([.. items.Select(i => Apply(rule, i, mask)).Where(i => !i.IsNull)]);
        }

        if (!value.TryAsObject(out var element))
        {
            return value;
        }

        var node = JsonObject.Create(element)!;
        if (!Hide(rule, node, mask, outermost: true))
        {
            return value;
        }

        using var json = JsonDocument.Parse(node.ToJsonString());
        return WpValue.Object(json.RootElement.Clone());
    }

    /// <summary>A personal field counts at any depth; a member that no schema names only where the schema lists the members.</summary>
    private static bool Hide(Rule rule, JsonNode? node, bool mask, bool outermost)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject members:
                foreach (var name in members.Select(m => m.Key).ToList())
                {
                    if (!rule.Fields.Contains(name) && !(outermost && !rule.Members.Contains(name)))
                    {
                        changed |= Hide(rule, members[name], mask, outermost: false);
                        continue;
                    }

                    changed = true;
                    if (mask)
                    {
                        members[name] = MaskText;
                    }
                    else
                    {
                        members.Remove(name);
                    }
                }

                break;
            case JsonArray items:
                foreach (var item in items)
                {
                    changed |= Hide(rule, item, mask, outermost: false);
                }

                break;
        }

        return changed;
    }

    private Rule? RuleOf(TypeRef? type, PropertyPath path)
    {
        var declared = Current();
        if (type is not null && RulesOf(declared, type) is { } rules && rules.TryGetValue(path, out var own))
        {
            return own;
        }

        return declared.Properties.TryGetValue(path, out var any) ? any : _undeclared;
    }

    private FrozenDictionary<PropertyPath, Rule?>? RulesOf(Declared declared, TypeRef type)
    {
        if (declared.Types.TryGetValue(type, out var known))
        {
            return known;
        }

        if (!catalog.Get(type).TryGetValue(out var definition, out _))
        {
            return null; // Not remembered: another node may have registered it, and the catalogue reads it later (spec IRT §4.6).
        }

        var own = FieldsOf([definition]);
        return declared.Types[type] = definition.Properties.ToFrozenDictionary(
            p => p.Key,
            p => RuleFor([p.Value], [.. own.GetValueOrDefault(p.Key.Capability) ?? [], .. declared.Fields.GetValueOrDefault(p.Key.Capability) ?? []]));
    }

    private Declared Current()
    {
        var revision = catalog.Revision;
        if (_declared is { } known && known.Revision == revision)
        {
            return known;
        }

        var types = catalog.List(new TypeQuery());
        var fields = FieldsOf(types);
        return _declared = new Declared(
            revision,
            fields,
            types.SelectMany(t => t.Events.Values).GroupBy(e => e.Path.Value, StringComparer.Ordinal)
                .ToFrozenDictionary(g => g.Key, g => g.SelectMany(e => e.PersonalDataFields).ToFrozenSet(StringComparer.Ordinal), StringComparer.Ordinal),
            types.SelectMany(t => t.Properties).GroupBy(p => p.Key, p => p.Value).ToFrozenDictionary(g => g.Key, g => RuleFor([.. g], fields.GetValueOrDefault(g.Key.Capability) ?? [])),
            new ConcurrentDictionary<TypeRef, FrozenDictionary<PropertyPath, Rule?>>());
    }

    private static FrozenDictionary<CapabilityId, FrozenSet<string>> FieldsOf(IReadOnlyList<DeviceTypeDefinition> types) =>
        types.SelectMany(t => t.Events.Values).GroupBy(e => e.Path.Capability, e => e.PersonalDataFields)
            .ToFrozenDictionary(g => g.Key, g => g.SelectMany(f => f).ToFrozenSet(StringComparer.Ordinal));

    /// <summary>The rule of a property, from its definitions; <see langword="null"/> when nothing in it is personal.</summary>
    private static Rule? RuleFor(IReadOnlyList<PropertyDefinition> definitions, IReadOnlyCollection<string> fields)
    {
        var personal = fields.ToFrozenSet(StringComparer.Ordinal);
        if (personal.Contains(definitions[0].Path.Member.Value))
        {
            return new Rule(personal, FrozenSet<string>.Empty, Whole: true, Undeclared: false);
        }

        return personal.Count == 0 || definitions.All(d => d.ValueType is not ("object" or "list"))
            ? null
            : new Rule(personal, definitions.SelectMany(MembersOf).ToFrozenSet(StringComparer.Ordinal), Whole: false, Undeclared: false);
    }

    private static IEnumerable<string> MembersOf(PropertyDefinition definition) =>
        definition.ObjectSchema?.RawElement is { ValueKind: JsonValueKind.Object } schema && schema.TryGetProperty("properties", out var members)
            && members.ValueKind == JsonValueKind.Object
            ? members.EnumerateObject().Select(m => m.Name)
            : [];

    /// <param name="Fields">The names that are personal.</param>
    /// <param name="Members">The members of an object that are declared.</param>
    /// <param name="Whole">Whether the property itself is named like a personal field.</param>
    /// <param name="Undeclared">Whether no known type declares the property.</param>
    private sealed record Rule(FrozenSet<string> Fields, FrozenSet<string> Members, bool Whole, bool Undeclared);

    private sealed record Declared(
        long Revision,
        FrozenDictionary<CapabilityId, FrozenSet<string>> Fields,
        FrozenDictionary<string, FrozenSet<string>> Events,
        FrozenDictionary<PropertyPath, Rule?> Properties,
        ConcurrentDictionary<TypeRef, FrozenDictionary<PropertyPath, Rule?>> Types);
}
