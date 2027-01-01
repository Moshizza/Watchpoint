using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// The values of enums have one spelling in JSON, the one of the API (spec CFG §4): what a module stores leaves the service as it was written. A context whose own options write
/// numbers is used through <c>WatchpointJson.Create</c>, which writes camelCase.
/// </summary>
public sealed class EnumSpellingTests
{
    /// <summary>The contexts that write something else, with the reason.</summary>
    private static readonly Dictionary<string, string> _others = new(StringComparer.Ordinal)
    {
        ["ConfigJsonContext"] = "columns and messages between the nodes, read by this context only; the documents in them are kept as they are",
        ["AuditJsonContext"] = "the text of a record is part of its checksum: it must not change",
    };

    [Fact]
    public void CFG_U_184_Every_writer_of_JSON_writes_the_values_of_enums_in_camelCase()
    {
        var wrong = new List<string>();
        var written = 0;
        foreach (var context in Contexts())
        {
            var options = ((JsonSerializerContext)context.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!).Options;
            foreach (var type in context.GetProperties().Select(p => p.PropertyType).Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsonTypeInfo<>))
                .Select(t => t.GenericTypeArguments[0]).Where(t => t.IsEnum))
            {
                var info = options.GetTypeInfo(type);
                written++;
                var bad = Enum.GetValues(type).Cast<object>().Select(v => JsonSerializer.Serialize(v, info)).FirstOrDefault(v => v[0] == '"' && char.IsUpper(v[1]));
                if (bad is not null)
                {
                    wrong.Add($"{context.Name}: {type.Name} {bad}");
                }
            }
        }

        written.ShouldBeGreaterThan(20);
        wrong.Where(w => !_others.ContainsKey(w[..w.IndexOf(':', StringComparison.Ordinal)])).ShouldBeEmpty();
        _others.Keys.Where(k => !wrong.Exists(w => w.StartsWith(k + ":", StringComparison.Ordinal))).ShouldBeEmpty("an exception that is not one any more");
    }

    private static IEnumerable<Type> Contexts() => Directory.EnumerateFiles(AppContext.BaseDirectory, "Watchpoint.*.dll").Select(Path.GetFileNameWithoutExtension)
        .Where(n => n != "Watchpoint.ArchitectureTests" && !n!.StartsWith("Watchpoint.Testing", StringComparison.Ordinal))
        .SelectMany(n => Types(Assembly.Load(n!))).Where(t => t.IsSubclassOf(typeof(JsonSerializerContext)));

    private static IEnumerable<Type> Types(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.OfType<Type>();
        }
    }
}
