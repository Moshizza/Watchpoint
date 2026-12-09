using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Watchpoint.Host;

/// <summary>Generates the OpenAPI document of the composed host (spec API §5.7, API-I-015).</summary>
public static class OpenApiExport
{
    /// <summary>The document as indented JSON (OpenAPI 3.1), with a final newline.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The JSON text.</returns>
    public static async Task<string> GenerateAsync(CancellationToken ct)
    {
        await using var app = Program.ComposeForInspection();

        // The endpoints reach the global endpoint data source (read by ApiExplorer) when the routing pipeline is built.
        app.UseRouting();
        app.UseEndpoints(_ => { });
        var provider = app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync(ct).ConfigureAwait(false);
        StabilizeParameterOrder(document);
        using var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        document.SerializeAsV31(new OpenApiJsonWriter(text));
        return text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    // ASP.NET Core's generator orders each operation's parameters by the backing endpoint
    // metadata's own enumeration, which is not guaranteed stable under concurrent test-host
    // startup (API-I-015 was observed flipping between CI runs on main, never locally in a
    // serial run). The document is otherwise fully deterministic, so re-sorting each
    // operation's parameters by (location, name) removes the only source of variance.
    private static void StabilizeParameterOrder(OpenApiDocument document)
    {
        foreach (var pathItem in document.Paths.Values)
        {
            if (pathItem?.Operations is not { } operations)
            {
                continue;
            }

            foreach (var operation in operations.Values)
            {
                if (operation.Parameters is not { Count: > 1 } parameters)
                {
                    continue;
                }

                var sorted = parameters.OrderBy(p => p.In?.ToString() ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
                parameters.Clear();
                foreach (var parameter in sorted)
                {
                    parameters.Add(parameter);
                }
            }
        }
    }
}
