using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Internal.Privacy;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Commands;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary>The privacy requests over the API: who may, what is on record, who gets the file (spec HIS §12, T5.02).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "HIS")]
public sealed class SubjectRequestTests(PostgresContainerFixture postgres)
{
    private readonly CommandApiTests.TestUsers _users = new();
    private readonly Audit _audit = new();
    private readonly Versions _versions = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HIS_I_034_Every_request_about_a_person_is_on_record_and_only_who_asked_gets_the_export()
    {
        await using var node = await ConnectionNode.StartAsync(
            postgres,
            "privacy-api",
            new NodeOptions(
                [new StateModule(), new HistoryModule(), new EventsModule()],
                new Dictionary<string, string?>(),
                services =>
                {
                    services.AddSingleton<IUserDirectory>(_users);
                    services.AddSingleton<IUserNames>(_users);
                    services.AddSingleton<IAuditSink>(_audit);
                    services.AddSingleton(new ErasureProof((token, _) => token.StartsWith("proof", StringComparison.Ordinal) ? Result.Success() : IdentityErrors.StepUpRequired(), TimeProvider.System));
                },
                After: services => services.AddSingleton<INodeVersions>(_versions)),
            Ct);
        using var bob = Http(node, _users.Bob);
        using var alice = Http(node, _users.Alice);
        var body = new { personRef = "holder-1", reason = "ticket 12" };

        // Only with the permission, and only complete requests.
        foreach (var path in new[] { "search", "export", "erase", "purge/preview" })
        {
            await PostAsync(alice, path, body, HttpStatusCode.Forbidden);
        }

        await PostAsync(bob, "search", new { }, HttpStatusCode.BadRequest);
        await PostAsync(bob, "search", new { personRef = "pseudonym:0123456789abcdef" }, HttpStatusCode.BadRequest);
        await PostAsync(bob, "erase", new { personRef = "holder-1" }, HttpStatusCode.BadRequest);

        // An erase needs a proof of its own.
        (await PostAsync(bob, "erase", body, HttpStatusCode.Forbidden))["code"]!.GetValue<string>().ShouldBe("identity.stepup.required");
        (await PostAsync(bob, "erase", new { body.personRef, body.reason, stepUpToken = "other" }, HttpStatusCode.Forbidden))["code"]!.GetValue<string>().ShouldBe("identity.stepup.required");
        _audit.Records.ShouldBeEmpty();

        // A search that finds nothing is on record too.
        var nothing = await RunAsync(bob, "search", new { personRef = "nobody" });
        nothing["rows"]!["events"]!.GetValue<long>().ShouldBe(0);
        var searched = _audit.Records.ShouldHaveSingleItem();
        searched.Action.Value.ShouldBe("privacy.subjectSearched");
        searched.Outcome.ShouldBe(AuditOutcome.Success);
        searched.Actor.Id.ShouldBe(_users.Bob.Value);
        searched.Details!.Value.GetProperty("personRef").GetString().ShouldBe("nobody");

        await node.Services.GetRequiredService<IHistoryStore>().WriteEventsAsync(
            [
                new HistoryEventRow(
                    TimeProvider.System.GetUtcNow(), Guid.CreateVersion7(), 0, "accessEvents.granted", 0, 0, null, null, null, null, null, null, null, null, 0, null,
                    """{"holderRef":{"k":"str","v":"holder-1"}}""", """{"holderName":{"k":"str","v":"Ann Example"}}""", ["holder-1"], "k", "{}", null, null, null),
            ],
            Ct);

        var found = await RunAsync(bob, "search", body);
        found["rows"]!["events"]!.GetValue<long>().ShouldBe(1);
        found.ToJsonString().ShouldNotContain("Ann Example");
        DateTimeOffset.Parse(found["eventLogUntil"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThan(TimeProvider.System.GetUtcNow());

        // The file: complete for the one who asked, for nobody else.
        var export = await StartAsync(bob, "export", body);
        (await ResultAsync(bob, export)).ToJsonString().ShouldNotContain("Ann Example");
        var file = JsonNode.Parse(await bob.GetStringAsync($"api/v1/privacy/export/{export}/file", Ct))!;
        file["events"]![0]!["data"]!["holderName"]!.GetValue<string>().ShouldBe("Ann Example");
        file["alarmTitles"]!.AsArray().ShouldBeEmpty();
        file["propertyChanges"]!.AsArray().ShouldBeEmpty();
        using var carol = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(_users.Carol, administrator: true));
        (await carol.GetAsync($"api/v1/privacy/export/{export}/file", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await RunAsync(bob, "purge/preview", body))["rows"]!["events"]!.GetValue<long>().ShouldBe(0);
        var proven = new { body.personRef, body.reason, stepUpToken = "proof-1" };
        // While a node has another version nobody is erased, and the proof is not used up.
        _versions.Mixed = ["a (1.0)", "b (1.1)"];
        (await PostAsync(bob, "erase", proven, HttpStatusCode.Conflict))["code"]!.GetValue<string>().ShouldBe("events.erase.mixed_versions");
        _versions.Mixed = [];
        var erased = await RunAsync(bob, "erase", proven);
        erased["rows"]!["events"]!.GetValue<long>().ShouldBe(1);
        foreach (var until in new[] { "eventLogUntil", "backupsUntil" })
        {
            DateTimeOffset.Parse(erased[until]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThan(TimeProvider.System.GetUtcNow());
        }

        (await PostAsync(bob, "erase", proven, HttpStatusCode.Forbidden))["code"]!.GetValue<string>().ShouldBe("identity.stepup.invalid");
        (await RunAsync(bob, "search", body))["rows"]!["events"]!.GetValue<long>().ShouldBe(0);

        _audit.Records.Select(r => r.Action.Value).ShouldBe(
            ["privacy.subjectSearched", "privacy.subjectSearched", "privacy.subjectExported", "privacy.subjectEraseRequested", "privacy.subjectErased", "privacy.subjectSearched"]);
        _audit.Records[4].Reason.ShouldBe("ticket 12");
        _audit.Records[4].Details!.Value.GetProperty("rows").GetProperty("events").GetInt64().ShouldBe(1);
        _audit.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains("Ann"));
    }

    private static async Task<JsonNode> PostAsync(HttpClient http, string path, object body, HttpStatusCode expected)
    {
        using var response = await http.PostAsJsonAsync("api/v1/privacy/" + path, body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, $"POST {path}: {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<string> StartAsync(HttpClient http, string path, object body) =>
        (await PostAsync(http, path, body, HttpStatusCode.Accepted))["jobId"]!.GetValue<string>();

    private static async Task<JsonNode> RunAsync(HttpClient http, string path, object body) => await ResultAsync(http, await StartAsync(http, path, body));

    private static async Task<JsonNode> ResultAsync(HttpClient http, string job)
    {
        JsonNode info = null!;
        await Eventually.UntilAsync(
            async () =>
            {
                info = JsonNode.Parse(await http.GetStringAsync("api/v1/jobs/" + job, Ct))!;
                return info["status"]!.GetValue<string>() != "running";
            },
            TestTimeouts.Container,
            "the job ends",
            ct: Ct);
        info["status"]!.GetValue<string>().ShouldBe("succeeded", info.ToJsonString());
        return info["result"]!;
    }

    private HttpClient Http(ConnectionNode node, UserId user) =>
        new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(user, _users.IsAdministrator(user)));

    private sealed class Versions : INodeVersions
    {
        public IReadOnlyList<string> Mixed { get; set; } = [];
    }

    private sealed class Audit : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            lock (Records)
            {
                Records.Add(record);
            }

            return ValueTask.CompletedTask;
        }
    }
}
