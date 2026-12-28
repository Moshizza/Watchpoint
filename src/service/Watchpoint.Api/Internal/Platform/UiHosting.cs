using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Api.Internal.Platform;

/// <summary>
/// Static hosting of the UI bundles on the node (spec DSK §5): <c>/app/desktop/</c> and <c>/app/web/</c> from the
/// install's <c>ui/</c> folder, with a strict CSP and cache headers; <c>/</c> redirects to the web client, in
/// Development to the desktop bundle. The bundles are public code: all authorisation stays server-side.
/// </summary>
internal static partial class UiHosting
{
    /// <summary>Hashed build output (Vite <c>assets/</c>): cached for a year.</summary>
    public const string ImmutableCache = "public, max-age=31536000, immutable";

    /// <summary>Everything else (index.html first): revalidated on every load so a node upgrade is picked up.</summary>
    public const string NoCache = "no-cache";

    /// <summary>Browser features the UI never uses (fullscreen stays allowed for the operator console).</summary>
    public const string PermissionsPolicy =
        "accelerometer=(), autoplay=(self), bluetooth=(), camera=(), clipboard-read=(), display-capture=(), fullscreen=(self), " +
        "geolocation=(), gyroscope=(), hid=(), magnetometer=(), microphone=(), midi=(), payment=(), serial=(), usb=(), xr-spatial-tracking=()";

    private static readonly (string Path, string Folder)[] _bundles = [("/app/desktop", "desktop"), (WebClientOptions.AppPath, "web")];

    /// <summary>
    /// HSTS (spec WEB §7) when switched on, for the public address only: a browser that opens a node by another name, with a certificate it
    /// does not know, would otherwise be locked out of it for a year.
    /// </summary>
    public static void UseHsts(IApplicationBuilder app, WebClientOptions web)
    {
        if (!web.Hsts || web.PublicUrl is not { } url)
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (context.Request.IsHttps && string.Equals(context.Request.Host.Host, url.IdnHost, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
            }

            await next(context);
        });
    }

    public static void Use(IApplicationBuilder app, string? uiRoot, bool isProduction, WebClientOptions web)
    {
        var root = string.IsNullOrWhiteSpace(uiRoot) ? Path.Combine(AppContext.BaseDirectory, "ui") : Path.GetFullPath(uiRoot);
        var webIndex = Path.Combine(root, "web", "index.html");
        var start = !isProduction ? "/app/desktop/" : web.Enabled && File.Exists(webIndex) ? WebClientOptions.AppPath + "/" : null;
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (start is not null && path == "/" && HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.Redirect(start);
                return;
            }

            // A page of the web client (a link of a notification, a reload): the app shows it, the node knows index.html only.
            if (HttpMethods.IsGet(context.Request.Method) && path.StartsWithSegments(WebClientOptions.AppPath, StringComparison.Ordinal, out var page)
                && page.Value is { Length: > 1 } route && !route.StartsWith("/assets/", StringComparison.Ordinal) && !Path.HasExtension(route))
            {
                context.Request.Path = WebClientOptions.AppPath + "/index.html";
            }

            if (path.StartsWithSegments("/app", StringComparison.Ordinal))
            {
                context.Response.OnStarting(() =>
                {
                    ApplySecurityHeaders(context);
                    return Task.CompletedTask;
                });
            }

            await next(context);
        });

        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
        // Fonts and encodings the reader of PDFs in the desktop bundle asks for (SYN §9.3).
        contentTypes.Mappings[".pfb"] = "application/x-font-type1";
        contentTypes.Mappings[".bcmap"] = "application/octet-stream";
        foreach (var (requestPath, folder) in _bundles.Where(b => web.Enabled || b.Path != WebClientOptions.AppPath))
        {
            var directory = Path.Combine(root, folder);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            var files = new PhysicalFileProvider(directory);
            app.UseDefaultFiles(new DefaultFilesOptions { RequestPath = requestPath, FileProvider = files, DefaultFileNames = ["index.html"] });
            app.UseStaticFiles(new StaticFileOptions
            {
                RequestPath = requestPath,
                FileProvider = files,
                ContentTypeProvider = contentTypes,
                ServeUnknownFileTypes = false,
                OnPrepareResponse = file =>
                {
                    var cache = file.Context.Request.Path.StartsWithSegments(requestPath + "/assets", StringComparison.Ordinal) ? ImmutableCache : NoCache;
                    file.Context.Response.Headers[HeaderNames.CacheControl] = cache;
                },
            });
        }
    }

    /// <summary>The CSP of spec DSK §5; the live hub's WebSocket origin is spelled out for engines without CSP3 <c>'self'</c> for ws.</summary>
    public static string ContentSecurityPolicy(HttpRequest request)
    {
        var host = request.Host.ToUriComponent();
        var socket = HostPattern().IsMatch(host) ? $" {(request.IsHttps ? "wss" : "ws")}://{host}" : string.Empty;
        // Never our own origin: a page framed from it could act as the person looking at it. None named: no entry.
        var own = $"{request.Scheme}://{host}";
        var frames = (request.HttpContext.RequestServices?.GetServices<IFrameSources>() ?? [])
            .SelectMany(s => s.Origins).Where(o => !string.Equals(o, own, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        return (frames.Count == 0 ? string.Empty : $"frame-src {string.Join(' ', frames)}; ") + "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' blob:; " +
            $"connect-src 'self'{socket}; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";
    }

    private static void ApplySecurityHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers[HeaderNames.ContentSecurityPolicy] = ContentSecurityPolicy(context.Request);
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = PermissionsPolicy;
        headers[HeaderNames.XFrameOptions] = "DENY";
    }

    // A host name, IPv4 or bracketed IPv6 with an optional port: anything else (a forged Host header) stays out of the CSP.
    [GeneratedRegex(@"^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.-]+)(:[0-9]{1,5})?$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex HostPattern();
}
