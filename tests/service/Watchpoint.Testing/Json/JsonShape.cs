using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Testing.Json;

/// <summary>
/// Compares a JSON text with the .NET type that is said to describe it: a field the type does not know, a field of the type that is missing, a null where
/// the type says never, an object where it says a list. What a converter writes is not looked into.
/// </summary>
public static class JsonShape
{
    private static readonly JsonSerializerOptions _options = CreateOptions();

    /// <summary>The differences between a JSON text and a type, as <c>/path: what is wrong</c>.</summary>
    /// <param name="json">The JSON text (UTF-8).</param>
    /// <param name="type">The type that is said to describe it.</param>
    /// <param name="written">Types that are written in another way than their fields say: as a text, or as an object with any fields.</param>
    /// <returns>The differences; empty when the type is true.</returns>
    public static IReadOnlyList<string> Differences(ReadOnlyMemory<byte> json, Type type, IReadOnlyDictionary<Type, JsonValueKind> written)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(written);
        using var document = JsonDocument.Parse(json);
        var differences = new SortedSet<string>(StringComparer.Ordinal);
        new Comparison(written, differences).Compare(document.RootElement, _options.GetTypeInfo(type), string.Empty);
        return [.. differences];
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(WatchpointJson.Create(JsonProfile.Api, new DefaultJsonTypeInfoResolver()));
        options.MakeReadOnly();
        return options;
    }

    private sealed class Comparison(IReadOnlyDictionary<Type, JsonValueKind> written, SortedSet<string> differences)
    {
        public void Compare(JsonElement value, JsonTypeInfo type, string path)
        {
            if (Nullable.GetUnderlyingType(type.Type) is { } underlying)
            {
                Compare(value, _options.GetTypeInfo(underlying), path);
                return;
            }

            if (written.TryGetValue(type.Type, out var kind) || IsText(type.Type))
            {
                Expect(value, kind == JsonValueKind.Undefined ? JsonValueKind.String : kind, path);
                return;
            }

            switch (type.Kind)
            {
                case JsonTypeInfoKind.Object:
                    CompareObject(value, type, path);
                    break;
                case JsonTypeInfoKind.Enumerable when Expect(value, JsonValueKind.Array, path):
                    foreach (var item in value.EnumerateArray())
                    {
                        // Whether a list may hold a null is not known at run time.
                        CompareUnlessNull(item, type.ElementType!, path + "/*");
                    }

                    break;
                case JsonTypeInfoKind.Dictionary when Expect(value, JsonValueKind.Object, path):
                    foreach (var entry in value.EnumerateObject())
                    {
                        CompareUnlessNull(entry.Value, type.ElementType!, path + "/*");
                    }

                    break;
                default:
                    CompareScalar(value, type.Type, path);
                    break;
            }
        }

        private void CompareUnlessNull(JsonElement value, Type type, string path)
        {
            if (value.ValueKind != JsonValueKind.Null)
            {
                Compare(value, _options.GetTypeInfo(type), path);
            }
        }

        private void CompareObject(JsonElement value, JsonTypeInfo type, string path)
        {
            if (!Expect(value, JsonValueKind.Object, path))
            {
                return;
            }

            string? discriminator = null;
            if (type.PolymorphismOptions is { } polymorphism)
            {
                discriminator = polymorphism.TypeDiscriminatorPropertyName;
                var name = value.TryGetProperty(discriminator, out var written) ? written.ToString() : null;
                var derived = polymorphism.DerivedTypes.FirstOrDefault(d => name is not null && string.Equals(d.TypeDiscriminator?.ToString(), name, StringComparison.Ordinal));
                type = derived.DerivedType is { } known ? _options.GetTypeInfo(known) : type;
            }

            var properties = type.Properties.Where(p => p.Get is not null || p.IsExtensionData).ToList();
            var open = properties.Any(p => p.IsExtensionData);
            foreach (var member in value.EnumerateObject().Where(m => m.Name != discriminator))
            {
                var property = properties.FirstOrDefault(p => !p.IsExtensionData && p.Name == member.Name);
                if (property is null)
                {
                    if (!open)
                    {
                        differences.Add($"{path}/{member.Name}: {type.Type.Name} does not have it");
                    }
                }
                else if (member.Value.ValueKind != JsonValueKind.Null)
                {
                    Compare(member.Value, _options.GetTypeInfo(property.PropertyType), $"{path}/{member.Name}");
                }
                else if (!MayBeNull(property))
                {
                    differences.Add($"{path}/{member.Name}: is null, {type.Type.Name} says never");
                }
            }

            foreach (var missing in properties.Where(p => !p.IsExtensionData && !MayBeNull(p) && p.ShouldSerialize is null && !value.TryGetProperty(p.Name, out _)))
            {
                differences.Add($"{path}/{missing.Name}: is missing, {type.Type.Name} says always");
            }
        }

        private static bool MayBeNull(JsonPropertyInfo property) =>
            property.PropertyType.IsValueType ? Nullable.GetUnderlyingType(property.PropertyType) is not null : property.IsGetNullable;

        private void CompareScalar(JsonElement value, Type type, string path)
        {
            if (type == typeof(string) || type == typeof(Guid) || type.IsEnum)
            {
                Expect(value, JsonValueKind.String, path);
            }
            else if (type == typeof(bool))
            {
                Expect(value, value.ValueKind == JsonValueKind.False ? JsonValueKind.False : JsonValueKind.True, path);
            }
            else if (type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(decimal))
            {
                Expect(value, JsonValueKind.Number, path);
            }
        }

        private bool Expect(JsonElement value, JsonValueKind kind, string path)
        {
            if (value.ValueKind != kind)
            {
                differences.Add($"{(path.Length == 0 ? "/" : path)}: is {value.ValueKind}, not {kind}");
            }

            return value.ValueKind == kind;
        }

        private static bool IsText(Type type) =>
            type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
            || (type.IsValueType && !type.IsEnum && type != typeof(WpValue) && type.IsDefined(typeof(JsonConverterAttribute), false));
    }
}
