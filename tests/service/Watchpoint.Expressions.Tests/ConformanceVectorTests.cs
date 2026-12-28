using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Expressions.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Expressions.Tests;

/// <summary>
/// Runs the conformance vectors shared with the TypeScript implementation (spec EXP §9,
/// <c>tests/expressions/vectors</c>). With <c>WATCHPOINT_UPDATE_VECTORS=1</c> the test instead writes the
/// outputs of this implementation into the vectors (for new vectors; review the diff before committing).
/// </summary>
public class ConformanceVectorTests
{
    private const string DefaultNow = "2026-01-15T09:00:00.000Z";

    private static readonly ExpressionCompiler _compiler = new();
    private static readonly ParameterSchema _emptySchema = new(JsonDocument.Parse("{}").RootElement);

    private static readonly string[] _outputs = ["type", "ast", "diagnostics", "result", "evalError"];
    private static readonly string[] _given = ["ast", "result", "evalError"];

    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [Fact]
    public void EXP_C_001_All_conformance_vectors_pass()
    {
        var directory = FindVectorsDirectory();
        var update = Environment.GetEnvironmentVariable("WATCHPOINT_UPDATE_VECTORS") == "1";
        var environments = new Dictionary<string, ExpressionEnvironment>(StringComparer.Ordinal);
        var failures = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;

        foreach (var file in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            var vectors = JsonNode.Parse(File.ReadAllText(file))!.AsArray();
            foreach (var node in vectors)
            {
                var vector = node!.AsObject();
                var id = (string)vector["id"]!;
                ids.Add(id).ShouldBeTrue($"duplicate vector id {id}");
                count++;
                var envName = (string?)vector["env"] ?? "empty";
                if (!environments.TryGetValue(envName, out var env))
                {
                    env = LoadEnvironment(Path.Combine(directory, "environments", envName + ".json"));
                    environments[envName] = env;
                }

                var actual = Run(vector, env);
                if (update)
                {
                    foreach (var key in _outputs)
                    {
                        vector.Remove(key);
                        if (actual[key] is { } value)
                        {
                            vector[key] = value.DeepClone();
                        }
                    }
                }
                else
                {
                    foreach (var key in _outputs)
                    {
                        if (!JsonNode.DeepEquals(vector[key], actual[key]))
                        {
                            failures.Add($"{id} ({Path.GetFileName(file)}) {key}: expected {vector[key]?.ToJsonString(_json) ?? "none"}, got {actual[key]?.ToJsonString(_json) ?? "none"}");
                        }
                    }
                }
            }

            if (update)
            {
                File.WriteAllText(file, WriteVectors(vectors));
            }
        }

        count.ShouldBeGreaterThanOrEqualTo(400);
        failures.ShouldBeEmpty(string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// What is stored goes on with its attributes unchecked when they do not fit any more (spec EXP §4.5): checking less never changes what an expression gives. The vectors of the
    /// environment <c>attributes-unchecked</c> hold what the version before T2.08d gave.
    /// </summary>
    [Fact]
    public void EXP_U_064_An_expression_gives_the_same_with_its_attributes_unchecked()
    {
        var directory = FindVectorsDirectory();
        var environments = new Dictionary<string, ExpressionEnvironment>(StringComparer.Ordinal);
        var failures = new List<string>();
        var count = 0;
        foreach (var vector in Directory.GetFiles(directory, "*.json").SelectMany(f => JsonNode.Parse(File.ReadAllText(f))!.AsArray()).Select(v => v!.AsObject()).Where(v => v["ast"] is not null))
        {
            var name = (string?)vector["env"] ?? "empty";
            if (!environments.TryGetValue(name, out var env))
            {
                environments[name] = env = LoadEnvironment(Path.Combine(directory, "environments", name + ".json"), attributesUnchecked: true);
            }

            count++;
            var actual = Run(vector, env);
            failures.AddRange(_given.Where(key => !JsonNode.DeepEquals(vector[key], actual[key]))
                .Select(key => $"{vector["id"]} {key}: expected {vector[key]?.ToJsonString(_json) ?? "none"}, got {actual[key]?.ToJsonString(_json) ?? "none"}"));
        }

        count.ShouldBeGreaterThanOrEqualTo(400);
        failures.ShouldBeEmpty(string.Join(Environment.NewLine, failures));
    }

    /// <summary>One vector per line, so that diffs stay readable.</summary>
    private static string WriteVectors(JsonArray vectors)
    {
        var sb = new StringBuilder("[\n");
        for (var i = 0; i < vectors.Count; i++)
        {
            sb.Append("  ").Append(vectors[i]!.ToJsonString(_json)).Append(i + 1 < vectors.Count ? ",\n" : "\n");
        }

        return sb.Append("]\n").ToString();
    }

    private static JsonObject Run(JsonObject vector, ExpressionEnvironment env)
    {
        var source = (string)vector["source"]!;
        var expected = (string?)vector["expected"] == "any" ? ExpectedType.Any : ExpectedType.Bool;
        var result = _compiler.Compile(source, env, expected);
        var actual = new JsonObject();
        if (result.Diagnostics.Count > 0)
        {
            var diagnostics = new JsonArray();
            foreach (var d in result.Diagnostics)
            {
                var item = new JsonObject { ["code"] = d.Code, ["start"] = d.Start, ["length"] = d.Length };
                if (d.Severity == DiagnosticSeverity.Warning)
                {
                    item["severity"] = "warning";
                }

                // Exception messages of the regex engine are not portable between implementations.
                if (d.Code != ExpressionErrors.UnsupportedRegex || d.Args["feature"] is "lookaround" or "backreference")
                {
                    var args = new JsonObject();
                    foreach (var (key, value) in d.Args.OrderBy(a => a.Key, StringComparer.Ordinal))
                    {
                        args[key] = value switch
                        {
                            null => null,
                            int n => n,
                            string s => s,
                            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                        };
                    }

                    item["args"] = args;
                }

                diagnostics.Add(item);
            }

            actual["diagnostics"] = diagnostics;
        }

        if (!result.Success)
        {
            return actual;
        }

        var compiled = result.Expression!;
        actual["type"] = TypeToJson(compiled.ResultType);
        actual["ast"] = compiled.ToAstJson();
        var eval = compiled.Evaluate(BuildContext(vector["context"] as JsonObject));
        if (eval.ErrorCode is { } code)
        {
            actual["evalError"] = code;
        }
        else
        {
            actual["result"] = JsonNode.Parse(JsonSerializer.Serialize(eval.Value));
        }

        return actual;
    }

    private static JsonObject TypeToJson(ExprType type)
    {
        var obj = new JsonObject { ["kind"] = type.Kind.ToString().ToLowerInvariant() };
        if (type.ItemType is { } item)
        {
            obj["itemType"] = TypeToJson(item);
        }

        if (type.EnumValues is { Count: > 0 } values)
        {
            obj["enumValues"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)).ToArray());
        }

        return obj;
    }

