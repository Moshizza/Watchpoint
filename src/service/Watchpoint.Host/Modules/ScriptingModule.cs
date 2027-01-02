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
        services.TryAddSingleton<IScriptingLicence>(sp => new Licence(sp.GetService<ILicenceGate>()));
        services.AddSingleton<IOptionUsage, Use>();
        services.AddSingleton<IScriptObserver, Reports>();
        services.AddSingleton<IScriptHttpTargets>(sp => new ScriptHttpTargets(context.Configuration, context.Node, sp.GetRequiredService<TimeProvider>(), sp.GetService<IClusterMembership>()));
        services.AddStartupTask<EventTypesTask>();
        services.AddStartupTask<StartTask>();
    }

    private sealed class Calendars(ICalendarService calendars) : IScriptCalendars
    {
        public bool Exists(string key) => calendars.Get(key).IsSuccess;

        public bool IsActive(string key, DateTimeOffset at) => calendars.IsActive(key, at);
    }

    /// <summary>What the licence counts as a use of scripts (LIC §6).</summary>
    private sealed class Use(IPublishedScripts scripts) : IOptionUsage
    {
        public string OptionKey => "opt.scripting";

        public async Task<OptionUse?> LookAsync(CancellationToken ct) => new(await scripts.AnyEnabledAsync(ct), scripts.RunHere);
    }

    private sealed class Licence(ILicenceGate? gate) : IScriptingLicence
    {
        // Asked for what is published. Whether something new may be, the licence says at the publish itself (LIC §10).
        public bool IsScriptingLicensed => gate?.MayGoOn("opt.scripting") == true;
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
            Watchpoint.Scripting.ScriptingModule.Start(services);
            return Task.CompletedTask;
        }
    }
}
