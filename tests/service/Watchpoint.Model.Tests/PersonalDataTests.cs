using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Model.Internal;

namespace Watchpoint.Model.Tests;

/// <summary>What is personal in the values of a device (spec MOD §4.6).</summary>
public class PersonalDataTests
{
    private const string Name = "Ann Example";

    private static readonly PropertyPath _lastAccess = PropertyPath.FromTrusted("accessEvents.lastAccess");
    private static readonly TypeRef _unknown = new(TypeId.FromTrusted("acme.gate"), new SemVersion(9, 0, 0));
    private static readonly TypeCatalog _catalog = new(StandardLibraryLoader.Load(DocumentReaderFactory.FromEmbeddedSchemas(), NullLogger.Instance).Value, null,
        DocumentReaderFactory.FromEmbeddedSchemas(), NullLogger<TypeCatalog>.Instance, TestTime.CreateProvider(), new ModelMetrics());

    private readonly PersonalData _personal = new(_catalog);

    private static TypeRef Reader => _catalog.List(new TypeQuery()).First(t => t.Properties.ContainsKey(_lastAccess)).Ref;

    private static WpValue Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return WpValue.Object(document.RootElement.Clone());
    }

    private static string Text(WpValue value) => JsonSerializer.Serialize(value);

    [Fact]
    public void MOD_U_043_A_personal_field_of_an_event_is_personal_in_a_property_of_its_capability()
    {
        var access = Json($$"""{"result":"granted","holderName":"{{Name}}","reason":"other"}""");

        var masked = _personal.Mask(Reader, _lastAccess, access);
        masked.TryAsObject(out var members).ShouldBeTrue();
        members.GetProperty("holderName").GetString().ShouldBe(PersonalData.MaskText, "it stays there, so that a screen can say that something is hidden");
        members.GetProperty("result").GetString().ShouldBe("granted");
        members.GetProperty("reason").GetString().ShouldBe("other");

        _personal.Remove(Reader, _lastAccess, access).TryAsObject(out members).ShouldBeTrue();
        members.EnumerateObject().Select(m => m.Name).ShouldBe(["result", "reason"]);
        _personal.Mask(Reader, _lastAccess, WpValue.Null).IsNull.ShouldBeTrue();
    }

    [Theory]
    [InlineData("""{"result":"granted","visitor":"Ann Example"}""")]
    [InlineData("""{"result":{"holderName":"Ann Example"}}""")]
    [InlineData("""{"result":[{"holderName":"Ann Example"}]}""")]
    [InlineData("""{"holderName":{"first":"Ann Example"}}""")]
    public void MOD_U_044_Members_that_are_deeper_or_not_declared_are_hidden_too(string json)
    {
        Text(_personal.Mask(Reader, _lastAccess, Json(json))).ShouldNotContain(Name);
        Text(_personal.Remove(Reader, _lastAccess, Json(json))).ShouldNotContain(Name);
        Text(_personal.Mask(Reader, _lastAccess, WpValue.List([Json(json)]))).ShouldNotContain(Name);
    }

    [Fact]
    public void MOD_U_045_What_no_known_type_declares_counts_as_personal()
    {
        // A type this node does not know: what any type declares for the property holds.
        var access = Json($$"""{"result":"granted","holderName":"{{Name}}"}""");
        foreach (var type in new[] { _unknown, null })
        {
            Text(_personal.Mask(type, _lastAccess, access)).ShouldNotContain(Name);
            Text(_personal.Mask(type, _lastAccess, access)).ShouldContain("granted");
            _personal.In(type, PropertyPath.FromTrusted("doorPosition.position")).ShouldBeFalse();

            // A property nobody knows: nothing in it is certain.
            var unheard = PropertyPath.FromTrusted("gate.visitor");
            _personal.In(type, unheard).ShouldBeTrue();
            _personal.Mask(type, unheard, WpValue.String(Name)).AsString().ShouldBe(PersonalData.MaskText);
            _personal.Remove(type, unheard, WpValue.String(Name)).IsNull.ShouldBeTrue();
            Text(_personal.Mask(type, unheard, Json($$"""{"who":"{{Name}}"}"""))).ShouldNotContain(Name);
            _personal.Mask(type, unheard, WpValue.Int(3)).ShouldBe(WpValue.Int(3));
        }

        _personal.OfEvent(_unknown, "accessEvents.granted", ["holderName", "direction"]).ShouldBe(["holderName"]);
        _personal.OfEvent(_unknown, "gate.opened", ["who", "side"]).ShouldBe(["who", "side"]);
        _personal.OfEvent(Reader, "accessEvents.granted", ["holderName", "direction"]).ShouldBe(["holderName"]);
    }

    [Fact]
    public void MOD_U_047_A_cleared_value_has_neither_the_person_nor_a_reference_to_them()
    {
        var access = Json($$"""{"result":"granted","holderName":"{{Name}}","holderRef":"h-1","credentialRef":"c-1","more":[{"holderRef":"h-1","n":1}]}""");
        foreach (var type in new[] { Reader, _unknown, null })
        {
            var cleared = Text(_personal.Clear(type, _lastAccess, access));
            cleared.ShouldNotContain(Name);
            cleared.ShouldNotContain("h-1");
            cleared.ShouldNotContain("c-1");
            cleared.ShouldContain("granted");
        }

        var position = PropertyPath.FromTrusted("doorPosition.position");
        _personal.Clear(Reader, position, WpValue.Enum("open")).ShouldBe(WpValue.Enum("open"));
        _personal.Clear(Reader, PropertyPath.FromTrusted("accessEvents.holderRef"), WpValue.String("h-1")).IsNull.ShouldBeTrue();

        PersonalData.RefersTo(_lastAccess, access, "h-1").ShouldBeTrue();
        PersonalData.RefersTo(_lastAccess, access, "c-1").ShouldBeTrue();
        PersonalData.RefersTo(_lastAccess, WpValue.List([access]), "h-1").ShouldBeTrue();
        PersonalData.RefersTo(_lastAccess, access, "granted").ShouldBeFalse("only the references name a person");
        PersonalData.RefersTo(_lastAccess, access, "H-1").ShouldBeFalse();
        PersonalData.RefersTo(position, WpValue.Enum("open"), "open").ShouldBeFalse();
    }

    [Fact]
    public void MOD_U_046_Over_all_types_no_property_repeats_a_personal_field_in_clear()
    {
        var checkedFields = 0;
        foreach (var type in _catalog.List(new TypeQuery()))
        {
            foreach (var property in type.Properties.Values)
            {
                var fields = type.Events.Values.Where(e => e.Path.Capability == property.Path.Capability).SelectMany(e => e.PersonalDataFields).Distinct().ToList();
                if (fields.Count == 0)
                {
                    _personal.In(type.Ref, property.Path).ShouldBeFalse($"{type.Ref} {property.Path}: devices without personal data cost nothing");
                    continue;
                }

                foreach (var field in fields)
                {
                    checkedFields++;
                    var value = property.ValueType is "object" or "list" ? Json($$"""{"{{field}}":"{{Name}}"}""") : WpValue.String(property.Path.Member.Value == field ? Name : "x");
                    Text(_personal.Mask(type.Ref, property.Path, value)).ShouldNotContain(Name, customMessage: $"{type.Ref} {property.Path}.{field}");
                    Text(_personal.Remove(type.Ref, property.Path, value)).ShouldNotContain(Name, customMessage: $"{type.Ref} {property.Path}.{field}");
                }
            }
        }

        checkedFields.ShouldBeGreaterThan(0);
    }
}
