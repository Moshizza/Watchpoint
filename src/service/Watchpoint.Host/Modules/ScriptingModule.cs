using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Values;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Scripting;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Scripting module (spec SCR, HST §5.2): script documents, the script host process and the gateway that answers scripts.</summary>
public sealed partial class ScriptingModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Scripting";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.AddWatchpointScripting(hosting: IntegrationRuntimeModule.BindHosts(context.Configuration.GetSection("Hosts"))).AddScriptApi().AddScriptObjects();
        services.AddSingleton<IScriptCalendars, Calendars>();
        services.AddSingleton(sp => new LeasedTimeTriggers(sp, Watchpoint.Scripting.ScriptingModule.Lease, new TimesOwner(sp)));
        services.AddSingleton<IScriptTimes, Times>();
        services.TryAddSingleton<IScriptingLicence>(sp => new Licence(sp.GetService<ILicenceGate>()));
        services.AddSingleton<IScriptObserver, Reports>();
        services.AddSingleton<IScriptHttpTargets>(sp => new ScriptHttpTargets(context.Configuration, context.Node, sp.GetRequiredService<TimeProvider>(), sp.GetService<IClusterMembership>()));
        services.AddStartupTask<EventTypesTask>();
        services.AddStartupTask<StartTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapScriptEndpoints();

    private sealed class Calendars(ICalendarService calendars) : IScriptCalendars
    {
        public bool Exists(string key) => calendars.Get(key).IsSuccess;

        public bool IsActive(string key, DateTimeOffset at) => calendars.IsActive(key, at);
    }

    /// <summary>The schedules of scripts as time triggers of SCH (SCR §8).</summary>
    private sealed class Times(LeasedTimeTriggers clock) : IScriptTimes
    {
        public const string Owner = "scripts";

        public string? Refusal(ScriptTimes times) => times is not ScriptTimes.Cron cron ? null
            : !TimeTriggerService.IsCron(cron.Expression) ? "the expression cannot be read"
            : !TimeTriggerService.EverFires(SpecOf(times)) ? "this time never comes" : null;

        public IDisposable Register(string key, ScriptTimes times, Action<DateTimeOffset> came) => clock.Triggers.Register(Owner, key, SpecOf(times), MissedPolicy.Skip, (fired, _) =>
        {
            came(fired.ScheduledAt);
            return ValueTask.CompletedTask;
        });

        private static TriggerSpec SpecOf(ScriptTimes times) => times switch
        {
            ScriptTimes.Cron cron => new TriggerSpec.Cron(cron.Expression, cron.TimeZone),
            ScriptTimes.Calendar calendar => new TriggerSpec.CalendarEdge(calendar.Key, Enum.Parse<EdgeKind>(calendar.Edge, ignoreCase: true)),
            _ => throw new InvalidOperationException(times.GetType().Name),
        };
    }

    /// <summary>Also a new time zone of the site (spec SCH §5).</summary>
    private sealed class TimesOwner(IServiceProvider services) : ITriggerOwner
    {
        public string Owner => Times.Owner;

        public Task RegisterTriggersAsync(CancellationToken ct)
        {
            Watchpoint.Scripting.ScriptingModule.RegisterTimes(services);
            return Task.CompletedTask;
        }
    }

    private sealed class Licence(ILicenceGate? gate) : IScriptingLicence
    {
        public bool IsScriptingLicensed => gate?.IsAllowed("opt.scripting") == true;
    }

    /// <summary>The system events about scripts that do not run (SCR §5, §6).</summary>
    private sealed partial class Reports(ISystemEventPublisher events, ILogger<Reports> logger) : IScriptObserver
    {
        private const string Suspended = "scripts.suspended";
        private const string NotDeployed = "scripts.notDeployed";

        public void OnSuspended(Guid scriptId, string key, int failures) => Publish(Suspended, key, ("failures", WpValue.Int(failures)));

        public void OnNotDeployed(Guid scriptId, string key, long version, string code) =>
            Publish(NotDeployed, key, ("version", WpValue.Int(version)), ("reason", WpValue.String(code)));

        private void Publish(string kind, string key, params (string Name, WpValue Value)[] fields) => _ = PublishAsync(kind, key, fields);

        private async Task PublishAsync(string kind, string key, (string Name, WpValue Value)[] fields)
        {
            try
            {
                var payload = fields.ToDictionary(f => f.Name, f => f.Value);
                payload["script"] = WpValue.String(key);
                await events.PublishAsync(kind, payload, null, RecordOrigin.System, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Nobody waits for it; what happened to the script is in the log already.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                NotPublished(logger, ex, kind, key);
            }
        }

        [LoggerMessage(3013, LogLevel.Warning, "The system event {Kind} of script {Key} was not published")]
        private static partial void NotPublished(ILogger logger, Exception exception, string kind, string key);
    }

    /// <summary>Phase <c>Catalogue</c>: the events that scripts declare are known on every node before the rules that name them are loaded.</summary>
    private sealed class EventTypesTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Catalogue;

        public string Name => "Scripting: event types";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Scripting.ScriptingModule.LoadEventTypesAsync(services, ct);
    }

    /// <summary>Phase <c>Runtime</c>: the scripts begin.</summary>
    private sealed class StartTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Runtime;

        public string Name => "Scripting: run";

        public Task ExecuteAsync(CancellationToken ct)
        {
            // First who listens to the schedules, then the scripts that have them.
            Watchpoint.Scripting.ScriptingModule.RegisterTimes(services);
            services.GetRequiredService<LeasedTimeTriggers>().Start();
            Watchpoint.Scripting.ScriptingModule.Start(services);
            return Task.CompletedTask;
        }
    }
}
