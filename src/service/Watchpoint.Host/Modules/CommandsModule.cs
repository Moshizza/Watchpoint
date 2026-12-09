using Watchpoint.Commands;
using Watchpoint.Commands.Contracts;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Commands module (spec CMD §3, HST §5.2): command service, its partition subscriber (order 200), the dispatch of
/// queued commands to the connections (CMD §7–§8), the fallback command authorizer until RGT, and the endpoints and live
/// topics of CMD §11.
/// </summary>
public sealed class CommandsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Commands";

    /// <inheritdoc />
    /// <exception cref="InvalidSettingsException">A <c>Commands</c> setting is invalid (exit code 78).</exception>
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            services.AddWatchpointCommands(context.Configuration);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapCommandsEndpoints();
}
