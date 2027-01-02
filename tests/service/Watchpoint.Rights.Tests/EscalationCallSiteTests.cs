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
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Testing.Http;
using Watchpoint.Testing.Scheduling;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>
/// The escalation guard (spec RGT §10) where non-administrators reach it: <c>PUT /users/{id}/grants</c>, a CFG publish of
/// <c>rights.grants</c> and the rights copy (U8, spec IDN §3), RGT-U-091…RGT-U-093.
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "RGT")]
public sealed class EscalationCallSiteTests : IDisposable
{
    private const string Held = "alarms.mute";
    private const string NotHeld = "config.publish";
    private readonly CopyHarness _h = new();
    private readonly FakeCalendarUsage _usage = new("office");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task RGT_U_091_Put_grants_by_a_non_administrator_is_refused_for_a_permission_the_actor_does_not_hold()
    {
        var target = _h.NewUser("target");
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakeTokens.Token);

        using var denied = await client.PutVersionedAsync($"/api/v1/users/{target.Value}/grants", 0, Document(NotHeld), Ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await denied.Content.ReadAsStringAsync(Ct));
        var problem = JsonDocument.Parse(await denied.Content.ReadAsStringAsync(Ct)).RootElement;
        problem.GetProperty("code").GetString().ShouldBe(RightsErrors.EscalationDeniedCode);
        _h.GrantsOf(target).ShouldBeEmpty("nothing was stored");

