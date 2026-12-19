using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Model.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Commands;

/// <summary>CMD ↔ MOD: the command definitions of the standard library and MOD's argument validation (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "CMD")]
public sealed class CmdModContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_CMD_MOD_C_001_Every_standard_command_definition_is_accepted_by_MOD_validation_with_defaults()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_CMD_MOD_C_001_Every_standard_command_definition_is_accepted_by_MOD_validation_with_defaults), Ct,
            new ContractNodeOptions { Seed = false });
        var validator = node.Get<IValueValidator>();
        var commands = node.Get<ITypeCatalog>().List(new TypeQuery(Source: "standard"))
            .SelectMany(t => t.Commands.Values.Select(c => (Type: t.Ref.Id.Value, Command: c)))
            .ToList();
        commands.Select(c => c.Command.Path.Value).Distinct().Count().ShouldBeGreaterThanOrEqualTo(10, "the standard library's commands, as MOD resolved them");

        var problems = new List<string>();
        foreach (var (type, command) in commands)
        {
            var schema = command.Parameters.RawElement;
            var properties = schema.TryGetProperty("properties", out var p) ? p.EnumerateObject().ToList() : [];
            var required = schema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal) : [];

            // The smallest request a client can send: the required parameters that have no default, nothing else.
            var arguments = new JsonObject();
            foreach (var property in properties.Where(x => required.Contains(x.Name) && !x.Value.TryGetProperty("default", out _)))
            {
                arguments[property.Name] = SampleOf(property.Value);
            }

            var validated = validator.ValidateArguments(command, JsonSerializer.SerializeToElement(arguments));
            if (!validated.IsSuccess)
            {
                problems.Add($"{type} {command.Path}: {arguments.ToJsonString()} refused ({validated.Error.Code.Value} {validated.Error.DeveloperDetail})");
                continue;
            }

            // Every default is a value of its own schema, and MOD applies it: the value validated without the argument is the
            // value validated with the default written out.
            foreach (var property in properties.Where(x => x.Value.TryGetProperty("default", out _)))
            {
                var explicitDefault = new JsonObject(arguments.Select(a => KeyValuePair.Create(a.Key, a.Value?.DeepClone())))
                {
                    [property.Name] = JsonNode.Parse(property.Value.GetProperty("default").GetRawText()),
                };
                var withDefault = validator.ValidateArguments(command, JsonSerializer.SerializeToElement(explicitDefault));
                if (!withDefault.IsSuccess)
                {
                    problems.Add($"{type} {command.Path}: the default of {property.Name} is refused ({withDefault.Error.Code.Value})");
                }
                else if (!validated.Value.TryGetValue(property.Name, out var applied))
                {
                    problems.Add($"{type} {command.Path}: the default of {property.Name} is not applied");
                }
                else if (applied != withDefault.Value[property.Name])
                {
                    problems.Add($"{type} {command.Path}: {property.Name} defaults to {applied}, the written default validates to {withDefault.Value[property.Name]}");
                }
            }
        }

        problems.ShouldBeEmpty();
    }

    /// <summary>A valid value of a parameter schema without default (the first allowed value, or the minimum).</summary>
    private static JsonNode SampleOf(JsonElement schema)
    {
        if (schema.TryGetProperty("enum", out var values))
        {
            return JsonNode.Parse(values[0].GetRawText())!;
        }

        if (schema.TryGetProperty("minimum", out var minimum))
        {
            return JsonNode.Parse(minimum.GetRawText())!;
        }

        return schema.GetProperty("type").GetString() switch
        {
            "boolean" => JsonValue.Create(true),
            "integer" or "number" => JsonValue.Create(1),
            "duration" => JsonValue.Create("PT1S"),
            "timestamp" => JsonValue.Create(DateTimeOffset.UtcNow.AddHours(1).ToString("O", CultureInfo.InvariantCulture)),
            _ => JsonValue.Create("contract"),
        };
    }
}
