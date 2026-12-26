using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Watchpoint.Api.Contracts;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Host;
using Watchpoint.Host.Dev;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Logging;

namespace Watchpoint.ContractTests;

/// <summary>
/// A node in this process composed exactly like the host (every module of <see cref="ModuleCatalog.All"/>, the
/// development seed of <c>deploy/dev/seed/sample-site.json</c> with its simulator connection) on PostgreSQL and its own
/// NATS server, its start-up tasks run in phase order and its shutdown tasks in reverse order, as the host's
/// orchestrator does. The tests reach the modules through <see cref="Services"/> (real implementations of both sides
/// of a contract) and the API through <see cref="Http"/>. A restart keeps the database, the NATS server and the data folder.
/// </summary>
internal sealed class ContractNode : IAsyncDisposable
{
    static ContractNode()
    {
        // A restart here is a new host in the same process: it loads the same signing keys (same key ids) into new
        // ECDsa objects, while the token library's process-wide signature-provider cache still holds the stopped
        // host's disposed ones (sign-in 500, validation 401). A real restart is a new process; the cache is off here.
        Microsoft.IdentityModel.Tokens.CryptoProviderFactory.Default.CacheSignatureProviders = false;
    }

    public const string AdminLogin = "admin";
    public const string AdminPassword = "Dev-Watchpoint-1!";

    private readonly ContractNodeOptions _options;
    private readonly Guid _nodeId = Guid.CreateVersion7();
    private readonly Guid _siteId = Guid.CreateVersion7();
    private WebApplication? _app;

    private ContractNode(PostgresDatabase database, NatsContainerFixture nats, string data, TestKey key, ContractNodeOptions options)
    {
        Key = key;
        Database = database;
        Nats = nats;
        Data = data;
        _options = options;
    }

    public PostgresDatabase Database { get; }

    /// <summary>The development signing key the node trusts (packages the test installs are signed with it).</summary>
    public TestKey Key { get; }

    public NatsContainerFixture Nats { get; }

    public string Data { get; }

    public LogCollector Logs { get; private set; } = new();

    public IServiceProvider Services => _app?.Services ?? throw new InvalidOperationException("The node is not started.");