        // A permission the actor holds, within the actor's own scope, is given.
        using var given = await client.PutVersionedAsync($"/api/v1/users/{target.Value}/grants", 0, Document(Held), Ct);
        given.StatusCode.ShouldBe(HttpStatusCode.OK, await given.Content.ReadAsStringAsync(Ct));
        _h.GrantsOf(target).Select(g => g.Permission.Value).ShouldBe([Held]);
    }

    [Fact]
    public async Task RGT_U_092_A_publish_of_rights_grants_by_a_non_administrator_is_refused_for_a_permission_the_actor_does_not_hold()
    {
        var target = _h.NewUser("target");
        var entry = (string permission) => new EntryRequest(new ConfigObjectRef("rights.grants", target.Value), EntryOperation.Create, null,
            GrantsObjectType.ToContent([Harness.Grant(target, permission)]));

        var denied = await _h.QuickEdit.ApplyAsync([entry(NotHeld)], _h.Actor, null, Ct);
        denied.Error.Code.Value.ShouldBe(RightsErrors.EscalationDeniedCode);
        (denied.Error.Args["permission"], denied.Error.Args["reason"]).ShouldBe(((object?)NotHeld, (object?)"permission_not_held"));
        _h.GrantsOf(target).ShouldBeEmpty("the publish was refused");

        (await _h.QuickEdit.ApplyAsync([entry(Held)], _h.Actor, null, Ct)).IsSuccess.ShouldBeTrue();
        _h.GrantsOf(target).Select(g => g.Permission.Value).ShouldBe([Held]);
    }

    [Fact]
    public async Task RGT_U_157_A_refused_publish_or_copy_is_in_the_audit_and_a_preview_is_not()
    {
        var target = _h.NewUser("target");
        var entry = new EntryRequest(new ConfigObjectRef("rights.grants", target.Value), EntryOperation.Create, null, GrantsObjectType.ToContent([Harness.Grant(target, NotHeld)]));
        (await _h.QuickEdit.ApplyAsync([entry], _h.Actor, null, Ct)).IsSuccess.ShouldBeFalse();
        var refused = _h.Audit.Records.ShouldHaveSingleItem();
        (refused.Action.Value, refused.Outcome, refused.Severity, refused.Actor.Id).ShouldBe(("rights.escalationDenied", AuditOutcome.Denied, AuditSeverity.Sensitive, _h.Actor.Value));
        refused.Objects.ShouldHaveSingleItem().Id.ShouldBe(target.Value);
        refused.Details!.Value.GetRawText().ShouldBe("""{"origin":"publish","reason":"permission_not_held","permission":"config.publish"}""");
        _h.Audit.Records.Clear();

        // The actor loses the right between the preview and the copy.
        var template = _h.Template("tpl", Held);
        var preview = await _h.PreviewAsync(CopyHarness.Request(template, [target]));
        _h.H.Store.SetCommitted([(_h.Actor, [])]);
        (await _h.Copy.PreviewAsync(CopyHarness.Request(template, [target]), _h.Actor, Ct)).IsSuccess.ShouldBeFalse();
        _h.Audit.Records.ShouldBeEmpty("a preview changes nothing");
        (await _h.Copy.ApplyAsync(preview.PreviewId, _h.Actor, null, Ct)).IsSuccess.ShouldBeFalse();
        _h.Audit.Records.ShouldHaveSingleItem().Details!.Value.GetRawText().ShouldBe("""{"origin":"copy","reason":"rights_edit_required","permission":"config.rights.edit"}""");
    }

    [Fact]
    public async Task RGT_U_158_An_entry_about_many_grants_and_members_keeps_its_details()
    {
        var target = _h.NewUser("target");
        var wide = new GrantScope(Devices: [.. Enumerable.Range(0, 500).Select(_ => DeviceId.New())]);
        IReadOnlyList<RightGrant> many = [.. Enumerable.Range(0, 300).Select(i => Harness.Grant(target, "operate.view", wide with { Servers = [ServerId.New()] }))];
        await _h.Changes.GrantsChangedAsync(_h.Actor, target, many, [], "api");
        await _h.GroupAsync([.. Enumerable.Range(0, 3_000).Select(_ => UserId.New())]);

        _h.Audit.Records.Count.ShouldBe(2);
        _h.Audit.Records.ShouldAllBe(r => r.Details!.Value.GetRawText().Length < 64 * 1024, "larger details are not kept (AUD §5)");
        _h.Audit.Records[0].Details!.Value.GetProperty("removedCount").GetInt32().ShouldBe(300);
        _h.Audit.Records[1].Details!.Value.GetProperty("membersAddedCount").GetInt32().ShouldBe(3_000);
    }

    [Fact]
    public async Task RGT_U_159_A_change_of_rights_does_not_fail_when_the_audit_does_and_its_entry_comes_later()
    {
        var (target, other) = (_h.NewUser("target"), _h.NewUser("other"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakeTokens.Token);
        _h.Audit.Fails = true;

        using (var given = await client.PutVersionedAsync($"/api/v1/users/{target.Value}/grants", 0, Document(Held), Ct))
        {
            given.StatusCode.ShouldBe(HttpStatusCode.OK, await given.Content.ReadAsStringAsync(Ct));
        }

        (await _h.Groups.CreateAsync(LocalizedName.Of("g"), null, [target], [], _h.Actor, Ct)).IsSuccess.ShouldBeTrue();
        var entry = new EntryRequest(new ConfigObjectRef("rights.grants", other.Value), EntryOperation.Create, null, GrantsObjectType.ToContent([Harness.Grant(other, NotHeld)]));
        (await _h.QuickEdit.ApplyAsync([entry], _h.Actor, null, Ct)).Error.Code.Value.ShouldBe(RightsErrors.EscalationDeniedCode, "the answer stays the refusal");
        _h.Audit.Records.ShouldBeEmpty();
        _h.Changes.Read().Waiting.ShouldBe(3);

        _h.Audit.Fails = false;
        await _h.Changes.DisposeAsync();
        _h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["rights.grantsChanged", "rights.groupChanged", "rights.escalationDenied"]);
        _h.Changes.Read().Lost.ShouldBe(0);
    }

    [Fact]
    public async Task RGT_U_160_A_group_saved_again_as_it_was_is_no_entry()
    {
        static LocalizedName Named(string fr) => new("Guards", new Dictionary<string, string> { ["fr"] = fr });
        var group = (await _h.Groups.CreateAsync(Named("Gardes"), null, [], [], _h.Actor, Ct)).Value;

        group = (await _h.Groups.UpdateAsync(group.Id, new UserGroupUpdate(Name: Named("Gardes")), group.Version, _h.Actor, Ct)).Value;
        _h.Audit.Records.Count.ShouldBe(1, "the creation");

        (await _h.Groups.UpdateAsync(group.Id, new UserGroupUpdate(Name: Named("Gardiens")), group.Version, _h.Actor, Ct)).IsSuccess.ShouldBeTrue();
        _h.Audit.Records.Count.ShouldBe(2);
        _h.Audit.Records[1].Details!.Value.GetProperty("fields").GetString().ShouldBe("name");
    }

    [Fact]
    public async Task RGT_U_093_A_non_administrator_copy_always_leaves_administrators_out()
    {
        var template = _h.Template("tpl", Held);
        var admin = _h.NewUser("other admin", admin: true);
        var person = _h.NewUser("person");
        var keepAdministrators = new CopyExclusions(SkipAdministrators: false);

        var byActor = await _h.PreviewAsync(CopyHarness.Request(template, [admin, person], exclusions: keepAdministrators));
        byActor.Targets.Single(t => t.User == admin).Status.ShouldBe(TargetStatus.Skipped);
        byActor.Targets.Single(t => t.User == admin).SkipReason.ShouldBe(RightsErrors.CopyTargetAdministratorCode);
        byActor.Targets.Single(t => t.User == person).Status.ShouldNotBe(TargetStatus.Skipped);

        var byAdministrator = await _h.PreviewAsync(CopyHarness.Request(template, [admin, person], exclusions: keepAdministrators), _h.Admin);
        byAdministrator.Targets.Single(t => t.User == admin).Status.ShouldNotBe(TargetStatus.Skipped);
    }

    [Fact]
    public async Task RGT_U_094_Put_grants_with_a_calendar_that_does_not_exist_is_refused()
    {
        var target = _h.NewUser("target");
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakeTokens.Token);

        using var refused = await client.PutVersionedAsync($"/api/v1/users/{target.Value}/grants", 0, Document(Held, "gone"), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Ct)).RootElement;
        problem.GetProperty("code").GetString().ShouldBe(RightsErrors.CalendarUnknownCode);
        problem.GetProperty("args").GetProperty("calendar").GetString().ShouldBe("gone");
        _h.GrantsOf(target).ShouldBeEmpty();

        using var given = await client.PutVersionedAsync($"/api/v1/users/{target.Value}/grants", 0, Document(Held, "office"), Ct);
        given.StatusCode.ShouldBe(HttpStatusCode.OK, await given.Content.ReadAsStringAsync(Ct));
        _usage.Open.ShouldBe(0, "the calendar may be deleted again once the grant is stored");
        _usage.Begun.ShouldBe(["office"]);
    }

    [Fact]
    public async Task RGT_U_133_Put_grants_replaces_only_the_version_the_caller_saw()
    {
        var target = _h.NewUser("target");
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakeTokens.Token);
        var path = $"/api/v1/users/{target.Value}/grants";

        using var without = await client.PutAsJsonAsync(path, Document(Held), Ct);
        without.StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        // Two administrators opened the user: the first one saves.
        using var first = await client.PutVersionedAsync(path, 0, Document(Held), Ct);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(Ct));
        var version = JsonDocument.Parse(await first.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("version").GetInt64();
        first.Headers.ETag!.Tag.ShouldBe($"\"{version}\"");

        using var second = await client.PutVersionedAsync(path, 0, new { grants = Array.Empty<object>() }, Ct);
        second.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        _h.GrantsOf(target).Select(g => g.Permission.Value).ShouldBe([Held], "the grant of the first is not lost");

        using var read = await client.GetAsync($"/api/v1/users/{target.Value}/grants", Ct);
        if (read.StatusCode == HttpStatusCode.OK)
        {
            JsonDocument.Parse(await read.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("version").GetInt64().ShouldBe(version);
        }

        using var again = await client.PutVersionedAsync(path, version, new { grants = Array.Empty<object>() }, Ct);
        again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync(Ct));
        _h.GrantsOf(target).ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_156_The_effective_constraints_are_told_as_those_of_the_grant()
    {
        await _h.H.Give(_h.Actor, Harness.Grant(_h.Actor, Held) with
        {
            Constraints = new GrantConstraints(true, false, false, TimeSpan.FromMinutes(10), new PriorityRange(2, 5), new HashSet<ClientKind> { ClientKind.Desktop }, TimeSpan.FromHours(1), 3),
        });
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakeTokens.Token);

        using var response = await client.GetAsync($"/api/v1/users/{_h.Actor.Value}/effective?permission={Held}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        var answer = JsonDocument.Parse(text).RootElement;

        answer.GetProperty("allowed").GetBoolean().ShouldBeTrue();
        var constraints = answer.GetProperty("constraints");
        constraints.GetProperty("maxDurationSeconds").GetDouble().ShouldBe(600);
        (constraints.GetProperty("priorityMin").GetInt32(), constraints.GetProperty("priorityMax").GetInt32()).ShouldBe((2, 5));
        constraints.GetProperty("maxLookbackSeconds").GetDouble().ShouldBe(3600);
        JsonElement.DeepEquals(constraints, answer.GetProperty("explanation")[0].GetProperty("grant").GetProperty("constraints")).ShouldBeTrue();
    }

    [Fact]
    public async Task RGT_U_155_The_list_of_grants_beyond_their_giver_is_for_who_may_see_rights()
    {
        var former = _h.NewUser("former");
        var target = _h.NewUser("target");
        await _h.H.Give(target, Harness.Grant(target, Held) with { CreatedBy = former }, Harness.Grant(target, "alarms.view") with { CreatedBy = default });
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakeTokens.Token);
        const string Path = "/api/v1/users/beyond-giver";

        using var denied = await client.GetAsync(Path, Ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden, "editing users and rights is not seeing them");

        await _h.H.Give(_h.Actor, [.. _h.GrantsOf(_h.Actor), Harness.Grant(_h.Actor, "config.rights.view")]);
        var beyond = await client.GetFromJsonAsync<JsonElement>($"{Path}?user={target.Value}", Ct);
        var item = beyond.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        item.GetProperty("user").GetGuid().ShouldBe(target.Value);
        item.GetProperty("giver").GetGuid().ShouldBe(former.Value);
        item.GetProperty("reason").GetString().ShouldBe("rights_edit_required");
        item.GetProperty("grant").GetProperty("permission").GetString().ShouldBe(Held);
        beyond.GetProperty("totals").GetRawText().ShouldBe("""{"beyondGiver":1,"giverGone":0,"service":1}""");

        var service = await client.GetFromJsonAsync<JsonElement>($"{Path}?kind=service&user={target.Value}", Ct);
        service.GetProperty("items").EnumerateArray().ShouldHaveSingleItem().TryGetProperty("giver", out var nobody).ShouldBe(nobody.ValueKind == JsonValueKind.Null);

        using var unknown = await client.GetAsync(Path + "?kind=wrong", Ct);
        unknown.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static object Document(string permission, string? schedule = null) => new { grants = new[] { new { permission, scope = new { everything = true }, schedule } } };

    /// <summary>The real API pipeline and rights endpoints over the harness, signed in as the non-administrator actor.</summary>
    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(_h.H.Time);
        builder.Services.AddSingleton<ITokenService>(new FakeTokens(_h.Actor, _h.H.Time));
        builder.Services.AddSingleton<ISessionRegistry, NoSessions>();
        builder.Services.AddSingleton<IPermissionEvaluator>(new PermissionEvaluatorAdapter(_h.H.Evaluator, _h.H.Time));
        builder.Services.AddSingleton<IGrantStore>(_h.H.Store);
        builder.Services.AddSingleton<IRightsEvaluator>(_h.H.Evaluator);
        builder.Services.AddSingleton<IPermissionCatalogue>(_h.H.Catalogue);
        builder.Services.AddSingleton<IUserGroupService>(_h.Groups);
        builder.Services.AddSingleton(_h.Guard);
        builder.Services.AddSingleton(_h.Changes);
        builder.Services.AddSingleton<BeyondGiver>();
        builder.Services.AddSingleton(new GrantCalendars(_h.H.Store, _h.Directory, _usage));
        builder.Services.AddWatchpointApi(builder.Configuration,
            new SystemInfo(Guid.CreateVersion7(), "node-1", "development", "1.2.3", ["rights"], ["https://node-1:8443"], null), false);
        var app = builder.Build();
        app.UseWatchpointApi();
        app.MapWatchpointApi();
        app.MapRightsEndpoints();
        await app.StartAsync(Ct);
        return app;
    }

    /// <summary>One token: a desktop session of the (non-administrator) actor.</summary>
    private sealed class FakeTokens(UserId actor, TimeProvider time) : ITokenService
    {
        public const string Token = "actor-token";

        public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(Session session, User user) => throw new NotSupportedException();

        public Task<Result<AccessTokenClaims>> ValidateAccessTokenAsync(string jwt)
        {
            var now = time.GetUtcNow();
            return Task.FromResult(jwt == Token
                ? Result.Success(new AccessTokenClaims(actor, SessionId.New(), ClientKind.Desktop, null, false, "en", "urn:test", "watchpoint", now, now.AddMinutes(10), jwt))
                : (Result<AccessTokenClaims>)IdentityErrors.TokenInvalid());
        }
    }

    private sealed class NoSessions : ISessionRegistry
    {
        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id)
        {
        }
    }
}
