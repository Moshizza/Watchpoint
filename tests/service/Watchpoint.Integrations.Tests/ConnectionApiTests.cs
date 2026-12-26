using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>The connection endpoints of the connection wizard and details (IRT §10, T3.11) over the fake connector harness.</summary>
public sealed partial class ConnectionApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_076_Diagnostics_are_listed_and_actions_run_audited_with_their_result()
    {
        await using var h = new ConnectionHarness();
        var connector = new WizardConnector();
        h.Host.OtherFactory = () => connector;
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        using var user = api.Client(admin: false);
        using var web = api.Client(admin: true, ClientKind.Web);
        var id = await h.CreateAsync();
        var path = $"/api/v1/connections/{id.Value:D}/diagnostics";

        h.Packages.Actions =
        [
            new("check", ConnectionHarness.Json("""{"type":"object","required":["target"],"properties":{"target":{"type":"string"},"times":{"type":"integer","default":3}}}""")),
            new("nope", null),
            new("open", null, WritesToDevice: true),
        ];

        // Not running yet: the actions are known, the values are not; an action does not run.
        var stopped = await admin.GetFromJsonAsync<JsonElement>(path, Ct);
        stopped.GetProperty("items").GetArrayLength().ShouldBe(0);
        stopped.GetProperty("actions").EnumerateArray().Select(a => (a.GetProperty("id").GetString(), a.GetProperty("writesToDevice").GetBoolean(), a.TryGetProperty("parameters", out _)))
            .ShouldBe([("check", false, true), ("nope", false, false), ("open", true, false)]);

        // Unknown connection, missing permission, wrong client.
        (await CodeAsync(await RunAsync(admin, path + "/nope", new { }))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.ConnectionNotRunning));
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var unknown = $"/api/v1/connections/{Guid.CreateVersion7():D}/diagnostics";
        (await CodeAsync(await admin.GetAsync(unknown, Ct))).ShouldBe((HttpStatusCode.NotFound, IntegrationErrors.ConnectionNotFound));
        (await CodeAsync(await RunAsync(admin, unknown + "/check", new { }))).ShouldBe((HttpStatusCode.NotFound, IntegrationErrors.ConnectionNotFound));
        (await CodeAsync(await user.GetAsync(path, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await RunAsync(user, path + "/check", new { }))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await RunAsync(web, path + "/check", new { }))).ShouldBe((HttpStatusCode.Forbidden, "api.client_kind.not_allowed"));
        (await CodeAsync(await RunAsync(admin, path + "/check", new { args = 3 }))).Status.ShouldBe(HttpStatusCode.BadRequest);

        // What the manifest does not declare, arguments its schema refuses, a write nobody confirmed.
        (await CodeAsync(await RunAsync(admin, path + "/hidden", new { confirm = true }))).ShouldBe((HttpStatusCode.NotFound, IntegrationErrors.DiagnosticActionUnknown));
        using (var refused = await RunAsync(admin, path + "/check", new { args = new { target = 5 } }))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateArray().Single().GetProperty("path").GetString().ShouldBe("/args/target");
        }

        foreach (var unconfirmed in new object[] { new { }, new { confirm = false }, new { confirm = "true" } })
        {
            (await CodeAsync(await RunAsync(admin, path + "/open", unconfirmed))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.ConfirmationRequired));
        }

        connector.Runs.ShouldBeEmpty();
        h.Audit.Records.ShouldBeEmpty("nothing reached the connector");

        var read = await admin.GetFromJsonAsync<JsonElement>(path, Ct);
        var item = read.GetProperty("items").EnumerateArray().Single();
        (item.GetProperty("id").GetString(), item.GetProperty("level").GetString(), item.GetProperty("label").GetProperty("key").GetString())
            .ShouldBe(("down", "warning", "packages.vendor.acme.diag.down"));
        (item.GetProperty("value").GetProperty("k").GetString(), item.GetProperty("value").GetProperty("v").GetInt32()).ShouldBe(("int", 2));

        var ran = await RunAsync(admin, path + "/check", new { args = new { target = "d1" } });
        ran.StatusCode.ShouldBe(HttpStatusCode.OK);
        var message = (await ran.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message");
        (message.GetProperty("key").GetString(), message.GetProperty("args").GetProperty("target").GetString()).ShouldBe(("packages.vendor.acme.diag.checked", "d1"));
        connector.Runs.ShouldBe([("check", """{"target":"d1","times":3}""")], "defaults are filled in");
        (await CodeAsync(await RunAsync(admin, path + "/nope", new { }))).ShouldBe((HttpStatusCode.UnprocessableEntity, "acme.unknown_action"));

        (await RunAsync(admin, path + "/open", new { confirm = true })).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Each run is one audit record, with who, what, whether it writes to a device, and the outcome.
        h.Audit.Records.Select(r => (r.Action.Value, r.Outcome, r.Details!.Value.GetProperty("action").GetString(), r.Details!.Value.GetProperty("writesToDevice").GetBoolean(), r.Details!.Value.GetProperty("error").GetString())).ShouldBe(
        [
            ("integrations.diagnosticActionRun", AuditOutcome.Success, "check", false, null),
            ("integrations.diagnosticActionRun", AuditOutcome.Failure, "nope", false, "acme.unknown_action"),
            ("integrations.diagnosticActionRun", AuditOutcome.Success, "open", true, null),
        ]);
        h.Audit.Records.ShouldAllBe(r => r.Objects.Single() == new AuditObjectRef("integrations.connection", id.Value));
        h.Audit.Records[0].Details!.Value.GetProperty("args").GetProperty("target").GetString().ShouldBe("d1");
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected, "a refused action is not a fault");
    }

    [Fact]
    public async Task IRT_U_077_A_connector_without_diagnostics_has_no_items_and_runs_no_action()
    {
        await using var h = new ConnectionHarness();
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        var path = $"/api/v1/connections/{(await h.StartedAsync()).Value:D}/diagnostics";

        var read = await admin.GetFromJsonAsync<JsonElement>(path, Ct);
        (read.GetProperty("items").GetArrayLength(), read.GetProperty("actions").GetArrayLength()).ShouldBe((0, 0));
        (await CodeAsync(await RunAsync(admin, path + "/check", new { }))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.NotSupported));
        h.Audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_078_Connection_test_returns_the_identity_of_the_system()
    {
        await using var h = new ConnectionHarness();
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        var body = new { packageId = ConnectionHarness.Package.Value, serverType = ConnectionHarness.ServerType, settings = new { host = "acme.local", port = 443 }, secrets = new { password = "S3cret-value!" } };

        h.Host.OtherFactory = () => new WizardConnector();
        var known = await (await admin.PostAsJsonAsync("/api/v1/connections/test", body, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        known.GetProperty("success").GetBoolean().ShouldBeTrue(known.GetRawText());
        var identity = known.GetProperty("identity");
        (identity.GetProperty("model").GetString(), identity.GetProperty("version").GetString(), identity.GetProperty("serial").ValueKind).ShouldBe(("X1", "4.2", JsonValueKind.Null));

        // A connector that reports none: null, not an empty identity.
        h.Host.OtherFactory = null;
        var anonymous = await (await admin.PostAsJsonAsync("/api/v1/connections/test", body, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        anonymous.GetProperty("success").GetBoolean().ShouldBeTrue(anonymous.GetRawText());
        anonymous.GetProperty("identity").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task IRT_U_079_Discovery_job_reports_the_connectors_progress_and_the_parent_of_each_device()
    {
        await using var h = new ConnectionHarness();
        h.Host.OtherFactory = () => new WizardConnector();
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        var id = await h.StartedAsync();
        List<(int Percent, string? Key)> seen = [];
        using var observing = api.Jobs.Observe(job =>
        {
            lock (seen)
            {
                seen.Add((job.Progress, job.ProgressMessageKey));
            }
        });

        var accepted = await admin.PostAsync($"/api/v1/connections/{id.Value:D}/discover", null, Ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var job = Guid.Parse((await accepted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("jobId").GetString()!);
        await Eventually.UntilAsync(() => api.Jobs.Find(job)?.FinishedAt is not null, because: "the job ends", ct: Ct);

        var finished = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/jobs/{job:D}", Ct);
        finished.GetProperty("status").GetString().ShouldBe("succeeded", finished.GetRawText());
        finished.GetProperty("result").GetProperty("devices").EnumerateArray()
            .Select(d => (d.GetProperty("nativeId").GetString(), d.GetProperty("parentNativeId").GetString())).ShouldBe([("d1", null), ("d2", "d1")]);
        (int, string?)[] reported;
        lock (seen)
        {
            reported = [.. seen.Distinct()];
        }

        // Unknown total: the percentage stays; a stage with arguments has no text a key alone could give; 100 % is the job's end.
        reported.ShouldContain((0, "packages.vendor.acme.stage.doors"));
        reported.ShouldContain((25, "packages.vendor.acme.stage.doors"));
        reported.ShouldContain((99, "jobs.irt.discovery.running"));
        reported.Select(r => r.Item1).ShouldBeInOrder();
    }

    private static Task<HttpResponseMessage> RunAsync(HttpClient client, string path, object body) => client.PostAsJsonAsync(path, body, Ct);

    private static async Task<(HttpStatusCode Status, string? Code)> CodeAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            return (response.StatusCode, text.Length > 0 && JsonSerializer.Deserialize<JsonElement>(text).TryGetProperty("code", out var code) ? code.GetString() : null);
        }
    }

    [Fact]
    public async Task IRT_U_095_An_upgrade_is_checked_without_touching_the_connection()
    {
        await using var h = new ConnectionHarness();
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        using var user = api.Client(admin: false);
        var id = await h.StartedAsync();
        var path = $"/api/v1/connections/{id.Value:D}";
        var before = h.Manager.Get(id).Value;

        (await admin.GetFromJsonAsync<JsonElement>(path, Ct)).GetProperty("updateAvailable").ValueKind.ShouldBe(JsonValueKind.Null);

        SemVersion next = new(1, 5, 0), disabled = new(2, 0, 0), strict = new(1, 4, 0);
        h.Packages.Others[next] = new OtherVersion(new ConnectionSettingsSchema(ConnectionHarness.ServerType, ConnectionHarness.Json("""
            {"type":"object","required":["address"],"properties":{"address":{"type":"string"},"port":{"type":"integer"}},"additionalProperties":false}
            """), [new SecretFieldSchema("password", "password", true), new SecretFieldSchema("apiKey", "apiKey", true)], null))
        {
            Migrations = [new SettingsMigrationDoc(Range("^1.0"), next, [new SettingsPatchDoc("move", "/address", "/host")])],
        };
        h.Packages.Others[strict] = new OtherVersion(h.Packages.Others[next].Schema);
        h.Packages.Others[disabled] = new OtherVersion(State: PackageState.Disabled);

        // The highest active version is offered, a disabled one is not.
        (await admin.GetFromJsonAsync<JsonElement>(path, Ct)).GetProperty("updateAvailable").GetString().ShouldBe("1.5.0");

        Task<HttpResponseMessage> CheckAsync(HttpClient client, object body, string? on = null) => client.PostAsJsonAsync((on ?? path) + "/upgrade/check", body, Ct);

        using (var ready = await CheckAsync(admin, new { toVersion = "1.5.0", secrets = new { apiKey = "s3cret" } }))
        {
            ready.StatusCode.ShouldBe(HttpStatusCode.OK);
            var preview = await ready.Content.ReadFromJsonAsync<JsonElement>(Ct);
            preview.GetProperty("fromVersion").GetString().ShouldBe("1.0.0");
            preview.GetProperty("settings").GetRawText().ShouldBe("""{"port":443,"address":"acme.local"}""");
            preview.GetRawText().ShouldNotContain("s3cret");
        }

        static async Task<string[]> ErrorsAsync(HttpResponseMessage response)
        {
            using (response)
            {
                response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateArray()
                    .Select(e => e.GetProperty("path").GetString() + " " + e.GetProperty("code").GetString()).Order(StringComparer.Ordinal)];
            }
        }

        // A required secret is missing; a secret the version does not declare.
        (await ErrorsAsync(await CheckAsync(admin, new { toVersion = "1.5.0" }))).ShouldBe(["/secrets/apiKey irt.connection.secret_required"]);
        (await ErrorsAsync(await CheckAsync(admin, new { toVersion = "1.5.0", secrets = new { apiKey = "k", other = "o" } }))).ShouldBe(["/secrets/other irt.connection.secret_unknown"]);
        // Without a migration the old settings do not fit the new schema.
        (await ErrorsAsync(await CheckAsync(admin, new { toVersion = "1.4.0", secrets = new { apiKey = "k" } }))).ShouldContain("/settings/address common.value.required");

        (await CodeAsync(await CheckAsync(admin, new { toVersion = "1.0.0" }))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.UpgradeSameVersion));
        (await CodeAsync(await CheckAsync(admin, new { toVersion = "2.0.0" }))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.PackageNotActive));
        (await CodeAsync(await CheckAsync(admin, new { toVersion = "9.0.0" }))).ShouldBe((HttpStatusCode.NotFound, IntegrationErrors.PackageNotFound));
        (await CodeAsync(await CheckAsync(admin, new { toVersion = "x" }))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await CodeAsync(await CheckAsync(admin, new { toVersion = "1.5.0" }, $"/api/v1/connections/{Guid.CreateVersion7():D}")))
            .ShouldBe((HttpStatusCode.NotFound, IntegrationErrors.ConnectionNotFound));
        (await CodeAsync(await CheckAsync(user, new { toVersion = "1.5.0" }))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));

        h.Manager.Get(id).Value.ShouldBe(before);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
    }

    [Fact]
    public async Task IRT_U_099_Upgrades_are_started_read_and_cancelled_over_REST()
    {
        await using var h = new ConnectionHarness();
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        using var user = api.Client(admin: false);
        using var web = api.Client(admin: true, ClientKind.Web);
        var id = await h.StartedAsync();
        var path = $"/api/v1/connections/{id.Value:D}/upgrade";
        SemVersion next = new(1, 5, 0);
        h.Packages.Others[next] = new OtherVersion();
        h.Host.ConfigureFor = (connector, connection) =>
        {
            if (connection.PackageVersion == next)
            {
                connector.OnStart = (_, _) => ValueTask.CompletedTask;
            }
        };

        (await admin.GetAsync(path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CodeAsync(await admin.PostAsJsonAsync(path + "/cancel", new { }, Ct))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.UpgradeNotInProgress));
        (await CodeAsync(await user.PostAsJsonAsync(path, new { toVersion = "1.5.0" }, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await web.PostAsJsonAsync(path, new { toVersion = "1.5.0" }, Ct))).ShouldBe((HttpStatusCode.Forbidden, "api.client_kind.not_allowed"));

        using (var started = await admin.PostAsJsonAsync(path, new { toVersion = "1.5.0" }, Ct))
        {
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("toVersion").GetString().ShouldBe("1.5.0");
        }

        (await CodeAsync(await admin.PostAsJsonAsync(path, new { toVersion = "1.5.0" }, Ct))).ShouldBe((HttpStatusCode.Conflict, IntegrationErrors.UpgradeInProgress));
        (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/connections/{id.Value:D}", Ct)).GetProperty("upgrading").GetBoolean().ShouldBeTrue();

        // A cancel that comes before the upgrade has begun refuses it: there is nothing to roll back yet.
        await h.SettledAsync();
        ConnectionUpgradeTests.Phase(h, id).ShouldBe(UpgradePhase.Canary);
        (await admin.PostAsJsonAsync(path + "/cancel", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await h.AdvanceUntilAsync(() => ConnectionUpgradeTests.Phase(h, id) == UpgradePhase.RolledBack, TimeSpan.FromSeconds(1), "the cancel rolls back");

        var latest = await admin.GetFromJsonAsync<JsonElement>(path, Ct);
        latest.GetProperty("phase").GetString().ShouldBe("rolledBack");
        latest.GetProperty("reason").GetProperty("key").GetString().ShouldBe("irt.upgrade.cancelled");
        h.Manager.Get(id).Value.PackageVersion.ShouldBe(ConnectionHarness.Version);
    }

    [Fact]
    public async Task IRT_U_120_Bulk_upgrades_and_requests_over_REST()
    {
        await using var h = new ConnectionHarness();
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        using var user = api.Client(admin: false);
        var id = await h.StartedAsync();
        h.Packages.Others[new SemVersion(1, 5, 0)] = new OtherVersion();
        const string Path = "/api/v1/connections/upgrades";
        var body = new { toVersion = "1.5.0", connectionIds = new[] { id.Value.ToString("D") } };

        (await CodeAsync(await user.PostAsJsonAsync(Path, body, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await admin.PostAsJsonAsync(Path, new { toVersion = "1.5.0", connectionIds = "x" }, Ct))).Status.ShouldBe(HttpStatusCode.BadRequest);

        using var created = await admin.PostAsJsonAsync(Path, body, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var batch = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
        await h.AdvanceUntilAsync(() => h.Repository.Batch(Guid.Parse(batch!))!.FinishedAt is not null, TimeSpan.FromMilliseconds(500), "the batch ends");

        var read = await admin.GetFromJsonAsync<JsonElement>($"{Path}/{batch}", Ct);
        read.GetProperty("status").GetString().ShouldBe("completed");
        read.GetProperty("items").EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("upgraded");
        (await admin.GetFromJsonAsync<JsonElement>(Path + "?status=completed", Ct)).GetProperty("items").GetArrayLength().ShouldBe(1);
        (await admin.GetFromJsonAsync<JsonElement>(Path + "?status=running", Ct)).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await CodeAsync(await admin.GetAsync(Path + "?status=nope", Ct))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await CodeAsync(await admin.GetAsync($"{Path}/{Guid.CreateVersion7():D}", Ct))).ShouldBe((HttpStatusCode.NotFound, IntegrationErrors.UpgradeBatchNotFound));
        (await CodeAsync(await admin.PostAsJsonAsync($"{Path}/{batch}/approve", new { }, Ct))).ShouldBe((HttpStatusCode.Conflict, IntegrationErrors.UpgradeBatchNotOpen));
        (await CodeAsync(await user.PostAsJsonAsync($"{Path}/{batch}/approve", new { }, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await admin.PostAsJsonAsync($"{Path}/{batch}/cancel", new { }, Ct))).ShouldBe((HttpStatusCode.Conflict, IntegrationErrors.UpgradeBatchNotOpen));
    }

    [Fact]
    public async Task IRT_U_128_Who_may_approve_but_not_view_sees_the_waiting_requests_that_are_theirs_to_answer()
    {
        var policy = new UpgradeBatchTests.Policy { RequiresApproval = true };
        await using var h = new ConnectionHarness { Policy = policy };
        var approver = UserId.New();
        await using var api = await ApiAsync(h, approver);
        using var admin = api.Client(admin: true);
        using var approving = api.Client(admin: false, user: approver);
        using var nobody = api.Client(admin: false);
        var id = await h.StartedAsync();
        h.Packages.Others[new SemVersion(1, 5, 0)] = new OtherVersion();
        const string Path = "/api/v1/connections/upgrades";
        using var created = await admin.PostAsJsonAsync(Path, new { toVersion = "1.5.0", connectionIds = new[] { id.Value.ToString("D") } }, Ct);
        var batch = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();

        async Task<int> ListedAsync(HttpClient client, string query = "") =>
            (await client.GetFromJsonAsync<JsonElement>(Path + query, Ct)).GetProperty("items").GetArrayLength();

        (await ListedAsync(approving)).ShouldBe(1);
        (await ListedAsync(approving, "?status=completed")).ShouldBe(0);
        (await CodeAsync(await nobody.GetAsync(Path, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        var change = (await approving.GetFromJsonAsync<JsonElement>($"{Path}/{batch}", Ct)).GetProperty("changes").EnumerateArray().Single();
        change.GetProperty("name").GetProperty("default").GetString().ShouldBe(h.Manager.Get(id).Value.Name.Default);
        change.GetProperty("packageId").GetString().ShouldBe(h.Manager.Get(id).Value.PackageId.ToString());
        change.GetProperty("serverType").GetString().ShouldBe(ConnectionHarness.ServerType);

        // Not theirs for that connection: nothing to see.
        policy.Allows = (user, _, right) => user != approver || right != UpgradeRight.Approve;
        (await ListedAsync(approving)).ShouldBe(0);
        (await ListedAsync(admin)).ShouldBe(1);
    }

    private static SemVersionRange Range(string text) => SemVersionRange.Parse(text).Value;

    private static async Task<Api> ApiAsync(ConnectionHarness h, UserId? approver = null)
    {
        var tokens = new FakeTokens();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(TestTime.CreateProvider());
        builder.Services.AddSingleton<ITokenService>(tokens);
        builder.Services.AddSingleton<ISessionRegistry>(new FakeSessions());
        builder.Services.AddSingleton<IConnectionManager>(h.Manager);
        builder.Services.AddSingleton<IConnectionUpgrades>(h.Manager);
        builder.Services.AddSingleton<IUpgradeBatches>(h.Manager);
        builder.Services.AddSingleton(h.Router);
        if (approver is { } only)
        {
            builder.Services.AddSingleton<IPermissionEvaluator>(new ApproveOnly(only));
        }

        builder.Services.AddWatchpointApi(builder.Configuration, new SystemInfo(Guid.CreateVersion7(), "node-1", "development", "1.2.3", [], ["https://node-1:8443"]), false);
        var app = builder.Build();
        app.UseWatchpointApi();
        app.MapWatchpointApi();
        app.MapConnectionEndpoints();
        await app.StartAsync(Ct);
        return new Api(app, tokens);
    }

    private sealed class Api(WebApplication app, FakeTokens tokens) : IAsyncDisposable
    {
        public IJobRegistry Jobs => app.Services.GetRequiredService<IJobRegistry>();

        public HttpClient Client(bool admin, ClientKind kind = ClientKind.Desktop, UserId? user = null)
        {
            var client = app.GetTestServer().CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Issue(admin, kind, user));
            return client;
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    /// <summary>An administrator may everything; <paramref name="approver"/> holds <c>config.approve</c> and nothing else.</summary>
    private sealed class ApproveOnly(UserId approver) : IPermissionEvaluator
    {
        public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult(user.IsAdministrator || (user.UserId == approver && permission.Value == "config.approve"));

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }

    /// <summary>A connector with an identity, diagnostics and a discovery that reports progress.</summary>
    private sealed class WizardConnector : IConnector, IDiagnostics, IDiscovery
    {
        private IConnectorContext _context = null!;

        public List<(string Action, string Args)> Runs { get; } = [];

        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            _context = context;
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) =>
            ValueTask.FromResult(ConnectionTestResult.Succeeded(new ServerIdentity("X1", "4.2", null, new Dictionary<string, string>())));

        public ValueTask StartAsync(CancellationToken ct)
        {
            _context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Connected);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(FakeConnector.Inventory());

        public ValueTask<IReadOnlyList<DiagnosticItem>> GetDiagnosticsAsync(CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<DiagnosticItem>>([new("down", ConnectorMessage.Of("diag.down"), WpValue.Int(2), DiagnosticLevel.Warning)]);

        public ValueTask<Result<ConnectorMessage>> RunActionAsync(string actionId, JsonElement args, CancellationToken ct)
        {
            Runs.Add((actionId, args.GetRawText()));
            return ValueTask.FromResult<Result<ConnectorMessage>>(actionId switch
            {
                "check" => ConnectorMessage.Of("diag.checked", ("target", args.GetProperty("target").GetString())),
                "open" => ConnectorMessage.Of("diag.opened"),
                _ => Error.Unprocessable("acme.unknown_action"),
            });
        }

        public ValueTask<InventorySnapshot> DiscoverAsync(IProgress<DiscoveryProgress> progress, CancellationToken ct)
        {
            progress.Report(new DiscoveryProgress(3, null, ConnectorMessage.Of("stage.doors")));
            progress.Report(new DiscoveryProgress(1, 4, ConnectorMessage.Of("stage.doors")));
            progress.Report(new DiscoveryProgress(4, 4, ConnectorMessage.Of("stage.links", ("count", 4))));
            var inventory = FakeConnector.Inventory();
            return ValueTask.FromResult(inventory with
            {
                Devices = [.. inventory.Devices, new InventoryDeviceItem("d2", "root", "d1", "ac.reader", "1.0", "Reader 1", new Dictionary<string, WpValue>(), [], [])],
            });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