    private static string FindVectorsDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "expressions", "vectors");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("tests/expressions/vectors not found above " + AppContext.BaseDirectory);
    }

    private static ExprType ParseType(JsonNode node)
    {
        var kind = Enum.Parse<ExprTypeKind>((string)node["kind"]!, ignoreCase: true);
        if (node["enumValues"] is JsonArray values)
        {
            return ExprType.EnumString(values.Select(v => (string)v!).ToList());
        }

        return kind == ExprTypeKind.List
            ? ExprType.ListOf(node["itemType"] is { } item ? ParseType(item) : ExprType.Unknown)
            : new ExprType(kind);
    }

    private static ExpressionEnvironment LoadEnvironment(string path, bool attributesUnchecked = false)
    {
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var types = new Dictionary<string, DeviceTypeDefinition>(StringComparer.Ordinal);
        if (root["types"] is JsonObject typeNodes)
        {
            foreach (var (id, typeNode) in typeNodes)
            {
                types[id] = BuildType(id, typeNode!.AsObject());
            }
        }

        IReadOnlyList<DeviceTypeDefinition> TypesOf(JsonNode? list) =>
            list is JsonArray ids ? ids.Select(i => types[(string)i!]).ToList() : [];

        var refs = new Dictionary<string, IReadOnlyList<DeviceTypeDefinition>>(StringComparer.Ordinal);
        if (root["refs"] is JsonObject refNodes)
        {
            foreach (var (name, list) in refNodes)
            {
                refs[name] = TypesOf(list);
            }
        }

        var variables = new Dictionary<string, ExprType>(StringComparer.Ordinal);
        if (root["variables"] is JsonObject variableNodes)
        {
            foreach (var (name, type) in variableNodes)
            {
                variables[name] = ParseType(type!);
            }
        }

        var functions = new Dictionary<string, ExprFunction>(StringComparer.Ordinal);
        if (root["functions"] is JsonObject functionNodes)
        {
            foreach (var (name, fn) in functionNodes)
            {
                functions[name] = new ExprFunction((int)fn!["argumentCount"]!, ParseType(fn["result"]!));
            }
        }

        var calendars = new HashSet<string>(StringComparer.Ordinal);
        if (root["calendars"] is JsonArray calendarNodes)
        {
            foreach (var key in calendarNodes)
            {
                calendars.Add((string)key!);
            }
        }

        return new ExpressionEnvironment
        {
            DeviceTypes = TypesOf(root["device"]),
            Refs = refs,
            Variables = variables,
            KnownCalendars = calendars,
            Functions = functions,
            Unavailable = (root["unavailable"]?.AsArray() ?? []).Select(u => (string)u!).ToHashSet(StringComparer.Ordinal),
            AttributesUnchecked = attributesUnchecked || ((bool?)root["attributesUnchecked"] ?? false),
        };
    }

    private static DeviceTypeDefinition BuildType(string id, JsonObject node)
    {
        var version = new SemVersion(1, 0, 0);
        var capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>();
        foreach (var cap in node["capabilities"]!.AsArray())
        {
            var capId = CapabilityId.FromTrusted((string)cap!);
            capabilities[capId] = new CapabilityUseDefinition(capId, version, false);
        }

        var properties = new Dictionary<PropertyPath, PropertyDefinition>();
        foreach (var (key, propNode) in node["properties"]!.AsObject())
        {
            var path = PropertyPath.FromTrusted(key);
            var enumValues = propNode!["enumValues"] is JsonArray values
                ? values.Select(v => new EnumValueDefinition((string)v!, Severity.Normal)).ToList()
                : [];
            properties[path] = new PropertyDefinition(
                path,
                (string)propNode["valueType"]!,
                enumValues,
                null, null, null, null,
                (string?)propNode["itemType"],
                null, false,
                new HistoryPolicy("all"),
                null, null, null);
        }

        var lineage = node["lineage"] is JsonArray parents
            ? parents.Select(p => new TypeRef(TypeId.FromTrusted((string)p!), version)).ToList()
            : [new TypeRef(TypeId.FromTrusted(id), version)];

        return new DeviceTypeDefinition
        {
            Ref = new TypeRef(TypeId.FromTrusted(id), version),
            Role = TypeRole.Device,
            Category = Category.AccessControl,
            Source = "standard",
            Lineage = lineage,
            Capabilities = capabilities,
            Properties = properties,
            Commands = new Dictionary<CommandPath, CommandDefinition>(),
            Events = new Dictionary<EventPath, EventDefinition>(),
            Attributes = node["attributes"] is { } attributes ? new ParameterSchema(JsonDocument.Parse(attributes.ToJsonString()).RootElement) : _emptySchema,
            AllowedChildTypes = [],
            LicenceClass = LicenceClass.Full,
            Display = new TypeDisplay(id, id, string.Empty),
            StateOverrides = [],
            DefaultAlarmRules = [],
            DefaultLinks = [],
        };
    }

    private static WpValue ReadValue(JsonNode node) => JsonSerializer.Deserialize<WpValue>(node.ToJsonString());

    private static VectorContext BuildContext(JsonObject? context)
    {
        var now = DateTimeOffset.Parse((string?)context?["now"] ?? DefaultNow, CultureInfo.InvariantCulture);
        var zone = SiteTimeZone.FromIana((string?)context?["timeZone"] ?? "UTC").Value;
        var result = new VectorContext(now, zone);
        if (context is null)
        {
            return result;
        }

        foreach (var (key, value) in context)
        {
            switch (key)
            {
                case "now":
                case "timeZone":
                    break;
                case "calendars":
                    foreach (var calendar in value!.AsArray())
                    {
                        result.ActiveCalendars.Add((string)calendar!);
                    }

                    break;
                case "functions":
                    foreach (var (name, fn) in value!.AsObject())
                    {
                        result.Functions[name] = ReadValue(fn!);
                    }

                    break;
                case "methods":
                    var device = result.Object("device");
                    foreach (var (method, byArgument) in value!.AsObject())
                    {
                        foreach (var (argument, methodResult) in byArgument!.AsObject())
                        {
                            device.Methods[(method, argument)] = ReadValue(methodResult!);
                        }
                    }

                    break;
                default:
                    var obj = result.Object(key);
                    foreach (var (member, memberValue) in value!.AsObject())
                    {
                        obj.Members[member] = ReadValue(memberValue!);
                    }

                    break;
            }
        }

        return result;
    }

    private sealed class VectorContext(DateTimeOffset now, SiteTimeZone zone) : IEvaluationContext
    {
        private readonly Dictionary<string, VectorObject> _variables = new(StringComparer.Ordinal);

        public DateTimeOffset Now { get; } = now;

        public SiteTimeZone SiteTimeZone { get; } = zone;

        public HashSet<string> ActiveCalendars { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, WpValue> Functions { get; } = new(StringComparer.Ordinal);

        public VectorObject Object(string name)
        {
            if (!_variables.TryGetValue(name, out var obj))
            {
                obj = new VectorObject();
                _variables[name] = obj;
            }

            return obj;
        }

        public bool TryGetVariable(string name, out IExprObject value)
        {
            var found = _variables.TryGetValue(name, out var obj);
            value = obj!;
            return found;
        }

        public bool InSchedule(string calendarKey, DateTimeOffset at) => ActiveCalendars.Contains(calendarKey);

        public bool TryCallFunction(string name, IReadOnlyList<WpValue> arguments, out WpValue result) =>
            Functions.TryGetValue(name, out result);
    }

    /// <summary>Members by dotted path; methods by name and first string argument.</summary>
    private sealed class VectorObject : IExprObject
    {
        public Dictionary<string, WpValue> Members { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string Method, string Argument), WpValue> Methods { get; } = [];

        public bool TryGetMember(string name, out WpValue value) => Members.TryGetValue(name, out value);

        public bool HasMember(string name) => Members.TryGetValue(name, out var v) && v.Kind != WpValueKind.Null;

        public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
        {
            var argument = arguments.Count > 0 && arguments[0].Kind == WpValueKind.String ? arguments[0].AsString() : string.Empty;
            return Methods.TryGetValue((name, argument), out result);
        }
    }
}
