using System.Reflection;
using Watchpoint.Hosting;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Model.Documents;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Integration runtime module (spec IRT §3, HST §5.2): package catalogue, watcher and load contexts, the package
/// endpoints, and the start-up task scanning the package folders.
/// </summary>
public sealed class IntegrationRuntimeModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Integrations";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        var section = context.Configuration.GetSection("Integrations");
        var integrations = Path.Combine(context.Paths.Data, "integrations");
        var version = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        var options = new IntegrationsOptions
        {
            BuiltinPath = section["BuiltinPath"] is { Length: > 0 } builtin ? Path.GetFullPath(builtin) : Path.Combine(AppContext.BaseDirectory, "integrations-builtin"),
            PackagesPath = context.Paths.Packages,
            CachePath = Path.Combine(integrations, ".cache"),
            DevKeysPath = Path.Combine(integrations, "dev-keys"),
            IsDevelopment = context.IsDevelopment,
            ProductVersion = new SemVersion(version.Major, version.Minor, Math.Max(version.Build, 0)),
        };
        if (section["RescanInterval"] is { Length: > 0 } rescan)
        {
            options.RescanInterval = System.Xml.XmlConvert.ToTimeSpan(rescan);
        }

        services.AddSingleton<IPackageRuleCheck, PackageRuleCheck>();
        services.AddSingleton<INewDeviceTypes, RulesOfNewTypes>();
        services.AddWatchpointIntegrations(options);
        services.AddWatchpointConnections(BindUpgrade(BindConnections(context.Configuration.GetSection("Connections")), context.Configuration.GetSection("Upgrade")));
        var hosts = BindHosts(context.Configuration.GetSection("Hosts"));
        services.AddWatchpointIsolatedHosts(hosts);
        services.AddWatchpointRemoteHosts(hosts);
        services.AddSingleton<IHostObserver>(sp => new HostCrashLoopEvents(
            () => sp.GetService<Watchpoint.Events.Contracts.ISystemEventPublisher>(), hosts.CrashLoopCooldown, sp.GetRequiredService<ILogger<HostCrashLoopEvents>>()));
        services.AddWatchpointHostRegistry();
        services.AddStartupTask<PackageScanStartupTask>();
        services.AddStartupTask<HostRegistryStartupTask>();
        services.AddStartupTask<RemoteHostLinkStartupTask>();
        services.AddStartupTask<ConnectionsLoadStartupTask>();
        services.AddStartupTask<ConnectionsStartupTask>();
        services.AddSingleton<IOutsideWork, ConnectionsOutsideWork>();
        services.AddShutdownTask<RemoteHostLinkShutdownTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPackageEndpoints();
        endpoints.MapConnectionEndpoints();
        endpoints.MapHostEndpoints();
    }

    /// <summary>Binds the <c>Connections:*</c> settings (IRT §9; durations in ISO 8601).</summary>
    /// <param name="section">The <c>Connections</c> section.</param>
    /// <returns>The options.</returns>
    public static ConnectionsOptions BindConnections(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var options = new ConnectionsOptions();
        options.StartStagger = Duration(section, "StartStagger") ?? options.StartStagger;
        options.FaultAfter = Duration(section, "FaultAfter") ?? options.FaultAfter;
        options.SilenceTimeout = Duration(section, "SilenceTimeout") ?? options.SilenceTimeout;
        options.MaxRestartBackoff = Duration(section, "MaxRestartBackoff") ?? options.MaxRestartBackoff;
        if (section["SinkBuffer"] is { Length: > 0 } buffer)
        {
            options.SinkBuffer = int.Parse(buffer, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        }

        return options;
    }

    /// <summary>Binds the <c>Upgrade:*</c> settings of package upgrades (IRT §9, §11).</summary>
    /// <param name="options">The connection settings to complete.</param>
    /// <param name="section">The <c>Upgrade</c> section.</param>
    /// <returns><paramref name="options"/>.</returns>
    /// <exception cref="InvalidOperationException">A value is outside its limits.</exception>
    public static ConnectionsOptions BindUpgrade(ConnectionsOptions options, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(section);
        options.UpgradeHealthWindow = Within(section, "HealthWindow", options.UpgradeHealthWindow, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(30));
        options.UpgradeStability = Within(section, "Stability", options.UpgradeStability, TimeSpan.Zero, TimeSpan.FromMinutes(10));
        return options;

        static TimeSpan Within(IConfiguration section, string key, TimeSpan fallback, TimeSpan min, TimeSpan max) =>
            Duration(section, key) is not { } value ? fallback
            : value >= min && value <= max ? value
            : throw new InvalidOperationException($"Upgrade:{key} must be between {System.Xml.XmlConvert.ToString(min)} and {System.Xml.XmlConvert.ToString(max)}.");
    }

    /// <summary>Binds the <c>Hosts:*</c> settings of isolated hosts (IHO §11; durations in ISO 8601).</summary>
    /// <param name="section">The <c>Hosts</c> section.</param>
    /// <returns>The options.</returns>
    public static HostingOptions BindHosts(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var options = new HostingOptions();
        return options with
        {
            ReadyTimeout = Duration(section, "Isolated:ReadyTimeout") ?? options.ReadyTimeout,
            LivenessTimeout = Duration(section, "Isolated:LivenessTimeout") ?? options.LivenessTimeout,
            IdleStopDelay = Duration(section, "Isolated:IdleStopDelay") ?? options.IdleStopDelay,
            Endpoint = section["Isolated:Endpoint"] ?? options.Endpoint,
            HostProgram = section["Isolated:HostProgram"] ?? options.HostProgram,
            HostProgramX86 = section["Isolated:HostProgramX86"] ?? options.HostProgramX86,
            CgroupRoot = section["Isolated:CgroupRoot"] ?? options.CgroupRoot,
            CrashLoopCount = section["CrashLoop:Count"] is { Length: > 0 } count
                ? int.Parse(count, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture)
                : options.CrashLoopCount,
            CrashLoopWindow = Duration(section, "CrashLoop:Window") ?? options.CrashLoopWindow,
            CrashLoopCooldown = Duration(section, "CrashLoop:Cooldown") ?? options.CrashLoopCooldown,
            PairingCodeLifetime = Duration(section, "PairingCodeLifetime") ?? options.PairingCodeLifetime,
            RemoteResumeWindow = Duration(section, "ResumeWindow") ?? options.RemoteResumeWindow,
            FailoverDelay = Duration(section, "FailoverDelay") ?? options.FailoverDelay,
            ReplayAlarmCutoff = Duration(section, "ReplayAlarmCutoff") ?? options.ReplayAlarmCutoff,
            RemoteBufferMaxBytes = section["BufferMaxMb"] is { Length: > 0 } mb
                ? long.Parse(mb, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture) * 1024 * 1024
                : options.RemoteBufferMaxBytes,
            RemoteBufferMaxAge = Duration(section, "BufferMaxAge") ?? options.RemoteBufferMaxAge,
            RemoteUrls = section.GetSection("Remote:Urls").Exists() ? Strings(section.GetSection("Remote:Urls")) : options.RemoteUrls,
            RemotePublicAddresses = section.GetSection("Remote:PublicAddresses").Exists()
                ? Strings(section.GetSection("Remote:PublicAddresses"))
                : options.RemotePublicAddresses,
        };
    }

    private static string[] Strings(IConfigurationSection section) =>
        section.Value is { } single ? [.. single.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : [.. section.GetChildren().Select(c => c.Value).OfType<string>().Where(v => v.Length > 0)];

    private static TimeSpan? Duration(IConfiguration section, string key) =>
        section[key] is { Length: > 0 } text ? System.Xml.XmlConvert.ToTimeSpan(text) : null;
}

/// <summary>Phase <c>Catalogue</c>, order 15: loads the stored integration hosts (IHO §7) before the connections, so disabled hosts stay down.</summary>
/// <param name="registry">The host registry.</param>
public sealed class HostRegistryStartupTask(IHostRegistryStartup registry) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Catalogue;

    /// <inheritdoc />
    public int Order => 15;

    /// <inheritdoc />
    public string Name => "HostRegistry";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => registry.StartAsync(ct);
}

