using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Api.Internal.OpenApi;

/// <summary>
/// Describes what a converter writes, which the generator cannot see (spec API §5.7): ids, dates, durations and paths are strings, a <see cref="WpValue"/> is its
/// kind and its value, and some types are an object with any fields.
/// </summary>
internal static class TextSchemas
{
    private static readonly string[] _kinds = ["null", "bool", "int", "dec", "enum", "str", "ts", "dur", "geo", "list", "obj"];

    public static void Describe(OpenApiSchema schema, JsonTypeInfo info, IServiceProvider services)
    {
        var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
        if (info.Kind == JsonTypeInfoKind.Dictionary && info.ElementType == typeof(WpValue))
        {
            // The generator leaves out the values of a map when it cannot see what they are.
            var value = new OpenApiSchema();
            DescribeValue(value);
            schema.AdditionalProperties = value;
            return;
        }

        if (type == typeof(WpValue))
        {
            DescribeValue(schema);
            return;
        }

        if (services.GetServices<ApiObjectType>().Any(t => t.Type == type))
        {
            schema.Type = JsonSchemaType.Object;
            schema.Properties = null;
            schema.Required = null;
            schema.AdditionalProperties = new OpenApiSchema();
            return;
        }

        if (!IsText(type, services))
        {
            return;
        }

        schema.Type = type == info.Type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
        schema.Properties = null;
        schema.Required = null;
        schema.Format = type == typeof(TimeSpan) ? "duration"
            : type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityId<>)) ? "uuid"
            : schema.Format;
    }

    private static void DescribeValue(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Object;
        schema.Required = new HashSet<string>(StringComparer.Ordinal) { "k" };
        schema.Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
        {
            ["k"] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [.. _kinds.Select(k => (JsonNode)JsonValue.Create(k))] },
            ["v"] = new OpenApiSchema(),
        };
    }

    private static bool IsText(Type type, IServiceProvider services) =>
        type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
        || (type.IsValueType && !type.IsEnum && type.IsDefined(typeof(JsonConverterAttribute), false))
        || services.GetServices<ApiTextType>().Any(t => t.Type == type);
}
