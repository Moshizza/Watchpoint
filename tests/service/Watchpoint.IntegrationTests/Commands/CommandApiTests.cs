using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.History.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Hosting;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using ChangeContext = Watchpoint.Identity.Contracts.ChangeContext;
using SortDirection = Watchpoint.Audit.Contracts.SortDirection;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Commands;

/// <summary>
/// The commands API and live topics end to end (spec CMD §11, CMD-I-009…015, T2.04): a node with the runtime, state and
/// commands modules, the simulator as the connection, and three users — Alice and Carol (operators), Bob (administrator).
/// Rights come from the M2 fallbacks (CMD fallback authorizer, API permission fallback) unless a test registers its own.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CMD")]
public sealed class CommandApiTests(PostgresContainerFixture postgres)
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(60);
    private static readonly object _calm = new { profile = "office", doors = 2, areas = 1, zonesPerArea = 1, seed = 3, activity = "calm" };

    /// <summary>What a command in history has in common with the recent command.</summary>
    private static readonly string[] _sharedFields =
    [
        "id", "deviceId", "command", "arguments", "issuer", "reason", "effectiveRisk", "priority", "state", "requestedAt", "queuedAt", "dispatchedAt", "completedAt",
        "verifiedAt", "attempt", "failure", "issuerUserName",
    ];

    private readonly TestUsers _users = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CMD_I_009_Post_commands_is_idempotent_by_clientCommandId_and_a_refused_request_keeps_its_id()
    {
        await using var node = await StartAsync("i009");
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            var body = new { target = new { deviceId = doors[0].Value }, command = "openable.open", arguments = new { }, clientCommandId = "door-1" };

            var first = await PostAsync(alice, "api/v1/commands", body, HttpStatusCode.Accepted);
            first["isGroup"]!.GetValue<bool>().ShouldBeFalse();
            first["targetCount"]!.GetValue<int>().ShouldBe(1);
            var id = Guid.Parse(first["id"]!.GetValue<string>());

            // The same key again: the same command, nothing written. Another identity's key is its own.
            var again = await PostAsync(alice, "api/v1/commands", body, HttpStatusCode.Accepted);
            Guid.Parse(again["id"]!.GetValue<string>()).ShouldBe(id);
            var other = await PostAsync(bob, "api/v1/commands", body, HttpStatusCode.Accepted);
            Guid.Parse(other["id"]!.GetValue<string>()).ShouldNotBe(id);
            var log = await node.ReadLogAsync(Ct);
            log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested && r.Envelope.Corr.Command?.Value == id).ShouldBe(1);

            // The same key with another content: refused, not answered with the first command.
            (await PostAsync(alice, "api/v1/commands", new { target = new { deviceId = doors[1].Value }, body.command, body.arguments, body.clientCommandId },
                HttpStatusCode.Conflict))["code"]!.GetValue<string>().ShouldBe("commands.key_reused");

            // A refused request: the error carries the id of the rejected command, recorded in the log.
            var refused = await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = Guid.CreateVersion7() }, command = "openable.open", arguments = new { } }, HttpStatusCode.NotFound);
            refused["code"]!.GetValue<string>().ShouldBe("commands.target.not_found");
            var rejectedId = Guid.Parse(refused["args"]!["commandId"]!.GetValue<string>());
            (await node.ReadLogAsync(Ct)).ShouldContain(r => r.Envelope.Kind == CommandRecordKinds.Rejected && r.Envelope.Corr.Command!.Value.Value == rejectedId);

            // Bad bodies: no target, two targets, a malformed path.
            await PostAsync(alice, "api/v1/commands", new { command = "openable.open" }, HttpStatusCode.BadRequest);
            await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = doors[0].Value, deviceIds = new[] { doors[1].Value } }, command = "openable.open" }, HttpStatusCode.BadRequest);
            await PostAsync(alice, "api/v1/commands", new { target = new { deviceId = doors[0].Value }, command = "open" }, HttpStatusCode.BadRequest);
        });
    }

    [Fact]
    public async Task CMD_I_010_Approval_flow_with_two_users_over_the_API_and_the_approvals_topic()
    {
        await using var node = await StartAsync("i010", new FourEyes(_users.Bob));
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            using var carol = Http(node, _users.Carol);
            await using var bobLive = await LiveClient.StartAsync(node.BaseAddress, Token(_users.Bob), HttpTransportType.WebSockets, Ct);
            (await bobLive.SubscribeAsync("approvals", "{}", "approvals", Ct)).Error.ShouldBeNull();
            (await UntilAsync(() => bobLive.SnapshotItems<CommandLiveItem>("approvals"), "the approvals snapshot")).ShouldBeEmpty();

            var accepted = await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = doors[0].Value }, command = "openable.open", reason = "visitor" }, HttpStatusCode.Accepted);
            accepted["state"]!.GetValue<string>().ShouldBe("awaitingApproval");
            var id = Guid.Parse(accepted["id"]!.GetValue<string>());

            // Bob may approve it: the topic shows it; Carol may neither read nor approve it; Alice may not approve her own.
            var pending = await UntilAsync(() => bobLive.Deltas<CommandLiveItem>("approvals").FirstOrDefault(d => d.Item.Id == id).Item, "the pending approval");
            pending.State.ShouldBe("awaitingApproval");
            pending.ApprovalExpiresAt.ShouldNotBeNull();
            (await GetAsync(bob, $"api/v1/commands/{id}", HttpStatusCode.OK))["state"]!.GetValue<string>().ShouldBe("awaitingApproval");
            await GetAsync(carol, $"api/v1/commands/{id}", HttpStatusCode.NotFound);
            (await PostAsync(carol, $"api/v1/commands/{id}/approve", new { }, HttpStatusCode.Forbidden))["code"]!.GetValue<string>().ShouldBe("common.forbidden");
            (await PostAsync(alice, $"api/v1/commands/{id}/approve", new { }, HttpStatusCode.Forbidden))["code"]!.GetValue<string>()
                .ShouldBe("commands.approval.self_forbidden");

            await PostAsync(bob, $"api/v1/commands/{id}/approve", new { }, HttpStatusCode.NoContent);
            var done = await UntilStateAsync(alice, id, "succeeded", "verified");
            done["approval"]!["approvedBy"]!.GetValue<string>().ShouldBe(_users.Bob.Value.ToString());
            var left = await UntilAsync(() => bobLive.Deltas<CommandLiveItem>("approvals").LastOrDefault(d => d.Item.Id == id && d.Item.State != "awaitingApproval").Item,
                "the approval leaving the topic");
            left.ApprovedBy.ShouldBe(_users.Bob.Value);

            // A refusal needs a reason and ends the command as rejected.
            var second = await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = doors[1].Value }, command = "openable.open", reason = "visitor" }, HttpStatusCode.Accepted);
            var secondId = Guid.Parse(second["id"]!.GetValue<string>());
            await PostAsync(bob, $"api/v1/commands/{secondId}/reject", new { }, HttpStatusCode.BadRequest);
            await PostAsync(bob, $"api/v1/commands/{secondId}/reject", new { reason = "no visitor expected" }, HttpStatusCode.NoContent);
            await UntilStateAsync(alice, secondId, "rejected");
            (await PostAsync(bob, $"api/v1/commands/{secondId}/approve", new { }, HttpStatusCode.Conflict))["code"]!.GetValue<string>()
                .ShouldBe("commands.approval.not_pending");
        });
    }

    [Fact]
    public async Task CMD_I_011_Live_commands_topic_delivers_every_transition_in_order()
    {
        await using var node = await StartAsync("i011");
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            await using var aliceLive = await LiveClient.StartAsync(node.BaseAddress, Token(_users.Alice), HttpTransportType.WebSockets, Ct);
            await using var carolLive = await LiveClient.StartAsync(node.BaseAddress, Token(_users.Carol), HttpTransportType.WebSockets, Ct);
            await using var bobLive = await LiveClient.StartAsync(node.BaseAddress, Token(_users.Bob), HttpTransportType.WebSockets, Ct);
            (await aliceLive.SubscribeAsync("commands", """{"mine":true}""", "mine", Ct)).Error.ShouldBeNull();
            (await carolLive.SubscribeAsync("commands", $$"""{"deviceIds":["{{doors[0].Value}}"]}""", "door", Ct)).Error.ShouldBeNull();
            (await bobLive.SubscribeAsync("commands", """{"all":true}""", "all", Ct)).Error.ShouldBeNull();
            (await carolLive.SubscribeAsync("commands", """{"all":true}""", "all", Ct)).Error!.Code.ShouldBe("common.forbidden");
            (await carolLive.SubscribeAsync("commands", """{"mine":true,"all":true}""", "both", Ct)).Error!.Code.ShouldBe("api.live.filter_invalid");
            await UntilAsync(() => aliceLive.SnapshotItems<CommandLiveItem>("mine"), "Alice's snapshot");
            await UntilAsync(() => bobLive.SnapshotItems<CommandLiveItem>("all"), "Bob's snapshot");

            var accepted = await PostAsync(alice, "api/v1/commands", new { target = new { deviceId = doors[0].Value }, command = "openable.open" }, HttpStatusCode.Accepted);
            var id = Guid.Parse(accepted["id"]!.GetValue<string>());
            await UntilStateAsync(alice, id, "verified");

            // Every transition, in order, with increasing sequences; Bob (commands.viewAll) sees the same; Carol sees none of
            // Alice's commands on the door she watches.
            string[] expected = ["requested", "queued", "dispatched", "succeeded", "verified"];
            var mine = await UntilAsync(() => aliceLive.Deltas<CommandLiveItem>("mine").Where(d => d.Item.Id == id).ToList() is { Count: >= 5 } found ? found : null,
                "every transition of the command");
            mine.Select(d => d.Item.State).ShouldBe(expected);
            mine.Select(d => d.Sequence).ShouldBeInOrder(Shouldly.SortDirection.Ascending);
            mine.Select(d => d.Sequence).Distinct().Count().ShouldBe(mine.Count);
            mine[^1].Item.VerifiedAt.ShouldNotBeNull();
            (await UntilAsync(() => bobLive.Deltas<CommandLiveItem>("all").Where(d => d.Item.Id == id).ToList() is { Count: >= 5 } all ? all : null, "Bob's deltas"))
                .Select(d => d.Item.State).ShouldBe(expected);
            carolLive.Deltas<CommandLiveItem>("door").ShouldBeEmpty();

            // A new subscription starts with the command in its snapshot.
            (await aliceLive.SubscribeAsync("commands", """{"mine":true}""", "again", Ct)).Error.ShouldBeNull();
            (await UntilAsync(() => aliceLive.SnapshotItems<CommandLiveItem>("again"), "the second snapshot")).ShouldContain(c => c.Id == id && c.State == "verified");
        });
    }

    [Fact]
    public async Task CMD_I_012_Available_commands_of_a_device_for_admin_and_non_admin_with_the_fallback_authorizer()
    {
        await using var node = await StartAsync("i012");
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            using var stranger = Http(node, UserId.From(Guid.CreateVersion7()));

            var forBob = (await GetArrayAsync(bob, $"api/v1/devices/{doors[0].Value}/commands")).Select(c => c!["command"]!.GetValue<string>()).ToList();
            var forAlice = await GetArrayAsync(alice, $"api/v1/devices/{doors[0].Value}/commands");
            forBob.ShouldContain("openable.open");
            forBob.ShouldContain("doorMode.setMode");
            // The values that make `setMode` critical: offered to the administrator only, as the request itself would be.
            async Task<IEnumerable<string>> Raising(HttpClient client) =>
                (await GetArrayAsync(client, $"api/v1/devices/{doors[0].Value}/commands")).Single(c => c!["command"]!.GetValue<string>() == "doorMode.setMode")!
                    ["byArgument"]!.AsArray().Select(r => r!["value"]!.GetValue<string>());
            (await Raising(bob)).ShouldContain("lockedDown");
            (await Raising(alice)).ShouldBeEmpty();

            // The door's definitions are normal or sensitive: an operator may run them all (critical comes only from
            // arguments). Each entry says what running it takes. Unknown users may run nothing.
            forAlice.Select(c => c!["command"]!.GetValue<string>()).ShouldBe(forBob);
            var open = forAlice.Single(c => c!["command"]!.GetValue<string>() == "openable.open")!;
            open["effectiveRisk"]!.GetValue<string>().ShouldBe("sensitive");
            open["requiresApproval"]!.GetValue<bool>().ShouldBeFalse();
            open["parameters"]!["type"]!.GetValue<string>().ShouldBe("object"); // the JSON schema itself (UIO §10.1)
            (await GetArrayAsync(stranger, $"api/v1/devices/{doors[0].Value}/commands")).ShouldBeEmpty();
            (await GetArrayAsync(bob, $"api/v1/devices/{Guid.CreateVersion7()}/commands")).ShouldBeEmpty();

            // Raised to critical by its argument: the operator is refused, the administrator is not.
            var lockdown = new { target = new { deviceId = doors[0].Value }, command = "doorMode.setMode", arguments = new { mode = "lockedDown" }, reason = "drill", stepUpToken = "ok" };
            (await PostAsync(alice, "api/v1/commands", lockdown, HttpStatusCode.Forbidden))["code"]!.GetValue<string>().ShouldBe("common.forbidden");
            await PostAsync(bob, "api/v1/commands", lockdown, HttpStatusCode.Accepted);
        });
    }

    [Fact]
    public async Task CMD_I_013_Group_API_and_retry_of_the_failed_children()
    {
        await using var node = await StartAsync("i013");
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var failures = new[] { new { command = "openable.open", mode = "refuse", probability = 1.0 } };
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node,
                new { profile = "office", doors = 2, areas = 1, zonesPerArea = 1, seed = 3, activity = "calm", failures }, 2);
            using var alice = Http(node, _users.Alice);
            using var carol = Http(node, _users.Carol);
            await using var live = await LiveClient.StartAsync(node.BaseAddress, Token(_users.Alice), HttpTransportType.WebSockets, Ct);

            // A group's risk is one above its highest child: critical, so a reason and a step-up proof.
            var targets = new { deviceIds = doors.Take(2).Select(d => d.Value).ToArray() };
            var accepted = await PostAsync(alice, "api/v1/commands",
                new { target = targets, command = "openable.open", reason = "evening round", stepUpToken = "ok" }, HttpStatusCode.Accepted);
            accepted["isGroup"]!.GetValue<bool>().ShouldBeTrue();
            accepted["targetCount"]!.GetValue<int>().ShouldBe(2);
            var groupId = Guid.Parse(accepted["id"]!.GetValue<string>());
            (await live.SubscribeAsync("commandGroups", $$"""{"ids":["{{groupId}}"]}""", "group", Ct)).Error.ShouldBeNull();

            var group = await UntilAsync(async () => await GetAsync(alice, $"api/v1/command-groups/{groupId}", HttpStatusCode.OK) is { } g
                && g["completedAt"] is not null ? g : null, "the group to complete");
            group["counters"]!["failed"]!.GetValue<int>().ShouldBe(2);
            group["children"]!.AsArray().Select(c => c!["state"]!.GetValue<string>()).ShouldAllBe(s => s == "failed");
            await UntilAsync(() => (live.SnapshotItems<CommandGroupLiveItem>("group") ?? []).Concat(live.Deltas<CommandGroupLiveItem>("group").Select(d => d.Item))
                .FirstOrDefault(g => g.Id == groupId && g.Pending == 0 && g.Failed == 2), "the group's completion on the topic");

            // The children are listed under the group; another user can neither read nor retry it.
            (await GetPageAsync(alice, $"api/v1/commands?group={groupId}")).Count.ShouldBe(2);
            await GetAsync(carol, $"api/v1/command-groups/{groupId}", HttpStatusCode.NotFound);
            await PostAsync(carol, $"api/v1/command-groups/{groupId}/retry", new { stepUpToken = "ok" }, HttpStatusCode.NotFound);

            // A step-up proof is used once: the retry needs a fresh one.
            (await PostAsync(alice, $"api/v1/command-groups/{groupId}/retry", new { stepUpToken = "ok" }, HttpStatusCode.Forbidden))["code"]!.GetValue<string>()
                .ShouldBe("identity.stepup.invalid");
            var retry = await PostAsync(alice, $"api/v1/command-groups/{groupId}/retry", new { stepUpToken = "ok-2" }, HttpStatusCode.Accepted);
            retry["isGroup"]!.GetValue<bool>().ShouldBeTrue();
            retry["targetCount"]!.GetValue<int>().ShouldBe(2);
            var retried = await GetAsync(alice, $"api/v1/command-groups/{retry["id"]!.GetValue<string>()}", HttpStatusCode.OK);
            retried["retryOf"]!.GetValue<string>().ShouldBe(groupId.ToString());
        });
    }

    [Fact]
    public async Task CMD_I_016_A_group_request_sent_again_after_a_restart_gives_the_same_group()
    {
        await using var node = await StartAsync("i016");
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            var body = new
            {
                target = new { deviceIds = doors.Take(2).Select(d => d.Value).ToArray() },
                command = "openable.open",
                reason = "evening round",
                stepUpToken = "ok",
                clientCommandId = "round-1",
            };
            string groupId;
            using (var alice = Http(node, _users.Alice))
            {
                groupId = (await PostAsync(alice, "api/v1/commands", body, HttpStatusCode.Accepted))["id"]!.GetValue<string>();
                await UntilAsync(async () => await GetAsync(alice, $"api/v1/command-groups/{groupId}", HttpStatusCode.OK) is { } g
                    && g["completedAt"] is not null ? g : null, "the group to complete");
            }

            await node.RestartAsync(Ct);

            using var again = Http(node, _users.Alice);
            var repeated = await PostAsync(again, "api/v1/commands", body, HttpStatusCode.Accepted);
            repeated["id"]!.GetValue<string>().ShouldBe(groupId);
            repeated["targetCount"]!.GetValue<int>().ShouldBe(2);
            (await PostAsync(again, "api/v1/commands", new { body.target, body.command, reason = "another round", stepUpToken = "ok-2", body.clientCommandId },
                HttpStatusCode.Conflict))["code"]!.GetValue<string>().ShouldBe("commands.group.key_reused");
            (await GetPageAsync(again, "api/v1/commands")).Count.ShouldBe(2, "no second command");
        });
    }

    [Fact]
    public async Task CMD_I_014_Cancel_via_the_API_by_the_issuer_or_with_cancelAny()
    {
        await using var node = await StartAsync("i014");
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            using var carol = Http(node, _users.Carol);
            var later = DateTimeOffset.UtcNow.AddHours(1);
            async Task<Guid> QueueAsync(DeviceId door) => Guid.Parse((await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = door.Value }, command = "openable.open", notBefore = later }, HttpStatusCode.Accepted))["id"]!.GetValue<string>());

            var first = await QueueAsync(doors[0]);
            (await PostAsync(carol, $"api/v1/commands/{first}/cancel", new { }, HttpStatusCode.Forbidden))["code"]!.GetValue<string>().ShouldBe("common.forbidden");
            await PostAsync(alice, $"api/v1/commands/{first}/cancel", new { }, HttpStatusCode.NoContent);
            await UntilStateAsync(alice, first, "cancelled");
            (await PostAsync(alice, $"api/v1/commands/{first}/cancel", new { }, HttpStatusCode.Conflict))["code"]!.GetValue<string>().ShouldBe("commands.cancel.too_late");

            // An administrator holds commands.cancelAny (M2 fallback).
            var second = await QueueAsync(doors[1]);
            await PostAsync(bob, $"api/v1/commands/{second}/cancel", new { }, HttpStatusCode.NoContent);
            await UntilStateAsync(alice, second, "cancelled");
            await PostAsync(alice, $"api/v1/commands/{Guid.CreateVersion7()}/cancel", new { }, HttpStatusCode.NotFound);
        });
    }

    [Fact]
    public async Task CMD_I_015_Command_records_reach_history_and_recent_commands_are_listed_per_user()
    {
        await using var node = await StartAsync("i015", history: true);
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var from = DateTimeOffset.UtcNow.AddMinutes(-1);
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            using var carol = Http(node, _users.Carol);
            var accepted = await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = doors[0].Value }, command = "openable.open", reason = "delivery" }, HttpStatusCode.Accepted);
            var id = Guid.Parse(accepted["id"]!.GetValue<string>());
            await UntilStateAsync(alice, id, "verified");

            // History folds every record of the command into one row.
            var queries = node.Services.GetRequiredService<IHistoryQueries>();
            var row = await UntilAsync(async () =>
            {
                var page = await queries.QueryCommandsAsync(new CommandHistoryQuery(from, DateTimeOffset.UtcNow.AddMinutes(1), IssuerUser: _users.Alice), new PageRequest(), Ct);
                return page.IsSuccess ? page.Value.Items.FirstOrDefault(r => r.Id == id && r.State == CommandHistoryState.Verified) : null;
            }, "the command's history row");
            row.Path.ShouldBe("openable.open");
            row.DeviceId.ShouldBe(doors[0].Value);
            row.Reason.ShouldBe("delivery");
            row.IssuerUser.ShouldBe(_users.Alice.Value);

            // The recent list (24 h): Alice sees her own; Carol none of Alice's; Bob (commands.viewAll) every one, filtered.
            (await GetPageAsync(alice, "api/v1/commands?mine=true")).ShouldContain(c => c!["id"]!.GetValue<string>() == id.ToString());
            (await GetPageAsync(carol, "api/v1/commands")).ShouldBeEmpty();
            (await GetPageAsync(bob, $"api/v1/commands?device={doors[0].Value}&state=verified")).ShouldContain(c => c!["id"]!.GetValue<string>() == id.ToString());
            (await GetPageAsync(bob, "api/v1/commands?state=failed")).ShouldBeEmpty();
            (await GetPageAsync(bob, "api/v1/commands?mine=true")).ShouldBeEmpty();
            await GetAsync(alice, "api/v1/commands?state=nope", HttpStatusCode.BadRequest);

            // Paging: one per page, newest first, then the next page.
            await PostAsync(alice, "api/v1/commands", new { target = new { deviceId = doors[1].Value }, command = "openable.open" }, HttpStatusCode.Accepted);
            var firstPage = await GetAsync(alice, "api/v1/commands?mine=true&limit=1", HttpStatusCode.OK);
            firstPage["items"]!.AsArray().Count.ShouldBe(1);
            var cursor = firstPage["nextCursor"]!.GetValue<string>();
            var secondPage = await GetAsync(alice, "api/v1/commands?mine=true&limit=1&cursor=" + Uri.EscapeDataString(cursor), HttpStatusCode.OK);
            secondPage["items"]![0]!["id"]!.GetValue<string>().ShouldBe(id.ToString());
        });
    }

    [Fact]
    public async Task CMD_I_017_History_of_commands_over_REST_for_the_readers_of_the_recent_list()
    {
        await using var node = await StartAsync("i017", history: true);
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture));
            var now = DateTimeOffset.UtcNow;
            var window = $"from={Iso(now.AddDays(-1))}&to={Iso(now.AddDays(1))}";
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            using var carol = Http(node, _users.Carol);
            List<string> ids = [];
            foreach (var door in doors.Take(2))
            {
                var accepted = await PostAsync(alice, "api/v1/commands",
                    new { target = new { deviceId = door.Value }, command = "openable.open", reason = "delivery" }, HttpStatusCode.Accepted);
                ids.Add(accepted["id"]!.GetValue<string>());
                await UntilStateAsync(alice, Guid.Parse(ids[^1]), "verified");
            }

            var items = await UntilAsync(async () => await GetPageAsync(alice, $"api/v1/history/commands?state=verified&{window}") is { Count: 2 } both ? both : null, "both commands in the history");

            // Newest first, and the same values as the recent command.
            items.Select(c => c!["id"]!.GetValue<string>()).ShouldBe([ids[1], ids[0]]);
            var recent = await GetAsync(alice, $"api/v1/commands/{ids[0]}", HttpStatusCode.OK);
            foreach (var field in _sharedFields)
            {
                JsonNode.DeepEquals(items[1]![field], recent[field]).ShouldBeTrue($"{field}: {items[1]![field]?.ToJsonString()} / {recent[field]?.ToJsonString()}");
            }

            // Carol sees none of Alice's; Bob (commands.viewAll) every one, but none of his own.
            (await GetPageAsync(carol, $"api/v1/history/commands?{window}")).ShouldBeEmpty();
            (await GetPageAsync(bob, $"api/v1/history/commands?device={doors[0].Value}&path=openable.open&{window}")).Single()!["id"]!.GetValue<string>().ShouldBe(ids[0]);
            (await GetPageAsync(bob, $"api/v1/history/commands?mine=true&{window}")).ShouldBeEmpty();

            // Paging; the cursor is of no use to another user or with other filters.
            var first = await GetAsync(alice, $"api/v1/history/commands?limit=1&{window}", HttpStatusCode.OK);
            var cursor = "cursor=" + Uri.EscapeDataString(first["nextCursor"]!.GetValue<string>());
            (await GetPageAsync(alice, $"api/v1/history/commands?limit=1&{window}&{cursor}")).Single()!["id"]!.GetValue<string>().ShouldBe(ids[0]);
            (await GetAsync(bob, $"api/v1/history/commands?limit=1&{window}&{cursor}", HttpStatusCode.BadRequest))["code"]!.GetValue<string>().ShouldBe("common.cursor.invalid");
            await GetAsync(alice, $"api/v1/history/commands?limit=1&state=verified&{window}&{cursor}", HttpStatusCode.BadRequest);

            // Never without a time range, nor over a long one without a device; the error names the limit.
            await GetAsync(alice, "api/v1/history/commands", HttpStatusCode.BadRequest);
            await GetAsync(alice, $"api/v1/history/commands?from={Iso(now.AddDays(1))}&to={Iso(now.AddDays(2))}", HttpStatusCode.BadRequest);
            var year = $"from={Iso(now.AddDays(-300))}&to={Iso(now)}";
            (await GetAsync(alice, $"api/v1/history/commands?{year}", HttpStatusCode.BadRequest))["args"]!["maxDays"]!.GetValue<int>().ShouldBe(31);
            await GetAsync(alice, $"api/v1/history/commands?device={doors[0].Value}&{year}", HttpStatusCode.OK);
        });
    }

    [Fact]
    public async Task CMD_I_018_Own_commands_are_listed_also_outside_the_scope_of_viewAll()
    {
        // Carol holds commands.viewAll on the first door only.
        var rights = new ViewAllOn(_users.Carol);
        await using var node = await StartAsync("i018", history: true, permissions: rights);
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture));
            var window = $"from={Iso(DateTimeOffset.UtcNow.AddDays(-1))}&to={Iso(DateTimeOffset.UtcNow.AddDays(1))}";
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var carol = Http(node, _users.Carol);
            async Task<string> OpenAsync(HttpClient user, DeviceId door)
            {
                var id = (await PostAsync(user, "api/v1/commands", new { target = new { deviceId = door.Value }, command = "openable.open" }, HttpStatusCode.Accepted))["id"]!.GetValue<string>();
                await UntilStateAsync(user, Guid.Parse(id), "verified");
                return id;
            }

            var inScope = await OpenAsync(alice, doors[0]);
            await OpenAsync(alice, doors[1]);
            var own = await OpenAsync(carol, doors[1]);
            await UntilAsync(async () => await GetPageAsync(alice, $"api/v1/history/commands?state=verified&{window}") is { Count: 2 } both ? both : null, "Alice's commands in the history");
            await UntilAsync(async () => await GetPageAsync(carol, $"api/v1/history/commands?mine=true&state=verified&{window}") is { Count: 1 } one ? one : null, "Carol's command in the history");

            rights.Devices = new HashSet<DeviceId> { doors[0] };
            await SeesAsync(own, inScope);

            // With viewAll on no device at all, her own remain.
            rights.Devices = new HashSet<DeviceId>();
            await SeesAsync(own);

            async Task SeesAsync(params string[] expected)
            {
                foreach (var path in new[] { "api/v1/commands", $"api/v1/history/commands?{window}" })
                {
                    var seen = (await GetPageAsync(carol, path)).Select(c => c!["id"]!.GetValue<string>()).ToList();
                    string.Join(", ", seen).ShouldBe(string.Join(", ", expected), path);
                }
            }
        });
    }

    [Fact]
    public async Task CMD_I_019_A_command_that_waited_is_not_sent_when_its_requester_lost_the_right()
    {
        var rights = new FourEyes(_users.Bob) { ApprovalRequired = false };
        await using var node = await StartAsync("i019", rights);
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);
            using var alice = Http(node, _users.Alice);
            using var bob = Http(node, _users.Bob);
            async Task<Guid> OpenAsync(DeviceId door, DateTimeOffset? notBefore) => Guid.Parse((await PostAsync(alice, "api/v1/commands",
                new { target = new { deviceId = door.Value }, command = "openable.open", notBefore }, HttpStatusCode.Accepted))["id"]!.GetValue<string>());

            var queued = await OpenAsync(doors[0], DateTimeOffset.UtcNow.AddSeconds(4));
            rights.ApprovalRequired = true;
            var unapproved = await OpenAsync(doors[1], null);
            rights.Lost = _users.Alice;

            (await PostAsync(bob, $"api/v1/commands/{unapproved}/approve", new { }, HttpStatusCode.Conflict))["code"]!.GetValue<string>()
                .ShouldBe("commands.requester_right_lost");
            await UntilStateAsync(alice, unapproved, "rejected");
            var ended = await UntilStateAsync(alice, queued, "rejected", "succeeded", "verified");
            ended["state"]!.GetValue<string>().ShouldBe("rejected");
            ended["dispatchedAt"].ShouldBeNull();
        });
    }

    [Fact]
    public async Task CMD_I_020_A_command_is_once_in_the_audit_trail_also_when_the_node_before_did_not_write_it()
    {
        await using var node = await StartAsync("i020", audit: true);
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, _calm, 2);

            // No snapshot of the commands from here on, as before a kill: the next start replays them from the log.
            foreach (var (table, column, value) in new[] { ("checkpoints", "consumer", "commands"), ("items", "kind", "command") })
            {
                await node.ScalarAsync<object>($"""
                    CREATE FUNCTION wp_state.no_{table}() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END';
                    CREATE TRIGGER no_commands BEFORE INSERT OR UPDATE ON wp_state.{table} FOR EACH ROW WHEN (NEW.{column} = '{value}') EXECUTE FUNCTION wp_state.no_{table}();
                    """, Ct);
            }

            using var alice = Http(node, _users.Alice);
            var ids = new List<Guid>();
            foreach (var door in doors.Take(2))
            {
                ids.Add(Guid.Parse((await PostAsync(alice, "api/v1/commands", new { target = new { deviceId = door.Value }, command = "openable.open", reason = "delivery" },
                    HttpStatusCode.Accepted))["id"]!.GetValue<string>()));
                await UntilStateAsync(alice, ids[^1], "verified", "succeeded");
                var written = await AuditedAsync(node, ids.Count);
                var record = written[^1];
                (record.Action.Value, record.Actor.Id, record.Reason, record.CorrelationId).ShouldBe(("commands.requested", _users.Alice.Value, "delivery", ids[^1]));
                record.Objects.ShouldHaveSingleItem().Id.ShouldBe(door.Value);
            }

            // The second record never reached the database.
            await node.ScalarAsync<object>("ALTER TABLE wp_audit.records DISABLE TRIGGER USER", Ct);
            await node.ScalarAsync<object>("DELETE FROM wp_audit.records WHERE correlation_id = @id", Ct, ("id", ids[1]));
            (await AuditedAsync(node, 1)).ShouldHaveSingleItem().CorrelationId.ShouldBe(ids[0]);
            await node.RestartAsync(Ct);

            (await AuditedAsync(node, 2)).Select(r => r.CorrelationId).ShouldBe(ids.Select(i => (Guid?)i));
            (await node.ScalarAsync<long>("SELECT count(*) FROM wp_audit.records WHERE action LIKE 'commands.%' AND record_id IS NOT NULL", Ct)).ShouldBe(2);
        });
    }

    /// <summary>The commands in the audit trail, once there are <paramref name="count"/>, oldest first.</summary>
    private static async Task<IReadOnlyList<AuditEntry>> AuditedAsync(ConnectionNode node, int count)
    {
        IReadOnlyList<AuditEntry> found = [];
        await Eventually.UntilAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            found = (await node.Services.GetRequiredService<IAuditQuery>().QueryAsync(new AuditQuery(now.AddHours(-1), now.AddHours(1), ActionPrefixes: ["commands."],
                Sort: SortDirection.Ascending), new PageRequest(10), Ct)).Value.Items;
            return found.Count >= count;
        }, TestTimeouts.Container, ct: Ct);
        return found;
    }

    /// <summary>Everything needs only a signed-in user, but <c>commands.viewAll</c> is <paramref name="holder"/>'s, on <see cref="Devices"/>.</summary>
    private sealed class ViewAllOn(UserId holder) : IPermissionEvaluator, IVisibleScope
    {
        public IReadOnlySet<DeviceId>? Devices { get; set; } = new HashSet<DeviceId>();

        public bool IsEverything => false;

        public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult(user.IsAuthenticated && (permission.Value != "commands.viewAll" || user.UserId == holder));

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult<IVisibleScope>(permission.Value == "commands.viewAll" ? this : EverythingScope.Instance);
    }

    private Task<ConnectionNode> StartAsync(string name, ICommandAuthorizer? authorizer = null, bool history = false, IPermissionEvaluator? permissions = null, bool audit = false)
    {
        IWatchpointModule[] modules = history ? [new StateModule(), new HistoryModule(), new CommandsModule()] : [new StateModule(), new CommandsModule()];
        modules = audit ? [.. modules, new AuditModule()] : modules;
        var settings = new Dictionary<string, string?> { ["History:MaxWait"] = "00:00:00.2" };
        return ConnectionNode.StartAsync(postgres, "cmdapi-" + name, new NodeOptions(modules, settings, services =>
        {
            services.AddSingleton<IUserDirectory>(_users);
            services.AddSingleton<IUserNames>(_users);
            services.TryAddSingleton<IStepUpValidator, AnyStepUp>();
            if (authorizer is not null)
            {
                services.AddSingleton(authorizer);
            }

            if (permissions is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(permissions));
            }
        }), Ct);
    }

    private string Token(UserId user) => TestApi.UserToken(user, _users.IsAdministrator(user));

    private HttpClient Http(ConnectionNode node, UserId user) => new HttpClient { BaseAddress = node.BaseAddress }.WithToken(Token(user));

    private static async Task<JsonNode> PostAsync(HttpClient http, string path, object body, HttpStatusCode expected)
    {
        using var response = await http.PostAsJsonAsync(path, body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, $"POST {path}: {text}");
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
    }

    private static async Task<JsonNode> GetAsync(HttpClient http, string path, HttpStatusCode expected)
    {
        using var response = await http.GetAsync(path, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, $"GET {path}: {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<JsonArray> GetArrayAsync(HttpClient http, string path) => (await GetAsync(http, path, HttpStatusCode.OK)).AsArray();

    private static async Task<JsonArray> GetPageAsync(HttpClient http, string path) => (await GetAsync(http, path, HttpStatusCode.OK))["items"]!.AsArray();

    private static Task<JsonNode> UntilStateAsync(HttpClient http, Guid id, params string[] states) =>
        UntilAsync(async () => await GetAsync(http, $"api/v1/commands/{id}", HttpStatusCode.OK) is { } c && states.Contains(c["state"]!.GetValue<string>()) ? c : null,
            $"command {id} in {string.Join(" or ", states)}");

    private static Task<T> UntilAsync<T>(Func<T?> probe, string because)
        where T : class => UntilAsync(() => Task.FromResult(probe()), because);

    private static async Task<T> UntilAsync<T>(Func<Task<T?>> probe, string because)
        where T : class
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            if (await probe() is { } found)
            {
                return found;
            }

            if (TimeProvider.System.GetElapsedTime(started) > _wait)
            {
                throw new TimeoutException(because);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        }
    }

    /// <summary>Every command needs a second person, unless told otherwise; only <paramref name="approver"/> may approve.</summary>
    private sealed class FourEyes(UserId approver) : ICommandAuthorizer
    {
        private volatile object? _lost;
        private volatile bool _approvalRequired = true;

        /// <summary>Who has no right to any command any more.</summary>
        public UserId? Lost { get => (UserId?)_lost; set => _lost = value; }

        public bool ApprovalRequired { get => _approvalRequired; set => _approvalRequired = value; }

        public CommandAuthorization Authorize(CommandIssuer issuer, Device device, CommandDefinition command, Risk effectiveRisk,
            IReadOnlyDictionary<string, WpValue> arguments, DateTimeOffset now) => issuer.Identity.Value == Lost?.Value
                ? CommandAuthorization.Deny(CommonErrors.Forbidden(PermissionCode.FromTrusted("commands.openable.open")))
                : CommandAuthorization.Allow(new CommandConstraints(ApprovalRequired: ApprovalRequired));

        public bool CanApprove(UserId user, Command command, DateTimeOffset now) => user == approver;
    }

    private sealed class AnyStepUp : IStepUpValidator
    {
        public Result Validate(string stepUpToken, SessionId session) => Result.Success();
    }

    /// <summary>Alice and Carol (operators), Bob (administrator); any other user is unknown.</summary>
    internal sealed class TestUsers : IUserDirectory, IUserNames
    {
        private readonly Dictionary<UserId, User> _users = [];

        public TestUsers()
        {
            Alice = Add("alice", administrator: false);
            Bob = Add("bob", administrator: true);
            Carol = Add("carol", administrator: false);
        }

        public event EventHandler<UserChangedEventArgs>? Changed { add { } remove { } }

        public UserId Alice { get; }

        public UserId Bob { get; }

        public UserId Carol { get; }

        public bool IsAdministrator(UserId id) => _users.TryGetValue(id, out var user) && user.Administrator;

        public Result<User> Get(UserId id) => _users.TryGetValue(id, out var user) ? user : Error.NotFound("identity.user.not_found", ("id", id.Value));

        public string? NameOf(UserId? id) => id is { } user && _users.TryGetValue(user, out var found) ? found.DisplayName : null;

        public Result<User> FindByLogin(string login) => throw new NotSupportedException();

        public Page<User> Query(UserQuery query, PageRequest page) => throw new NotSupportedException();

        public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();

        private UserId Add(string login, bool administrator)
        {
            var id = UserId.From(Guid.CreateVersion7());
            _users[id] = new User(id, login, login, null, null, "en", null, UserKind.Person, true, administrator, AuthSource.Local,
                null, null, null, null, new HashSet<ClientKind>(), [], null!, default, null, false, null, null, 1);
            return id;
        }
    }
}