    public Uri BaseAddress => new(Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/");

    /// <summary>The start-up tasks in the order they ran (phase, order, type), for the orchestration contract.</summary>
    public List<(StartupPhase Phase, int Order, string Task)> StartedTasks { get; } = [];

    public T Get<T>()
        where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Starts a node on a new database and a new NATS server (JetStream reserves the size of every stream, so nodes don't share one).</summary>
    public static async Task<ContractNode> StartAsync(PostgresContainerFixture postgres, string name, CancellationToken ct, ContractNodeOptions? options = null)
    {
        await postgres.StartAsync(ct);
        var database = await postgres.CreateDatabaseAsync("Contract." + name, ct);
        var nats = NatsContainerFixture.WithOptions(new ContainerFixtureOptions());
        await nats.StartAsync(ct);
        var data = Directory.CreateTempSubdirectory("wp-contract-").FullName;
        var key = new TestKey("dev-contract");
        key.WriteDevelopmentKey(Path.Combine(data, "integrations", "dev-keys"));
        SimulatorPackage.Stage(Simulators.ContentSource, AppContext.BaseDirectory, Path.Combine(data, "builtin", "simulator"), key);
        options?.Stage?.Invoke(Path.Combine(data, "builtin"), key);

        var node = new ContractNode(database, nats, data, key, options ?? new ContractNodeOptions());
        try
        {
            await node.StartAsync(ct);
        }
        catch (Exception ex)
        {
            // A node that did not start is not shut down (its shutdown tasks would act on what never started, and their
            // errors would hide this one): it is torn down like a crash, and the start error is reported with the logs.
            var problems = node.Problems();
            try
            {
                await node.CrashAsync(CancellationToken.None);
            }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                Xunit.TestContext.Current.SendDiagnosticMessage($"Cleanup of the node that did not start failed: {cleanup.Message}");
            }

            await node.DisposeAsync();
            throw new InvalidOperationException($"The contract node did not start: {ex.Message}{Environment.NewLine}{problems}", ex);
        }

        return node;
    }

    /// <summary>Stops the node (shutdown tasks, then the host) and starts it again on the same database, NATS server and folder.</summary>
    public async Task RestartAsync(CancellationToken ct)
    {
        await StopAsync(ct);
        await StartAsync(ct);
    }

    /// <summary>Stops the node (shutdown tasks, then the host), keeping the database, NATS and folder; <see cref="StartAgainAsync"/> starts it again.</summary>
    public Task StopForMaintenanceAsync(CancellationToken ct) => StopAsync(ct);

    /// <summary>
    /// Stops the node like a crash: no shutdown task runs (no final state snapshot, no flush), the host stops and the
    /// process state is gone; <see cref="StartAgainAsync"/> recovers from what is in PostgreSQL and NATS.
    /// </summary>
    public async Task CrashAsync(CancellationToken ct)
    {
        if (_app is null)
        {
            return;
        }

        await _app.StopAsync(ct);
        await _app.DisposeAsync();
        _app = null;
    }

    /// <summary>Starts a node stopped by <see cref="StopForMaintenanceAsync"/> or <see cref="CrashAsync"/>.</summary>
    public Task StartAgainAsync(CancellationToken ct) => StartAsync(ct);

    /// <summary>An API client, anonymous or with <paramref name="token"/>.</summary>
    public HttpClient Http(string? token = null)
    {
        var client = new HttpClient { BaseAddress = BaseAddress };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    /// <summary>Signs the seeded administrator in through IDN from <paramref name="clientKind"/>; returns the access and refresh tokens.</summary>
    public async Task<(string Access, string Refresh, JsonNode Body)> SignInAsync(string clientKind, CancellationToken ct)
    {
        using var anonymous = Http();
        using var response = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login = AdminLogin, password = AdminPassword, clientKind, clientInstanceId = "contract-" + Guid.NewGuid().ToString("N") }, ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
        var access = body["accessToken"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"Sign-in ({(int)response.StatusCode}) did not return tokens: {body.ToJsonString()}{Environment.NewLine}{Problems()}");
        return (access, body["refreshToken"]?.GetValue<string>() ?? string.Empty, body);
    }

    /// <summary>A desktop administrator client (signed in through IDN).</summary>
    public async Task<HttpClient> AdminAsync(CancellationToken ct) => Http((await SignInAsync("desktop", ct)).Access);

    /// <summary>The node's warnings and errors so far (diagnostics for a failed wait).</summary>
    public string Problems() => string.Join(Environment.NewLine, Logs.Entries
        .Where(e => e.Level >= LogLevel.Warning)
        .TakeLast(40)
        .Select(e => $"{e.Level} {e.EventId} {e.Category}: {e.RenderedMessage} {e.Exception?.GetType().Name} {e.Exception?.GetBaseException().Message}"));

    /// <summary>Reads every record of a stream of the log (all partitions, to the end).</summary>
    public async Task<IReadOnlyList<LogRecord>> ReadLogAsync(CancellationToken ct)
    {
        var reader = Get<IEventLogReader>();
        var records = new List<LogRecord>();
        await foreach (var record in reader.ReadPartitionsAsync(Enumerable.Range(0, Partitioning.PartitionCount).ToHashSet(), 1, ct))
        {
            records.Add(record);
        }

        return records;
    }

    public async Task<T?> ScalarAsync<T>(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (parameterName, value) in parameters)
        {
            command.Parameters.AddWithValue(parameterName, value);
        }

        var result = await command.ExecuteScalarAsync(ct);
        return result is null or DBNull ? default : (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }

    public async Task<List<string>> ColumnAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var values = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
        }

