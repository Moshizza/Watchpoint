using System.Reflection;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Federation;
using Watchpoint.Federation.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Federation module (spec FED, HST §5.2): links between this site and others.</summary>
public sealed class FederationModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Federation";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.AddWatchpointFederation(Bind(context.Configuration.GetSection("Federation")), sp =>
        {
            var site = sp.GetRequiredService<IRegistryReader>().Site;
            return (site.Id, site.Name.Default);
        }, sp => sp.GetService<IClusterMembership>()?.Members.Count(m => m.State != NodeState.Left) > 1,
            context.Node.Node.Name, Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0");
        services.AddSingleton<IFederationLicence>(sp => new Licence(sp.GetService<ILicenceGate>()));
        services.AddStartupTask<LoadTask>();
        services.AddStartupTask<ListenTask>();
        services.AddShutdownTask<CloseTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapFederationEndpoints();

    /// <summary>Binds the <c>Federation:*</c> settings (FED §11; durations in ISO 8601).</summary>
    /// <param name="section">The <c>Federation</c> section.</param>
    /// <returns>The options.</returns>
    public static FederationOptions Bind(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var options = new FederationOptions();
        return options with
        {
            Urls = Strings(section.GetSection("Urls")) ?? options.Urls,
            PublicAddresses = Strings(section.GetSection("PublicAddresses")) ?? options.PublicAddresses,
            InvitationLifetime = section["InvitationLifetime"] is { Length: > 0 } lifetime ? System.Xml.XmlConvert.ToTimeSpan(lifetime) : options.InvitationLifetime,
        };
    }

    private static string[]? Strings(IConfigurationSection section) => !section.Exists() ? null
        : section.Value is { } single ? single.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : [.. section.GetChildren().Select(c => c.Value).OfType<string>().Where(v => v.Length > 0)];

    private sealed class Licence(ILicenceGate? gate) : IFederationLicence
    {
        public bool AllowsCentral => gate?.IsAllowed("opt.federation.central") == true;
    }

    /// <summary>Phase <c>Configuration</c>: reads the links.</summary>
    private sealed class LoadTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Federation: read the links";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Federation.FederationModule.LoadAsync(services, ct);
    }

    /// <summary>Phase <c>Runtime</c>: opens the port for other sites when a link needs it, and dials the links of this site.</summary>
    private sealed class ListenTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Runtime;

        public string Name => "Federation: connect to other sites";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Federation.FederationModule.StartAsync(services, ct);
    }

    private sealed class CloseTask(IServiceProvider services) : IShutdownTask
    {
        public StartupPhase Phase => StartupPhase.Runtime;

        public string Name => "Federation: end the connections to other sites";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Federation.FederationModule.StopAsync(services, ct);
    }
}
