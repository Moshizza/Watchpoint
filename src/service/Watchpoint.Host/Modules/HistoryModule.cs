using Watchpoint.Health.Contracts;
using Watchpoint.History;
using Watchpoint.History.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Storage.Contracts;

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
            services.AddWatchpointHistory(context.Configuration, context.Node.Node.Id);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }

        services.AddSingleton<IHistoryJobsHealthSource>(sp => new HistoryJobsSource(sp.GetRequiredService<IHistoryMaintenance>()));
        services.AddStartupTask<HistorySchemaStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapHistorySeriesEndpoints();

    /// <summary>The history jobs as the health module reads them (spec HLT §5).</summary>
    internal sealed class HistoryJobsSource(IHistoryMaintenance maintenance) : IHistoryJobsHealthSource
    {
        public IReadOnlyList<HistoryJobSample> Passes() => [.. maintenance.Passes().Select(Sample)];

        public async ValueTask<HistoryJobsSample> SampleAsync(CancellationToken ct)
        {
            var status = await maintenance.GetAsync(ct).ConfigureAwait(false);
            bool? databaseJobs = status.PolicyJobs switch
            {
                HistoryPolicyJobs.Read => true,
                HistoryPolicyJobs.None => false,
                _ => null,
            };
            return new HistoryJobsSample(databaseJobs, [.. status.Jobs.Select(Sample)]);
        }

        private static HistoryJobSample Sample(HistoryJob j) =>
            new(Map(j.Kind), j.Table, j.Scheduled, j.Interval, j.SinceSuccess, j.ConsecutiveFailures, j.Error, j.Late, j.WaitingDays, j.HistoryBytes);

        private static HistoryJobGroup Map(HistoryJobKind kind) => kind switch
        {
            HistoryJobKind.Retention => HistoryJobGroup.Retention,
            HistoryJobKind.Compression => HistoryJobGroup.Compression,
            HistoryJobKind.Privacy => HistoryJobGroup.Privacy,
            HistoryJobKind.Archive => HistoryJobGroup.Archive,
            _ => HistoryJobGroup.Aggregates,
        };
    }

    /// <summary>Phase <c>Schema</c>, after the migrations: the history service may start.</summary>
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