        return values;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None);
        }
        finally
        {
            await Nats.DisposeAsync();
            await Database.DisposeAsync();
            Logs.Dispose();
            Key.Dispose();
            try
            {
                Directory.Delete(Data, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    private async Task StartAsync(CancellationToken ct)
    {
        Logs = new LogCollector();
        StartedTasks.Clear();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = cs.Host,
            ["Database:Databases:default:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = cs.Database,
            ["Database:Databases:default:Username"] = cs.Username,
            ["Database:Databases:default:PasswordDev"] = cs.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
            ["Log:MaxBytes"] = "1GB",
            ["Log:AllowInsecureRemote"] = "true",
            ["Integrations:BuiltinPath"] = Path.Combine(Data, "builtin"),
            ["Secrets:MasterKeyProvider"] = "file",
            ["Identity:Mfa:RequireFor"] = "none",
        });
        builder.Configuration.AddInMemoryCollection(_options.Settings);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().AddProvider(Logs).SetMinimumLevel(LogLevel.Debug);
        var settings = new NodeSettings
        {
            Node = new NodeSection { Environment = NodeEnvironment.Development, Id = _nodeId, Name = "contract" },
            Site = new SiteSection { Id = _siteId },
            Dev = new DevSection { SeedFile = _options.Seed ? Path.Combine(RepositoryRoot(), "deploy", "dev", "seed", "sample-site.json") : null },
        };
        var paths = new NodePaths(Data, Path.Combine(Data, "logs"), Path.Combine(Data, "packages"), Path.Combine(Data, "bin"));
        paths.EnsureDirectories();
        builder.Services.AddSingleton(settings);

        // Many nodes share the machine when the suite runs in parallel: the stop tasks' writes can take longer than the
        // host's 30 s default, and a cancelled stop would fail a test whose assertions all passed.
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMinutes(2));
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(settings));
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton<INodeReadiness, NodeReadiness>();

        // As the host registers it (Program, HST §7): the media gateway of the video module runs under it.
        builder.Services.AddProcessSupervisor(paths);
        builder.Services.AddSingleton(new NatsEndpoint(Nats.Url, null));
        if (_options.Seed)
        {
            // As the host registers them (Program, HST §9).
            builder.Services.AddSingleton<IDevSeedStep, SiteDevSeedStep>();
            builder.Services.AddSingleton<IDevSeedStep, LocationsDevSeedStep>();
            builder.Services.AddSingleton<IDevSeedStep, TagsDevSeedStep>();
            builder.Services.AddSingleton<IDevSeedStep, UsersDevSeedStep>();
            builder.Services.AddSingleton<IDevSeedStep, ConnectionsDevSeedStep>();
            builder.Services.AddStartupTask<DevSeedStartupTask>();
        }

        _options.Services?.Invoke(builder.Services);
        var context = new ModuleContext { Node = settings, Configuration = builder.Configuration, Paths = paths, IsDevelopment = true };
        foreach (var module in ModuleCatalog.All)
        {
            module.ConfigureServices(builder.Services, context);
        }

        _options.After?.Invoke(builder.Services);
        _app = builder.Build();
        _app.UseWatchpointApi();
        foreach (var module in ModuleCatalog.All)
        {
            module.MapEndpoints(_app);
        }

        await _app.StartAsync(ct);
        foreach (var task in _app.Services.GetServices<IStartupTask>().OrderBy(t => t.Phase).ThenBy(t => t.Order))
        {
            if (task.Phase == StartupPhase.Connections && !_options.Seed)
            {
                await EnsureSiteAsync(ct);
            }

            await task.ExecuteAsync(ct);
            StartedTasks.Add((task.Phase, task.Order, task.GetType().Name));
        }

        _app.Services.GetRequiredService<INodeReadiness>().SetReady();
    }

    /// <summary>Without the seed: the site's name and time zone and one root location, before connections start (as the seed would).</summary>
    private async Task EnsureSiteAsync(CancellationToken ct)
    {
        var registry = Get<IRegistryReader>();
        if (registry.GetLocationTree().Count > 0)
        {
            return;
        }

        var result = await Get<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpdateSite(registry.Site with { Name = LocalizedName.Of("Contract site"), DefaultTimezone = "UTC" }),
            new RegistryChange.UpsertLocation(new Location(LocationId.New(), null, LocalizedName.Of("HQ"), LocationKind.Site, string.Empty, 0, null, null, null, 0, 0)),
        ]), new ChangeContext(null, "contract-test"), ct);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error.Code.Value);
        }
    }

    private async Task StopAsync(CancellationToken ct)
    {
        if (_app is null)
        {
            return;
        }

        _app.Services.GetRequiredService<INodeReadiness>().SetDraining();
        foreach (var task in _app.Services.GetServices<IShutdownTask>().OrderByDescending(t => t.Phase))
        {
            await task.ExecuteAsync(ct);
        }

        await _app.StopAsync(ct);
        await _app.DisposeAsync();
        _app = null;
    }

    internal static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}

/// <summary>What a test changes in a <see cref="ContractNode"/>.</summary>
internal sealed record ContractNodeOptions
{
    /// <summary>
    /// Gets a value indicating whether the development seed (site, locations, users, simulator connection) runs. Default
    /// true; without it the node has a site named "Contract site" (UTC) with one root location "HQ", and no user.
    /// </summary>
    public bool Seed { get; init; } = true;

    /// <summary>Gets more configuration (overrides the defaults).</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Gets services registered before the modules (their <c>TryAdd</c> defaults then yield).</summary>
    public Action<IServiceCollection>? Services { get; init; }

    /// <summary>Gets services registered after the modules (decorators; the last registration wins).</summary>
    public Action<IServiceCollection>? After { get; init; }

    /// <summary>Gets an action staging more builtin packages (folder, signing key) before the start.</summary>
    public Action<string, TestKey>? Stage { get; init; }
}
