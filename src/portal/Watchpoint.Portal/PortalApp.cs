using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Notifications;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Push;
using Watchpoint.Portal.Renewals;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Review;
using Watchpoint.Portal.SignIn;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal;

/// <summary>Builds the portal (spec LPT). It faces the internet: what is not opened here on purpose stays closed.</summary>
internal static class PortalApp
{
    /// <summary>A file here is a setting: its name is the key (<c>Portal__Mail__Password</c>) and its text the value.</summary>
    public const string SecretFiles = "/run/secrets";

    private const long LongestRequest = 256 * 1024;

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddKeyPerFile(SecretFiles, optional: true);
        configure?.Invoke(builder);
        var settings = builder.Configuration.GetSection(PortalOptions.Section).Get<PortalOptions>() ?? new PortalOptions();
        if (!Uri.TryCreate(settings.PublicUrl, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Portal:PublicUrl must be the https address of the portal.");
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = LongestRequest;
        });

        // No request log: the framework's own lines would hold addresses and queries.
        builder.Services.AddSerilog(log => log
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .WriteTo.Console(new Serilog.Formatting.Json.JsonFormatter()));

        AddServices(builder, settings);
        Telemetry.Add(builder.Services, settings.Telemetry);
        var app = builder.Build();
        Use(app, address);
        return app;
    }

    private static void AddServices(WebApplicationBuilder builder, PortalOptions settings)
    {
        var services = builder.Services;
        services.Configure<PortalOptions>(builder.Configuration.GetSection(PortalOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContext<PortalDbContext>((provider, options) =>
            PortalDbContext.Configure(options, provider.GetRequiredService<IConfiguration>().GetConnectionString("Portal")));

        var protection = services.AddDataProtection().SetApplicationName("Watchpoint.Portal");
        if (settings.KeysFolder is { Length: > 0 } folder)
        {
            protection.PersistKeysToFileSystem(new DirectoryInfo(folder));
        }
        else if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException("Portal:KeysFolder is not set: without the keys nobody's second factor can be read after a restart.");
        }

        services.Configure<PasswordHasherOptions>(options => options.IterationCount = SignInService.PasswordHashing().IterationCount);
        services.AddIdentityCore<PortalUser>(options =>
            {
                options.User.AllowedUserNameCharacters = null!; // the user name is the e-mail address
                options.Password.RequiredLength = 12;
                options.Password.RequireDigit = options.Password.RequireLowercase = options.Password.RequireUppercase = options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredUniqueChars = 5;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.Tokens.PasswordResetTokenProvider = TokenOptions.DefaultProvider;
            })
            .AddEntityFrameworkStores<PortalDbContext>()
            .AddTokenProvider<DataProtectorTokenProvider<PortalUser>>(TokenOptions.DefaultProvider);
        services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = TimeSpan.FromHours(24));

        services.AddScoped<SessionStore>();
        services.AddScoped<SignInService>();
        services.AddScoped<StaffSignIn>();
        services.AddScoped<AccountService>();
        services.AddScoped<ServiceAccounts>();
        services.AddScoped<OrderService>();
        services.AddScoped<SiteRegister>();
        services.AddScoped<SiteService>();
        services.AddScoped<RequestIntake>();
        services.AddScoped<RequestChecks>();
        services.AddScoped<ReviewService>();
        services.AddScoped<CheckInService>();
        services.AddScoped<IssueService>();
        services.AddScoped<ReportService>();
        services.AddSingleton<SignerClient>();
        services.AddSingleton<PushKey>();
        services.AddScoped<PushCodes>();
        services.AddHttpClient(RevocationNotices.Client, client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(provider => provider.GetKeyedService<HttpMessageHandler>(RevocationNotices.Client) ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<RevocationNotices>();
        services.AddHostedService(provider => provider.GetRequiredService<RevocationNotices>());
        services.TryAddSingleton(new ProductReader(LicenceDocument.Parse));
        services.TryAddSingleton(new ProductAnswerReader(CheckInAnswerDocument.Verify));
        services.AddSingleton<AnswerKey>();
        services.TryAddSingleton<IMailSender, SmtpMailSender>();
        services.AddSingleton<MailQueue>();
        services.AddHostedService(provider => provider.GetRequiredService<MailQueue>());
        services.AddSingleton<ReminderService>();
        services.AddHostedService(provider => provider.GetRequiredService<ReminderService>());

        var authentication = services.AddAuthentication(SessionAuthentication.Name)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthentication>(SessionAuthentication.Name, null);
        if (settings.StaffSignIn.Authority is { Length: > 0 })
        {
            authentication.AddOpenIdConnect(StaffSignIn.Name, options => StaffSignIn.Configure(options, settings.StaffSignIn));
        }

        var authorization = services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build());
        foreach (var permission in Enum.GetValues<Permission>())
        {
            authorization.AddPolicy(permission.ToString(), policy => policy.RequireAuthenticatedUser().RequireAssertion(context =>
                context.Resource is HttpContext http && http.Features.Get<Actor>()?.May(permission) == true));
        }

        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-Csrf-Token";
            options.FormFieldName = "unused";
            options.Cookie.Name = "__Host-portal-csrf";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
        });
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => PerAddress(context, settings.RequestsPerMinute, TimeSpan.FromMinutes(1)));
            limiter.AddPolicy(Endpoints.SignInLimit, context => PerAddress(context, settings.SignInsPerMinute, TimeSpan.FromMinutes(1)));
            limiter.AddPolicy(SiteEndpoints.RequestLimit, context => PerAddress(context, settings.SiteRequestsPerHour, TimeSpan.FromHours(1)));
        });
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = settings.KnownProxies.Length > 0 ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto : ForwardedHeaders.None;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var proxy in settings.KnownProxies)
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy));
            }
        });
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
            options.SerializerOptions.MaxDepth = 16;
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        });
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
        services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(365));
        services.AddProblemDetails();
        services.AddHealthChecks().AddCheck<DatabaseHealth>("database", tags: ["ready"]);
    }

    private static void Use(WebApplication app, Uri address)
    {
        app.UseForwardedHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseHsts();
        app.Use(async (context, next) =>
        {
            // Links and cookies are for this host and https only, so anything else is a mistake or worse. Behind a proxy that ends
            // TLS, https is known from its header, which counts when Portal:KnownProxies names the proxy.
            if (!context.Request.Path.StartsWithSegments("/health", StringComparison.Ordinal)
                && (!context.Request.IsHttps || !string.Equals(context.Request.Host.Host, address.Host, StringComparison.OrdinalIgnoreCase)))
            {
                context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                return;
            }

            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers.CacheControl = "no-cache, no-store";
            headers.Pragma = "no-cache";
            await next();
        });
        app.UsePageAssets();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(CheckCsrfAsync);
        app.MapHealthChecks("/health/live", new() { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
        app.MapPortal();
        app.MapOrders();
        app.MapSites();
        app.MapReview();
        app.MapLicences();
        app.MapReports();
        app.MapPages();
    }

    // Every change made with the browser's cookies needs the token that only the portal's own pages can read. A service account has none,
    // and a site signs what it sends.
    private static async Task CheckCsrfAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint() is { } endpoint && endpoint.Metadata.GetMetadata<ForSites>() is null && !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && context.Features.Get<Actor>() is not { IsService: true }
            && !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
        {
            await Problems.Csrf.ToResult().ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    // One home or office has a whole /64 of IPv6 addresses, so that counts as one.
    private static RateLimitPartition<string> PerAddress(HttpContext context, int permits, TimeSpan window)
    {
        var from = context.Connection.RemoteIpAddress ?? IPAddress.None;
        from = from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from;
        var key = from.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? Convert.ToHexString(from.GetAddressBytes().AsSpan(0, 8)) : from.ToString();
        return RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions { PermitLimit = permits, Window = window, SegmentsPerWindow = 6 });
    }
}