/// <summary>
/// Phase <c>Catalogue</c>, order 16: starts the remote host link listener (IHO §8) once the host registry is loaded, so the
/// handshakes find the paired hosts; only when a remote host is paired (pairing the first one starts it).
/// </summary>
/// <param name="listener">The listener.</param>
/// <param name="registry">The host registry.</param>
public sealed class RemoteHostLinkStartupTask(IRemoteHostListener listener, IHostRegistry registry) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Catalogue;

    /// <inheritdoc />
    public int Order => 16;

    /// <inheritdoc />
    public string Name => "RemoteHostLink";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) =>
        registry.All.Any(h => h.Kind == HostKind.Remote) ? listener.StartAsync(ct) : Task.CompletedTask;
}

/// <summary>Phase <c>Connections</c>: stops the remote host link listener; the remote hosts' sessions end.</summary>
/// <param name="listener">The listener.</param>
public sealed class RemoteHostLinkShutdownTask(IRemoteHostListener listener) : IShutdownTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Connections;

    /// <inheritdoc />
    public string Name => "RemoteHostLinkStop";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => listener.StopAsync(ct);
}

/// <summary>Phase <c>Catalogue</c>, order 20: loads the stored connections after the package scan, before the dev seed creates any.</summary>
/// <param name="connections">The connections.</param>
public sealed class ConnectionsLoadStartupTask(IConnectionsLifecycle connections) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Catalogue;

    /// <inheritdoc />
    public int Order => 20;

    /// <inheritdoc />
    public string Name => "ConnectionsLoad";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => connections.LoadAsync(ct);
}

/// <summary>Phase <c>Connections</c>: starts the enabled connections, staggered (IRT §7.2), and the watchdog.</summary>
/// <param name="connections">The connections.</param>
public sealed class ConnectionsStartupTask(IConnectionsLifecycle connections) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Connections;

    /// <inheritdoc />
    public int Order => 0;

    /// <inheritdoc />
    public string Name => "Connections";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => connections.ActivateAsync(ct);
}

/// <summary>Stops the connectors at shutdown, before the pipeline drains; the commands they have may end first (IRT §7.2).</summary>
/// <param name="connections">The connections.</param>
public sealed class ConnectionsOutsideWork(IConnectionsLifecycle connections) : IOutsideWork
{
    /// <inheritdoc />
    public string Name => "ConnectionsStop";

    /// <inheritdoc />
    public void BeginNothing()
    {
        // The connectors answer until they stop.
    }

    /// <inheritdoc />
    public Task FinishAsync(CancellationToken ct) => connections.StopAllAsync(ct);
}

/// <summary>Phase <c>Catalogue</c>, order 10: scans the builtin and user package folders, then starts watching (IRT §4.1).</summary>
/// <param name="watcher">The package watcher.</param>
public sealed class PackageScanStartupTask(IPackageWatcher watcher) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Catalogue;

    /// <inheritdoc />
    public int Order => 10;

    /// <inheritdoc />
    public string Name => "PackageScan";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => watcher.StartAsync(ct);
}
