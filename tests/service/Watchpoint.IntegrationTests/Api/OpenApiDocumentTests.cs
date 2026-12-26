using System.Text.Json;
using Shouldly;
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
