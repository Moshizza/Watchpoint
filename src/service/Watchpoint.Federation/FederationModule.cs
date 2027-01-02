using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal;
using Watchpoint.Federation.Internal.Central;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Health.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Federation;

/// <summary>Registration of the federation module (spec FED).</summary>
public static class FederationModule
{
    /// <summary>Registers the links to other sites. Needs identity, secrets, audit, storage and an <see cref="IFederationLicence"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The settings.</param>
    /// <param name="site">Reads the id and the name of this site.</param>
    /// <param name="hasOtherNodes">Whether this site has several nodes now.</param>
    /// <param name="node">The name of this node.</param>
    /// <param name="version">The product version of this node.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointFederation(this IServiceCollection services, FederationOptions options, Func<IServiceProvider, (SiteId Id, string Name)> site,
        Func<IServiceProvider, bool> hasOtherNodes, string node, string version)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(site);
        services.AddModuleStorage<FederationDbContext>(FederationDbContext.ModuleName, providers => providers.Add<FederationPostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton(sp => new LocalSite(() => site(sp), () => hasOtherNodes(sp), node, version));
        services.AddSingleton<LinkStore>();
        services.AddSingleton<IFederationLinks>(sp => sp.GetRequiredService<LinkStore>());
        services.AddSingleton<LinkStates>();
        services.AddSingleton<IFederationConnections>(sp => sp.GetRequiredService<LinkStates>());
        services.AddSingleton<ErasureStore>();
        services.AddSingleton<ISubjectErasureRelay>(sp => sp.GetRequiredService<ErasureStore>());
        services.AddSingleton<SiteData>();
        services.AddSingleton(sp => new ChildServices(sp.GetRequiredService<SiteData>(), sp.GetRequiredService<LinkStore>(), sp.GetRequiredService<ILogConsumerFactory>(), sp.GetRequiredService<IEventLogReader>(),
            sp.GetRequiredService<IRegistryReader>(), sp.GetRequiredService<IStateReader>(), sp.GetRequiredService<IStateChangeFeed>(), sp.GetService<IHealthReader>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ErasureStore>(), sp.GetRequiredService<LinkAudit>(), sp.GetService<IPersonalDataLimit>()));
        services.AddSingleton<ILinkWorks>(sp => new LinkWorks(sp.GetRequiredService<ChildServices>, sp.GetRequiredService<ReceivedStore>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<LinkWorks>>()));
        services.AddSingleton<ReceivedStore>();
        services.AddSingleton<LinkSessions>();
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.AddSingleton<LinkDialer>();
        services.AddSingleton<IPairingClient, PairingClient>();
        services.AddSingleton(sp => new LinkAudit(sp.GetRequiredService<IAuditSink>(), sp.GetService<IAuditActors>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<LinkAudit>>()));
        services.AddSingleton<IAuditQueueStatistics>(sp => sp.GetRequiredService<LinkAudit>());
        services.AddSingleton<LinkService>();
        services.AddSingleton(sp => new FederationListener(sp.GetRequiredService<LinkStore>(), sp.GetRequiredService<LinkSessions>(), sp.GetRequiredService<LinkStates>(), options, sp.GetRequiredService<ISiteCertificateService>(),
            sp.GetRequiredService<LinkService>, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<IFederationListener>(sp => sp.GetRequiredService<FederationListener>());
        services.AddSingleton(sp => new FederationStepUp(new SingleUseStepUp(sp.GetRequiredService<IAuthenticationService>(), sp.GetRequiredService<TimeProvider>())));
        services.AddConfigurationPart(ConfigurationParts.Federation, (sp, ct) => sp.GetRequiredService<LinkStore>().ReloadAsync(ct));
        return services;
    }

    /// <summary>Reads the links; the host calls it after the schema migrations.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken ct)
    {
        await services.GetRequiredService<LinkStore>().ReloadAsync(ct).ConfigureAwait(false);
        await services.GetRequiredService<ErasureStore>().SweepAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Opens the port for other sites when a link needs it, and dials; the host calls it once the node works.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task StartAsync(IServiceProvider services, CancellationToken ct)
    {
        await services.GetRequiredService<FederationListener>().StartAsync(ct).ConfigureAwait(false);
        services.GetRequiredService<LinkDialer>().Start();
    }

    /// <summary>Ends the sessions and closes the port; the host calls it when the node stops.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task StopAsync(IServiceProvider services, CancellationToken ct)
    {
        await services.GetRequiredService<LinkDialer>().StopAsync().ConfigureAwait(false);
        await services.GetRequiredService<FederationListener>().StopAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The step-up proofs of the federation: each counts once.</summary>
/// <param name="Proofs">The check.</param>
internal sealed record FederationStepUp(SingleUseStepUp Proofs);
