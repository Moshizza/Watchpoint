using Watchpoint.History;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>
/// History module (spec HIS §3, HST §5.2): writes events, alarms, commands and property changes from the event log into the
/// history store, and answers history queries. Its hosted service starts once the schema migrations have run; a log that is not ready
/// yet is retried. Retention and policy overrides are published by the configuration module (CFG §4).
/// </summary>
public sealed class HistoryModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "History";

    /// <inheritdoc />
    /// <exception cref="InvalidSettingsException">A <c>History</c> setting is out of range (exit code 78).</exception>
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            services.AddWatchpointHistory(context.Configuration);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }

        services.AddStartupTask<HistorySchemaStartupTask>();
    }

    /// <summary>Phase <c>Schema</c>, after the migrations: the history service may create its tables.</summary>
    private sealed class HistorySchemaStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Schema;

        public int Order => 10;

        public string Name => "History: start";

        public Task ExecuteAsync(CancellationToken ct)
        {
            Watchpoint.History.HistoryModule.SchemaMigrated(services);
            return Task.CompletedTask;
        }
    }
}
