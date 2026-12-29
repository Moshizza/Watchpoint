using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integrations.Testing;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>
/// A real host (process) with the development seed and the simulator connection, shared by the tests of one class
/// (they run one after the other). MFA is not required so the seeded administrator signs in with a password.
/// </summary>
public class ApiNodeFixture(PostgresContainerFixture postgres) : IAsyncLifetime
{
    private readonly List<HostProcess> _previousHosts = [];
    private Dictionary<string, JsonNode>? _sections;
    private PostgresDatabase? _db;
    private HostProcess? _host;
    private string? _data;

    internal HostProcess Host => _host ?? throw new InvalidOperationException("The host is not started.");

    internal string DataDirectory => _data!;

    internal Uri BaseAddress => new($"http://127.0.0.1:{Host.MainPort}/");

    internal string ConnectionString => _db!.ConnectionString;

    /// <summary>A desktop administrator token, signed in once.</summary>
    internal string AdminToken { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        _db = await postgres.CreateDatabaseAsync("ApiNode", ct);
        _data = HostProcess.NewDataDirectory("api");
        using (var key = new TestKey("dev-api"))
        {
            key.WriteDevelopmentKey(Path.Combine(_data, "integrations", "dev-keys"));
            SimulatorPackage.Stage(AppContext.BaseDirectory, Path.Combine(_data, "builtin", "simulator"), key);
        }

        _sections = new Dictionary<string, JsonNode>
        {
            ["Database"] = HostProcess.DatabaseSection(_db.ConnectionString),
            ["Dev"] = new JsonObject { ["SeedFile"] = Path.Combine(RepositoryRoot(), "deploy", "dev", "seed", "sample-site.json") },
            ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(_data, "builtin") },
            ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
        };
        Configure(_sections);
        _host = await StartHostAsync(_sections, _data, ct);

        using var anonymous = Client();
        try
        {
            await PollAsync(async () =>
            {
                _host.HasExited.ShouldBeFalse(_host.StoppedDescription());
                try
                {
                    using var ready = await anonymous.GetAsync("health/ready", ct);
                    return ready.IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            }, TestTimeouts.Container * 3, "the host is ready", ct);
        }
        catch (Watchpoint.Testing.TestAssertionException ex)
        {
            throw new Watchpoint.Testing.TestAssertionException($"{ex.Message} {_host.StoppedDescription()}", ex);
        }

        AdminToken = await SignInAsync("desktop", ct);
        using var admin = Client(AdminToken);
        await PollAsync(async () =>
            JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?limit=1", ct))!["items"]!.AsArray().Count > 0,
            TestTimeouts.Container * 3, "the simulator devices are imported", ct);
        await AfterReadyAsync(admin, ct);
    }

    /// <summary>Lets a derived fixture add or change settings sections of the host before it starts (e.g. <c>Live</c>, <c>Identity</c>).</summary>
    /// <param name="sections">The sections of the generated settings file.</param>
    protected virtual void Configure(Dictionary<string, JsonNode> sections)
    {
    }

