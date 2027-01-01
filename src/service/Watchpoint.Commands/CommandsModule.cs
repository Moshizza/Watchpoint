using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Dispatch;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Commands.Internal.Verification;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Commands;

/// <summary>Service registration of the commands module (spec CMD §3).</summary>
public static class CommandsModule
{
    /// <summary>
    /// Adds the command service (<see cref="ICommandService"/>), its partition subscriber (order 200), the dispatch of queued commands to the connections (CMD §7–§8) and the M2 fallback
    /// <see cref="ICommandAuthorizer"/> unless one is registered (RGT). Needs the registry, model, pipeline, identity and
    /// integration runtime modules. Registers the live topics <c>commands</c>, <c>approvals</c> and
    /// <c>commandGroups</c> (CMD §11); the endpoints are mapped by <see cref="CommandsEndpoints.MapCommandsEndpoints"/>. Settings come from the <c>Commands</c> section (CMD §12).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration root.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">A setting is invalid.</exception>
    public static IServiceCollection AddWatchpointCommands(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(CommandsOptions.FromConfiguration(configuration));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ICommandHistoryReader, CommandHistoryReader>();
        services.TryAddSingleton<ICommandAuthorizer, FallbackCommandAuthorizer>();
        services.TryAddSingleton<IStepUpValidator, IdentityStepUpValidator>();
        services.TryAddSingleton<ICommandConnections, RuntimeCommandConnections>();
        services.AddSingleton<StepUpGuard>();
        services.AddSingleton<IStepUpProofs>(sp => sp.GetRequiredService<StepUpGuard>());
        services.AddSingleton<CommandMetrics>();
        services.AddSingleton<CommandWaiters>();
        services.AddSingleton<CommandDirectory>();
        services.AddSingleton<CommandRecordCodec>();
        services.TryAddSingleton<ICommandStateView>(sp => sp.GetService<IStateReader>() is { } state ? new StateReaderView(state, sp.GetRequiredService<Model.Contracts.PersonalData>())
            : new NoStateView(sp.GetRequiredService<Model.Contracts.PersonalData>()));
        services.AddSingleton<CommandAudit>();
        services.AddSingleton<IAuditQueueStatistics>(sp => sp.GetRequiredService<CommandAudit>());
        services.AddSingleton<CommandProcessor>();
        services.TryAddSingleton<ICommandSysRecords, LogSysRecords>();
        services.AddSingleton<GroupCommandCoordinator>();
        services.AddSingleton<GroupClientKeys>();
        services.AddHostedService<GroupFollower>();
        services.AddHostedService<ClientKeyReader>();
        services.AddSingleton<PendingCommandSnapshot>();
        services.AddSingleton<CommandRights>();
        services.AddSingleton<DispatchServices>();
        services.AddSingleton<CommandDispatch>();
        services.AddSingleton<IOutsideWork>(sp => sp.GetRequiredService<CommandDispatch>());
        services.AddSingleton<ISnapshotParticipant>(sp => sp.GetRequiredService<PendingCommandSnapshot>());
        services.AddSingleton<IPartitionSubscriber, CommandSubscriber>();
        services.TryAddSingleton<ICommandPartitions, PipelineCommandPartitions>();
        services.AddSingleton<IPartitionOperationHandler, CommandOperationHandler>();
        services.AddSingleton<IPartitionOperationHandler, DispatchOperationHandler>();
        services.AddSingleton<CommandValidator>();
        services.AddSingleton<CommandService>();
        services.AddSingleton<ICommandService>(sp => sp.GetRequiredService<CommandService>());
        services.AddSingleton<ICommandOutcomes, CommandOutcomes>();
        services.AddHostedService<MissingChildren>();
        services.AddLiveTopic<Internal.Live.CommandsTopic>();
        services.AddLiveTopic<Internal.Live.ApprovalsTopic>();
        services.AddLiveTopic<Internal.Live.CommandGroupsTopic>();
        return services;
    }
}
