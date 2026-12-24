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
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Configuration;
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

        using var denied = await client.PutAsJsonAsync($"/api/v1/users/{target.Value}/grants", Document(NotHeld), Ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await denied.Content.ReadAsStringAsync(Ct));
        var problem = JsonDocument.Parse(await denied.Content.ReadAsStringAsync(Ct)).RootElement;
        problem.GetProperty("code").GetString().ShouldBe(RightsErrors.EscalationDeniedCode);
        _h.GrantsOf(target).ShouldBeEmpty("nothing was stored");

        // A permission the actor holds, within the actor's own scope, is given.
        using var given = await client.PutAsJsonAsync($"/api/v1/users/{target.Value}/grants", Document(Held), Ct);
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

        using var refused = await client.PutAsJsonAsync($"/api/v1/users/{target.Value}/grants", Document(Held, "gone"), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Ct)).RootElement;
        problem.GetProperty("code").GetString().ShouldBe(RightsErrors.CalendarUnknownCode);
        problem.GetProperty("args").GetProperty("calendar").GetString().ShouldBe("gone");
        _h.GrantsOf(target).ShouldBeEmpty();

        using var given = await client.PutAsJsonAsync($"/api/v1/users/{target.Value}/grants", Document(Held, "office"), Ct);
        given.StatusCode.ShouldBe(HttpStatusCode.OK, await given.Content.ReadAsStringAsync(Ct));
        _usage.Open.ShouldBe(0, "the calendar may be deleted again once the grant is stored");
        _usage.Begun.ShouldBe(["office"]);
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
        builder.Services.AddSingleton<IPermissionCatalogue>(_h.H.Catalogue);
        builder.Services.AddSingleton<IUserGroupService>(_h.Groups);
        builder.Services.AddSingleton(_h.Guard);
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