    /// <summary>Starts the host; with a NATS server of its own in a container unless a derived fixture says otherwise.</summary>
    /// <param name="sections">The sections of the generated settings file.</param>
    /// <param name="data">The data folder.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The host.</returns>
    private protected virtual Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct) =>
        HostProcess.StartWithNatsAsync("api", sections, ct, dataDirectory: data);

    /// <summary>Lets a derived fixture act through the admin API once the host and its seeded devices are up.</summary>
    /// <param name="admin">An authenticated administrator client.</param>
    /// <param name="ct">The cancellation token.</param>
    protected virtual Task AfterReadyAsync(HttpClient admin, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Disposes what a derived fixture started besides the host (containers…), after the host stopped.</summary>
    /// <returns>A task.</returns>
    protected virtual ValueTask DisposeExtrasAsync() => ValueTask.CompletedTask;

    /// <summary>PATCHes the (single, dev-seeded) simulator connection's settings, merging <paramref name="changes"/> into its existing settings (IRT §7, PATCH is a full settings replace, not a merge).</summary>
    private protected static async Task PatchSimulatorSettingsAsync(HttpClient admin, IReadOnlyDictionary<string, object> changes, CancellationToken ct)
    {
        var connection = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", ct))!["items"]![0]!;
        string id = connection["id"]!.GetValue<string>();
        using var get = await admin.GetAsync($"api/v1/connections/{id}", ct);
        var current = JsonNode.Parse(await get.Content.ReadAsStringAsync(ct))!;
        var settings = (JsonObject)current["settings"]!;
        long version = current["version"]!.GetValue<long>();
        foreach (var (key, value) in changes)
        {
            settings[key] = JsonValue.Create(value);
        }

        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"api/v1/connections/{id}")
        {
            Content = JsonContent.Create(new { settings }),
        };
        patch.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        using var patched = await admin.SendAsync(patch, ct);
        if (!patched.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"PATCH {id} settings failed ({(int)patched.StatusCode}): {await patched.Content.ReadAsStringAsync(ct)}");
        }

        // A settings change restarts the connector (Connection.NeedsRestart); wait for it to reconnect so the
        // first test doesn't race a connector that's mid-restart.
        await PollAsync(async () =>
            JsonNode.Parse(await admin.GetStringAsync($"api/v1/connections/{id}", ct))!["status"]!["state"]!.GetValue<string>() == "connected",
            TestTimeouts.Container * 3, "the simulator reconnected after the settings change", ct);
    }

    /// <summary>
    /// Kills the host process only (a crash) and starts a new one on the same data folder, database and NATS server;
    /// the address changes (<see cref="BaseAddress"/>) and the administrator signs in again.
    /// </summary>
    internal async Task RestartHostAsync(CancellationToken ct)
    {
        await _host!.KillHostOnlyAsync(ct);
        _previousHosts.Add(_host); // keeps the NATS container alive until the fixture is disposed
        var restarted = HostProcess.Start("api", _sections!, null, _data);
        _host = restarted;
        using var anonymous = Client();
        string? lastStatus = null;
        try
        {
            await PollAsync(async () =>
            {
                try
                {
                    using var ready = await anonymous.GetAsync("health/ready", ct);
                    lastStatus = $"{(int)ready.StatusCode} {await ready.Content.ReadAsStringAsync(ct)}";
                    return ready.IsSuccessStatusCode;
                }
                catch (HttpRequestException ex)
                {
                    lastStatus = ex.Message;
                    return false;
                }
            }, TestTimeouts.Container * 10, "the restarted host is ready", ct);
        }
        catch (Watchpoint.Testing.TestAssertionException ex)
        {
            // Enrich a timeout with what the restarted host was actually reporting, rather than a bare "timed out".
            throw new Watchpoint.Testing.TestAssertionException($"{ex.Message} Last health/ready probe: {lastStatus ?? "(none observed)"}. {restarted.StoppedDescription()}");
        }
        AdminToken = await SignInAsync("desktop", ct);
    }

    internal HttpClient Client(string? token = null)
    {
        var client = new HttpClient { BaseAddress = BaseAddress };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    /// <summary>Signs the seeded administrator in from <paramref name="clientKind"/> and returns the access token.</summary>
    internal async Task<string> SignInAsync(string clientKind, CancellationToken ct)
    {
        using var anonymous = Client();
        using var response = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login = "admin", password = "Dev-Watchpoint-1!", clientKind, clientInstanceId = "api-tests-" + Guid.NewGuid().ToString("N") }, ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
        return body["accessToken"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Sign-in did not return tokens: " + body.ToJsonString());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        await DisposeExtrasAsync();

        foreach (var previous in _previousHosts)
        {
            await previous.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }

        try
        {
            if (_data is not null)
            {
                Directory.Delete(_data, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Polls <paramref name="condition"/> every 200 ms until it holds or <paramref name="timeout"/> elapses.</summary>
    internal static async Task PollAsync(Func<Task<bool>> condition, TimeSpan timeout, string because, CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!await condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) >= timeout)
            {
                throw new Watchpoint.Testing.TestAssertionException($"Timed out after {timeout.TotalSeconds:0} s: {because}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, ct);
        }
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
