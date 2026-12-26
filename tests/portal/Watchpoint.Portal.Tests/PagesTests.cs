using System.Net;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>How the portal serves its pages, and the document from which they have their types (spec LPT §9.1).</summary>
public sealed class PagesTests(PortalDatabase database) : IClassFixture<PortalDatabase>
{
    private const string Update = "PORTAL_UPDATE_OPENAPI";

    [Fact]
    public async Task LPT_U_106_Every_address_shows_a_page_and_the_staff_has_one_of_its_own()
    {
        var root = Directory.CreateTempSubdirectory("wp-pages-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "assets"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "index.html"), "<p>customers", PortalHarness.Ct);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "staff.html"), "<p>staff", PortalHarness.Ct);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "assets", "a-1.js"), "1", PortalHarness.Ct);
            await using var portal = await PortalHarness.StartAsync(database, pages: root.FullName);
            using var browser = portal.Browser();
            foreach (var (address, text) in new[] { ("/", "customers"), ("/sign-in", "customers"), ("/sites/1.2", "customers"), ("/staffs", "customers"), ("/staff", "staff"), ("/staff/", "staff"), ("/staff/requests/7", "staff") })
            {
                using var page = await browser.SendAsync(HttpMethod.Get, address);
                page.StatusCode.ShouldBe(HttpStatusCode.OK, address);
                (await page.Content.ReadAsStringAsync(PortalHarness.Ct)).ShouldEndWith(text, customMessage: address);
                page.Content.Headers.ContentType!.ToString().ShouldBe("text/html; charset=utf-8");
                page.Headers.CacheControl!.NoStore.ShouldBeTrue();

                // 'unsafe-inline' and the like would let a text that somebody typed run as a program.
                var policy = page.Headers.GetValues("Content-Security-Policy").Single();
                policy.ShouldNotContain("unsafe");
                policy.ShouldContain("default-src 'none'; script-src 'self'; style-src 'self';");
            }

            using var asset = await browser.SendAsync(HttpMethod.Get, "/assets/a-1.js");
            asset.Headers.CacheControl!.ToString().ShouldBe("public, max-age=31536000, immutable");
            asset.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
            foreach (var address in new[] { "/api/v1/nothing", "/api", "/API/v1/nothing", "/health/nothing", "/assets/a-2.js", "/assets/%2e%2e%2findex.html" })
            {
                (await browser.StatusAsync(HttpMethod.Get, address)).ShouldBe(HttpStatusCode.NotFound, address);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LPT_U_107_The_document_of_the_interface_is_the_committed_one()
    {
        await using var portal = await PortalHarness.StartAsync(database, services: services => services.AddOpenApi("v1", options => options.AddSchemaTransformer((schema, _, _) =>
        {
            // The portal reads a number also from a text, but it writes numbers.
            if (schema.Type is { } type && (type & (JsonSchemaType.Integer | JsonSchemaType.Number)) != 0)
            {
                (schema.Type, schema.Pattern) = (type & ~JsonSchemaType.String, null);
            }

            return Task.CompletedTask;
        }).AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo { Title = "Watchpoint licensing portal", Version = "1" };
            document.Servers = [];
            return Task.CompletedTask;
        })));
        var document = await portal.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1").GetOpenApiDocumentAsync(PortalHarness.Ct);
        // The generator does not promise an order.
        foreach (var operation in document.Paths.Values.SelectMany(path => path.Operations!.Values).Where(o => o.Parameters is { Count: > 1 }))
        {
            operation.Parameters = [.. operation.Parameters!.OrderBy(p => p.Name, StringComparer.Ordinal)];
        }

        using var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        document.SerializeAsV31(new OpenApiJsonWriter(text));
        var generated = text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        var file = Path.Combine(SeparationTests.Root(), "src", "portal", "ui", "openapi", "v1.json");
        if (Environment.GetEnvironmentVariable(Update) == "1")
        {
            await File.WriteAllTextAsync(file, generated, PortalHarness.Ct);
        }

        (await File.ReadAllTextAsync(file, PortalHarness.Ct)).ShouldBe(generated, $"the interface changed: run this test with {Update}=1, then `pnpm --filter @watchpoint/portal-ui gen:api`");
        generated.ShouldContain("\"operationId\": \"getSession\"");
    }
}
