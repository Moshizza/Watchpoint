using Microsoft.Net.Http.Headers;

namespace Watchpoint.Portal.Web;

/// <summary>
/// The pages (spec LPT §9.1): two of them, one for customers and partners and one for the staff, each with its own code. The page itself
/// chooses what to show for an address, so every address that belongs to nothing else gets it.
/// </summary>
internal static class Pages
{
    /// <summary>Where the staff's page begins; its sign-in ends there.</summary>
    public const string Staff = "/staff";

    /// <summary>Files whose name changes with their content.</summary>
    private const string Assets = "/assets";

    // An address here that nothing answers is a mistake, and not a page.
    private static readonly string[] _others = ["/api", "/health", Assets];

    public static void UsePageAssets(this WebApplication app) => app.UseWhen(context => context.Request.Path.StartsWithSegments(Assets, StringComparison.Ordinal), assets => assets.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = context =>
        {
            context.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            context.Context.Response.Headers.Remove(HeaderNames.Pragma);
        },
    }));

    public static void MapPages(this IEndpointRouteBuilder routes)
    {
        Map(Staff, "staff.html");
        Map(Staff + "/{**page}", "staff.html");
        Map("/{**page}", "index.html");

        void Map(string address, string file) => routes.MapMethods(address, [HttpMethods.Get, HttpMethods.Head], (HttpContext context, IWebHostEnvironment environment) =>
        {
            var path = context.Request.Path;
            var page = environment.WebRootFileProvider.GetFileInfo(file);
            return !page.Exists || _others.Any(other => path.StartsWithSegments(other, StringComparison.OrdinalIgnoreCase))
                ? Results.NotFound()
                : Results.Stream(page.CreateReadStream(), "text/html; charset=utf-8");
        }).AllowAnonymous().ExcludeFromDescription().WithOrder(int.MaxValue);
    }
}
