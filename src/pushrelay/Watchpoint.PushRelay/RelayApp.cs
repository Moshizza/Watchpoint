using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;
using Watchpoint.PushRelay.Push;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Sites;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Tokens;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay;

/// <summary>Builds the relay (spec PSH §3). It faces the internet and keeps as little as it can.</summary>
internal static class RelayApp
{
    /// <summary>A file here is a setting: its name is the key (<c>PushRelay__TokenKey</c>) and its text the value.</summary>
    public const string SecretFiles = "/run/secrets";

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddKeyPerFile(SecretFiles, optional: true);
        configure?.Invoke(builder);
        var settings = builder.Configuration.GetSection(RelayOptions.Section).Get<RelayOptions>() ?? new RelayOptions();
        if (settings.PublicUrls.Length == 0 || !settings.PublicUrls.All(url => Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("PushRelay:PublicUrls must be the https addresses of the relay.");
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = ReceivedRequest.LongestBody + 1; // What is longer is refused by ReceivedRequest, with a code.
        });

        // No request log: who asks when is nobody's business.
        builder.Services.AddSerilog((services, log) => log
            .ReadFrom.Services(services)
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .WriteTo.Console(new Serilog.Formatting.Json.JsonFormatter()), preserveStaticLogger: true);

        AddServices(builder, settings);
        var app = builder.Build();
        _ = app.Services.GetRequiredService<RelayKeys>();
        _ = app.Services.GetServices<IPushProvider>().ToList(); // A key that cannot be read stops the start.
        app.UseForwardedHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseRouting();
        app.MapRelay();
        return app;
    }

    private static void AddServices(WebApplicationBuilder builder, RelayOptions settings)
    {
        var services = builder.Services;
        services.Configure<RelayOptions>(builder.Configuration.GetSection(RelayOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContext<RelayDbContext>((provider, options) =>
            RelayDbContext.Configure(options, provider.GetRequiredService<IConfiguration>().GetConnectionString("PushRelay")));
        services.AddSingleton<RelayKeys>();
        services.AddSingleton<RequestLimits>();
        services.AddScoped<RequestSignatures>();
        services.AddScoped<SiteRegistration>();
        services.AddScoped<TokenService>();
        services.AddScoped<LicenceRevocation>();
        services.AddScoped<Quotas>();
        services.AddScoped<PushService>();
        services.AddSingleton<IPushProvider, AppleProvider>();
        services.AddSingleton<IPushProvider, GoogleProvider>();
        Telemetry.Add(services, settings.TelemetryEndpoint);
        services.AddSingleton<Cleaning>();
        services.AddHostedService(provider => provider.GetRequiredService<Cleaning>());
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = settings.KnownProxies.Length > 0 ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto : ForwardedHeaders.None;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.ForwardLimit = null; // Several proxies in a row; the first address that is none of them is the sender.
            foreach (var proxy in settings.KnownProxies)
            {
                if (proxy.Contains('/', StringComparison.Ordinal))
                {
                    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
                }
                else
                {
                    options.KnownProxies.Add(IPAddress.Parse(proxy));
                }
            }
        });
        services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        services.AddProblemDetails();
        services.AddHealthChecks().AddCheck<DatabaseHealth>("database");
    }
}
