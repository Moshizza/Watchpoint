using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Model.Documents.Tests;

public sealed class ParameterSchemaNestedTests
{
    private static readonly ParameterSchema _schema = new(JsonElement.Parse("""
        {
          "type": "object",
          "properties": {
            "tls": {
              "type": "object",
              "properties": {
                "enabled": { "type": "boolean" },
                "mode": { "type": "string", "enum": ["system", "pin"] }
              }
            },
            "availability": {
              "type": "object",
              "properties": { "topic": { "type": "string" }, "online": { "type": "string" } },
              "required": ["topic", "online"]
            },
            "headers": { "type": "object" }
          }
        }
        """));

    private static string[] Problems(string value) =>
        [.. _schema.Validate(JsonElement.Parse(value)).Select(e => $"{e.Path} {e.Code}")];

    [Fact]
    public void SCM_U_043_The_members_of_a_nested_object_are_checked_with_their_paths()
    {
        Problems("""{ "tls": { "enabled": "yes", "mode": "none", "password": "x" }, "availability": { "topic": "t" } }""")
            .ShouldBe([
                $"/tls/enabled {CommonErrorCodes.ValueInvalidFormat}",
                $"/tls/mode {CommonErrorCodes.ValueNotAllowed}",
                $"/tls/password {CommonErrorCodes.ValueNotAllowed}",
                $"/availability/online {CommonErrorCodes.ValueRequired}",
            ]);
    }

    [Theory]
    [InlineData("""{ "tls": {}, "availability": {} }""")]
    [InlineData("""{ "tls": { "enabled": null }, "availability": { "topic": null, "online": null } }""")]
    [InlineData("""{ "headers": { "anything": 1 } }""")]
    public void SCM_U_044_An_empty_object_a_null_member_and_a_free_object_are_accepted(string value) =>
        Problems(value).ShouldBeEmpty();
}
