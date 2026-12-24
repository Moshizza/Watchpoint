using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// Every setting a connector reads is declared in its settings schema: the API refuses a top-level field that is not, and
/// the form does not show it (T4.06c). Names are compared, not paths, in the sources listed here.
/// </summary>
public sealed class ConnectorSettingsRules
{
    // Per connector folder: the source file and the class or method that reads the settings, and the known gaps.
    private static readonly Dictionary<string, (string File, string Member, string[] Undeclared)> _readers = new(StringComparer.Ordinal)
    {
        // The members of a unit: "units" declares no items (to be declared by the owner of the Modbus connector).
        ["Watchpoint.Integration.Modbus"] = ("src/ModbusConnector.cs", "ParseSettings",
            ["unitId", "template", "offset", "prefix", "maxGap", "maxRegisters", "customNames", "exclude"]),
        ["Watchpoint.Integration.Mqtt"] = ("src/MqttSettingsParser.cs", "MqttSettingsParser", []),
        ["Watchpoint.Integration.Ping"] = ("src/Targets.cs", "PingSettingsParser", []),
        // The members of a failure: "failures" declares no items.
        ["Watchpoint.Integration.Simulator"] = ("Mapping/SimMapping.cs", "ParseSettings", ["command", "probability"]),
        ["Watchpoint.Integration.Snmp"] = ("src/SnmpSettings.cs", "SnmpSettingsParser", []),
    };

    private static readonly HashSet<string> _readingMethods = new(StringComparer.Ordinal)
    {
        "TryGetProperty", "GetProperty", "Present", "Object", "Text", "Flag", "String", "Enum", "Int", "Number", "Bool", "Duration", "Array", "Strings",
    };

    [Fact]
    public void INT_U_046_Every_setting_a_connector_reads_is_declared_in_its_schema()
    {
        var integrations = Path.Combine(RepositoryPaths.Root, "src", "integrations");
        var problems = new List<string>();
        var checkedConnectors = new List<string>();
        foreach (var folder in Directory.EnumerateDirectories(integrations))
        {
            var manifestPath = Path.Combine(folder, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            var name = Path.GetFileName(folder);
            using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var declared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var connector in manifest.RootElement.GetProperty("connectors").EnumerateArray())
            {
                using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, connector.GetProperty("settingsSchema").GetString()!)));
                Declared(schema.RootElement, declared);
            }

            checkedConnectors.Add(name);
            if (!_readers.TryGetValue(name, out var reader))
            {
                problems.Add($"{name}: say which source reads its settings");
                continue;
            }

            var read = Read(Path.Combine(folder, reader.File), reader.Member);
            read.ShouldNotBeEmpty($"{name}: {reader.Member} reads nothing, the list above is out of date");
            problems.AddRange(read.Except(declared).Except(reader.Undeclared).Select(setting => $"{name}: '{setting}' is read but not declared"));
            problems.AddRange(reader.Undeclared.Where(gap => declared.Contains(gap) || !read.Contains(gap))
                .Select(gap => $"{name}: '{gap}' is no longer a gap, remove it from the list"));
        }

        checkedConnectors.Order().ShouldBe(_readers.Keys.Order());
        problems.ShouldBeEmpty();
    }

    private static void Declared(JsonElement schema, HashSet<string> names)
    {
        if (schema.TryGetProperty("properties", out var properties))
        {
            foreach (var property in properties.EnumerateObject())
            {
                names.Add(property.Name);
                Declared(property.Value, names);
            }
        }

        foreach (var items in new[] { "items", "x-wp-items" })
        {
            if (schema.TryGetProperty(items, out var item))
            {
                Declared(item, names);
            }
        }
    }

    /// <summary>The names <paramref name="member"/> reads: the first text of a reading call, and <c>["name"]</c>.</summary>
    private static HashSet<string> Read(string file, string member)
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
        var scopes = root.DescendantNodes().Where(n => n switch
        {
            TypeDeclarationSyntax type => type.Identifier.Text == member,
            MethodDeclarationSyntax method => method.Identifier.Text == member,
            _ => false,
        });

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in scopes.SelectMany(s => s.DescendantNodes()))
        {
            var arguments = node switch
            {
                InvocationExpressionSyntax call when _readingMethods.Contains(Name(call.Expression)) => call.ArgumentList.Arguments,
                ElementAccessExpressionSyntax index => index.ArgumentList.Arguments,
                _ => default,
            };
            var literal = arguments.Select(a => a.Expression).OfType<LiteralExpressionSyntax>()
                .FirstOrDefault(l => l.IsKind(SyntaxKind.StringLiteralExpression));
            if (literal is not null)
            {
                names.Add(literal.Token.ValueText);
            }
        }

        return names;
    }

    private static string Name(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        SimpleNameSyntax name => name.Identifier.Text,
        _ => "",
    };
}
