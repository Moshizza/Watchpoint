using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Json;
using Xunit;

namespace Watchpoint.Testing.Tests;

/// <summary>The comparison of a JSON text with the type that is said to describe it (spec TST §4).</summary>
public sealed class JsonShapeTests
{
    private const string Good = """
        {"id":"0197a0a0-0000-7000-8000-000000000001","name":"a","note":null,"size":2,"open":true,"at":"2026-01-02T03:04:05Z","after":"PT10S",
         "version":"1.2.0","parts":[{"key":"x"}],"byKey":{"y":{"key":"z"}},"value":{"k":"int","v":5},"schema":{"type":"object"}}
        """;

    [Fact]
    public void TST_U_019_An_answer_that_is_as_its_type_says_has_no_differences()
    {
        Differences(Good).ShouldBeEmpty();
        Differences(Good.Replace("\"note\":null,", string.Empty, StringComparison.Ordinal)).ShouldBeEmpty("a field that may be null may be missing");
    }

    [Theory]
    [InlineData("\"name\":\"a\"", "\"name\":null", "/name: is null, Whole says never")]
    [InlineData("\"name\":\"a\",", "", "/name: is missing, Whole says always")]
    [InlineData("\"size\":2,", "", "/size: is missing, Whole says always")]
    [InlineData("\"name\":\"a\"", "\"name\":\"a\",\"colour\":1", "/colour: Whole does not have it")]
    [InlineData("\"size\":2", "\"size\":\"2\"", "/size: is String, not Number")]
    [InlineData("\"open\":true", "\"open\":1", "/open: is Number, not True")]
    [InlineData("\"after\":\"PT10S\"", "\"after\":10", "/after: is Number, not String")]
    [InlineData("\"version\":\"1.2.0\"", "\"version\":{\"major\":1}", "/version: is Object, not String")]
    [InlineData("{\"type\":\"object\"}", "\"object\"", "/schema: is String, not Object")]
    [InlineData("[{\"key\":\"x\"}]", "{\"key\":\"x\"}", "/parts: is Object, not Array")]
    [InlineData("[{\"key\":\"x\"}]", "[{\"key\":\"x\"},{\"id\":1}]", "/parts/*/id: Part does not have it|/parts/*/key: is missing, Part says always")]
    [InlineData("{\"key\":\"z\"}", "{\"key\":null}", "/byKey/*/key: is null, Part says never")]
    public void TST_U_020_Every_difference_is_named_with_its_place(string part, string instead, string expected) =>
        Differences(Good.Replace(part, instead, StringComparison.Ordinal)).ShouldBe(expected.Split('|'));

    [Theory]
    [InlineData("""{"next":"code","token":"t"}""", "")]
    [InlineData("""{"key":"x"}""", "")]
    [InlineData("""{"next":"code","key":"x"}""", "/key: Step does not have it|/token: is missing, Step says always")]
    [InlineData("""{"token":"t"}""", "/key: is missing, Done says always|/token: Done does not have it")]
    public void TST_U_020_An_answer_of_several_kinds_is_compared_with_the_kind_it_is(string json, string expected) =>
        JsonShape.Differences(Encoding.UTF8.GetBytes(json), typeof(Kind), new Dictionary<Type, JsonValueKind>()).ShouldBe(expected.Split('|', StringSplitOptions.RemoveEmptyEntries));

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "next")]
    [JsonDerivedType(typeof(Done))]
    [JsonDerivedType(typeof(Step), "code")]
    private abstract record Kind;

    private sealed record Done(string Key) : Kind;

    private sealed record Step(string Token) : Kind;

    private static IReadOnlyList<string> Differences(string json) => JsonShape.Differences(Encoding.UTF8.GetBytes(json), typeof(Whole),
        new Dictionary<Type, JsonValueKind> { [typeof(TextVersion)] = JsonValueKind.String, [typeof(AnySchema)] = JsonValueKind.Object });

    private sealed record Whole(DeviceId Id, string Name, string? Note, int Size, bool Open, DateTimeOffset At, TimeSpan After, TextVersion Version, IReadOnlyList<Part> Parts,
        IReadOnlyDictionary<string, Part> ByKey, WpValue Value, AnySchema Schema);

    private sealed record Part(string Key);

    private sealed record AnySchema(int Depth);

    private sealed record TextVersion(int Major, int Minor);
}
