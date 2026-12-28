using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Host;
using Xunit;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>The committed OpenAPI document is the generated one (spec API §5.7).</summary>
[Trait("layer", "I")]
[Trait("spec", "API")]
public sealed class OpenApiDocumentTests
{
    [Fact]
    public async Task API_I_015_OpenAPI_document_generated_equals_committed_file()
    {
        var committed = Path.Combine(RepositoryRoot(), "src", "ui", "packages", "api-client", "openapi", "v1.json");
        File.Exists(committed).ShouldBeTrue("run: dotnet run --project tools/export-openapi");

        var generated = await OpenApiExport.GenerateAsync(TestContext.Current.CancellationToken);

        (await File.ReadAllTextAsync(committed, TestContext.Current.CancellationToken)).Replace("\r\n", "\n", StringComparison.Ordinal)
            .ShouldBe(generated, "the API changed: regenerate with `dotnet run --project tools/export-openapi` and commit the file");
        generated.ShouldContain("\"operationId\": \"Devices_ListDevices\"");
        generated.ShouldContain("\"x-wp-permission\": \"config.registry.edit\"");
        generated.ShouldContain("\"x-wp-idempotent\": true");
    }

    [Fact]
    public async Task API_I_027_Every_operation_that_changes_the_configuration_is_for_the_desktop_only()
    {
        using var document = JsonDocument.Parse(await OpenApiExport.GenerateAsync(TestContext.Current.CancellationToken));
        var changes = document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(method => method.Name is "post" or "put" or "patch" or "delete")
            .Where(method => method.Value.TryGetProperty("x-wp-permission", out var permission) && permission.GetString()!.StartsWith("config.", StringComparison.Ordinal))
            .ToList();

        changes.Count.ShouldBeGreaterThan(50);
        changes.Where(method => !method.Value.TryGetProperty("x-wp-config", out _)).Select(method => method.Value.GetProperty("operationId").GetString())
            .ShouldBeEmpty("a right to configure is not enough on the web or a mobile (API §5.3): add .ConfigurationEndpoint()");
    }

    [Fact]
    public async Task API_I_030_Every_operation_names_its_good_answer()
    {
        using var document = JsonDocument.Parse(await OpenApiExport.GenerateAsync(TestContext.Current.CancellationToken));
        var operations = document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(method => method.Value))
            .Where(operation => operation.ValueKind == JsonValueKind.Object && operation.TryGetProperty("operationId", out _))
            .ToDictionary(operation => operation.GetProperty("operationId").GetString()!, NamesItsAnswer, StringComparer.Ordinal);
        var silent = operations.Where(o => !o.Value).Select(o => o.Key).ToHashSet(StringComparer.Ordinal);

        operations.Count.ShouldBeGreaterThan(300);
        silent.Where(o => !AnswersToName.Never.ContainsKey(o) && !AnswersToName.NotYet.Contains(o))
            .ShouldBeEmpty("the interface cannot know what these answer (API §5.7): add .Produces<T>() for every good answer, .Produces(204) for one without a body");
        AnswersToName.Never.Keys.Concat(AnswersToName.NotYet).Where(o => !silent.Contains(o))
            .ShouldBeEmpty("these name their answer now: take them out of AnswersToName");
    }

    [Fact]
    public async Task API_I_031_Two_types_with_one_name_in_the_document_look_the_same()
    {
        await using var app = Watchpoint.Host.Program.ComposeForInspection();
        var named = new Dictionary<string, (Type Type, string Fields)>(StringComparer.Ordinal);
        var different = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Type>();
        var open = new Queue<Type>(((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints)
            .SelectMany(e => e.Metadata.OfType<IProducesResponseTypeMetadata>()).Select(m => m.Type).OfType<Type>().Where(t => t != typeof(void)));
        while (open.TryDequeue(out var type))
        {
            if (!seen.Add(type))
            {
                continue;
            }

            var info = ApiJson.Options.GetTypeInfo(type);
            if (info.ElementType is { } element)
            {
                open.Enqueue(element);
            }

            if (info.Kind != JsonTypeInfoKind.Object || type.IsGenericType)
            {
                info.Properties.ToList().ForEach(p => open.Enqueue(p.PropertyType));
                continue;
            }

            var fields = string.Join(", ", info.Properties.Select(p => $"{p.Name}: {p.PropertyType.Name}").Order(StringComparer.Ordinal));
            if (!named.TryAdd(type.Name, (type, fields)) && named[type.Name].Fields != fields)
            {
                different.Add($"{type.Name}: {named[type.Name].Type.FullName} and {type.FullName}");
            }

            info.Properties.ToList().ForEach(p => open.Enqueue(p.PropertyType));
        }

        named.Count.ShouldBeGreaterThan(50);
        different.ShouldBeEmpty("the document has one entry for each name, so one of them would be described as the other: give one another name");
    }

    [Fact]
    public void API_I_032_Every_test_project_that_hosts_endpoints_checks_their_answers()
    {
        var hosts = Directory.GetFiles(Path.Combine(RepositoryRoot(), "tests", "service"), "*.csproj", SearchOption.AllDirectories)
            .Where(project => Directory.EnumerateFiles(Path.GetDirectoryName(project)!, "*.cs", SearchOption.AllDirectories)
                .Any(file => File.ReadAllText(file) is var text && text.Contains("WebApplication.Create", StringComparison.Ordinal) && text.Contains("Watchpoint.", StringComparison.Ordinal)))
            .ToList();

        hosts.Count.ShouldBeGreaterThan(10);
        hosts.Where(project => !File.ReadAllText(project).Contains("AnswerTypesModule.cs", StringComparison.Ordinal)).Select(Path.GetFileName)
            .ShouldBeEmpty("their hosts do not see a wrong description: compile ../Watchpoint.Testing.Api/Module/AnswerTypesModule.cs (API §5.7)");
    }

    // 204 has no body, nor has a 202 that names no type (the test hosts compare it); every other good answer has a schema.
    private static bool NamesItsAnswer(JsonElement operation)
    {
        var good = operation.GetProperty("responses").EnumerateObject().Where(r => r.Name.StartsWith('2')).ToList();
        return good.Count > 0 && good.All(r => r.Name == "204" || (r.Name == "202" && !r.Value.TryGetProperty("content", out _))
            || (r.Value.TryGetProperty("content", out var content) && content.EnumerateObject().Any(c => c.Value.TryGetProperty("schema", out _))));
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
