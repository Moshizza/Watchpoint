using Watchpoint.Expressions;
using Watchpoint.Hosting;
using Watchpoint.Synoptics.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Synoptics (spec SYN §5): plans and smart symbols as configuration objects, stored in <c>wp_synoptics</c>.</summary>
public sealed class SynopticsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Synoptics";

    /// <inheritdoc />
    /// <exception cref="InvalidSettingsException">A <c>Synoptics</c> setting is invalid (exit code 78).</exception>
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        SynopticsSettings settings;
        try
        {
            settings = context.Configuration.GetSection(SynopticsSettings.SectionName).Get<SynopticsSettings>() ?? new SynopticsSettings();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }

        services.AddWatchpointExpressions();
        Watchpoint.Synoptics.SynopticsModule.AddWatchpointSynoptics(services, settings);
        services.AddStartupTask<SynopticTypesStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => Watchpoint.Synoptics.Contracts.SynopticsEndpoints.MapSynopticsEndpoints(endpoints);
}

/// <summary>Registers the synoptic object types after those of the registry (phase <c>Configuration</c>).</summary>
/// <param name="services">The services.</param>
public sealed class SynopticTypesStartupTask(IServiceProvider services) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Configuration;

    /// <inheritdoc />
    public int Order => 10;

    /// <inheritdoc />
    public string Name => "SynopticTypes";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct)
    {
        Watchpoint.Synoptics.SynopticsModule.RegisterSynopticTypes(services);
        Watchpoint.Synoptics.SynopticsModule.RegisterFileCategories(services);
        return Task.CompletedTask;
    }
}
