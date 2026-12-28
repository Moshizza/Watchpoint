using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>User administration and session endpoints (spec IDN §7.2, T3.14), API-U-058…API-U-060.</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class UserEndpointTests
{
    private static readonly string[] DesktopOnly = ["desktop"];
    private static readonly string[] Fax = ["fax"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_058_User_reads_create_change_delete_with_permissions_and_validation()
    {
        var fake = new Fakes();
        await using var host = await StartAsync(fake);
        using var admin = host.ClientFor(admin: true);
        using var user = host.ClientFor(admin: false);

        // Reads: config.users.view; the full user JSON, never a secret; the detail adds mfaEnrolled and an ETag.
        (await user.GetAsync("/api/v1/users", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var listed = (await Json(await admin.GetAsync("/api/v1/users", Ct))).GetProperty("items").EnumerateArray().ToList();
        var alice = listed.ShouldHaveSingleItem();
        alice.GetProperty("authSource").GetString().ShouldBe("directory");
        alice.GetProperty("externalProvider").GetString().ShouldBe("corp-ldap");
        alice.GetProperty("kind").GetString().ShouldBe("person");
        alice.GetProperty("allowedClients").EnumerateArray().Select(c => c.GetString()).ShouldBe(["desktop", "web"]);
        alice.GetProperty("allowedWorkstations").EnumerateArray().Select(c => c.GetString()).ShouldBe(["w1"]);
        var policy = alice.GetProperty("sessionPolicy");
        (policy.GetProperty("maxConcurrentSessions").GetInt32(), policy.GetProperty("idleLockMinutes").GetInt32(), policy.GetProperty("maxSessionLengthMinutes").GetInt32())
            .ShouldBe((2, 15, 480));
        alice.GetProperty("mfa").GetString().ShouldBe("notRequired");
        alice.GetProperty("validUntil").ValueKind.ShouldBe(JsonValueKind.String);
        alice.GetProperty("mfaEnrolled").ValueKind.ShouldBe(JsonValueKind.Null);
        foreach (var secret in new[] { "passwordHash", "password", "totpSecret", "recoveryCodes" })
        {
            alice.TryGetProperty(secret, out _).ShouldBeFalse(secret);
        }

        var detail = await admin.GetAsync($"/api/v1/users/{Fakes.Alice.Value}", Ct);
        detail.Headers.ETag!.Tag.ShouldBe("\"7\"");
        (await Json(detail)).GetProperty("mfaEnrolled").GetBoolean().ShouldBeTrue();
        await ProblemTests.ProblemOf(await admin.GetAsync($"/api/v1/users/{Guid.NewGuid()}", Ct), HttpStatusCode.NotFound, "identity.user.not_found");

        // Writes: config.users.edit.
        (await user.PostAsJsonAsync("/api/v1/users", new { login = "x", displayName = "X" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await user.SendAsync(Patch(Fakes.Alice.Value, "{}", 7), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Create: 201 with Location and ETag; the body maps to NewUser and the initial password.
        var created = await admin.PostAsJsonAsync("/api/v1/users", new
        {
            login = "bob.durand",
            displayName = "Bob Durand",
            email = "bob@example.test",
            kind = "template",
            allowedClients = DesktopOnly,
            sessionPolicy = new { maxConcurrentSessions = 1, idleLockMinutes = 10, maxSessionLengthMinutes = 60 },
            mfa = "required",
            password = "Initial-Password-1",
            mustChangePassword = true,
        }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        created.Headers.Location!.ToString().ShouldStartWith("/api/v1/users/");
        created.Headers.ETag.ShouldNotBeNull();
        var (newUser, password) = fake.Created.ShouldHaveSingleItem();
        (newUser.Login, newUser.DisplayName, newUser.Email, newUser.Kind, newUser.Mfa, newUser.MustChangePassword).ShouldBe(
            ("bob.durand", "Bob Durand", "bob@example.test", UserKind.Template, MfaPolicy.Required, true));
        newUser.AllowedClients.ShouldBe([ClientKind.Desktop]);
        newUser.SessionPolicy.ShouldBe(new SessionPolicy(1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(60)));
        password.ShouldBe("Initial-Password-1");
        (await Json(created)).GetProperty("login").GetString().ShouldBe("bob.durand");

        var invalid = await ProblemTests.ProblemOf(await admin.PostAsJsonAsync("/api/v1/users", new { kind = "breakGlass", allowedClients = Fax, extra = 1 }, Ct),
            HttpStatusCode.BadRequest, "common.validation.failed");
        Paths(invalid).ShouldBe(["/allowedClients/0", "/displayName", "/extra", "/kind", "/login"], ignoreOrder: true);

        // Change: If-Match required; absent fields keep their value, null clears an optional one.
        var noVersion = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/users/{Fakes.Alice.Value}") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        (await admin.SendAsync(noVersion, Ct)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var patched = await admin.SendAsync(Patch(Fakes.Alice.Value,
            """{"displayName":"Alice M.","enabled":false,"email":null,"timeZone":"Europe/Paris","validUntil":null,"allowedWorkstations":[],"mfa":"inherit"}""", 7), Ct);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        var (id, update, version) = fake.Updates.ShouldHaveSingleItem();
        (id, version).ShouldBe((Fakes.Alice, 7L));
        (update.DisplayName, update.Enabled, update.TimeZone, update.Mfa).ShouldBe(("Alice M.", (bool?)false, "Europe/Paris", (MfaPolicy?)MfaPolicy.Inherit));
        update.Email.ShouldBeNull();
        update.Phone.ShouldBeNull();
        update.Clear.ShouldBe(UserClearFields.Email | UserClearFields.ValidUntil);
        update.AllowedWorkstations.ShouldBe([]);
        update.Language.ShouldBeNull();
        patched.Headers.ETag!.Tag.ShouldBe("\"8\"");

        var badPatch = await ProblemTests.ProblemOf(await admin.SendAsync(Patch(Fakes.Alice.Value,
            """{"login":"renamed","displayName":"","timeZone":"Mars/Olympus","validFrom":"2027-01-02T00:00:00Z","validUntil":"2027-01-01T00:00:00Z","sessionPolicy":{"maxConcurrentSessions":-1,"idleLockMinutes":-1,"maxSessionLengthMinutes":5},"enabled":"yes"}""",
            7), Ct), HttpStatusCode.BadRequest, "common.validation.failed");
        Paths(badPatch).ShouldBe(
            ["/displayName", "/enabled", "/login", "/sessionPolicy/idleLockMinutes", "/sessionPolicy/maxConcurrentSessions", "/timeZone", "/validUntil"], ignoreOrder: true);
        fake.Updates.Count.ShouldBe(1);

        // The service's refusals come through (stale version, U4).
        fake.NextUpdate = IdentityErrors.VersionConflict();
        await ProblemTests.ProblemOf(await admin.SendAsync(Patch(Fakes.Alice.Value, """{"enabled":true}""", 3), Ct), HttpStatusCode.PreconditionFailed, "common.version.conflict");

        // Delete: 204, then the service's not found.
        (await admin.DeleteAsync($"/api/v1/users/{Fakes.Alice.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        fake.Deleted.ShouldBe([Fakes.Alice]);
        await ProblemTests.ProblemOf(await admin.DeleteAsync($"/api/v1/users/{Guid.NewGuid()}", Ct), HttpStatusCode.NotFound, "identity.user.not_found");
        fake.Contexts.ShouldAllBe(c => c.Origin == "api" && c.Actor != null);
    }

    [Fact]
    public async Task API_U_059_Password_reset_unlock_MFA_reset_and_lockout()
    {
        var fake = new Fakes();
        await using var host = await StartAsync(fake);
        using var admin = host.ClientFor(admin: true);
        using var user = host.ClientFor(admin: false);
        var alice = Fakes.Alice.Value;

        // Password reset: config.users.edit, password required, mustChange forwarded (default true).
        (await user.PostAsJsonAsync($"/api/v1/users/{alice}/password", new { password = "N3w-Password!" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        Paths(await ProblemTests.ProblemOf(await admin.PostAsJsonAsync($"/api/v1/users/{alice}/password", new { password = "" }, Ct), HttpStatusCode.BadRequest,
            "common.validation.failed")).ShouldBe(["/password"]);
        (await admin.PostAsJsonAsync($"/api/v1/users/{alice}/password", new { password = "N3w-Password!" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await admin.PostAsJsonAsync($"/api/v1/users/{alice}/password", new { password = "Other-Password!", mustChange = false }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        fake.Passwords.ShouldBe([(Fakes.Alice, "N3w-Password!", true), (Fakes.Alice, "Other-Password!", false)]);
        fake.NextPassword = IdentityErrors.PasswordTooShort(12);
        var tooShort = await ProblemTests.ProblemOf(await admin.PostAsJsonAsync($"/api/v1/users/{alice}/password", new { password = "short" }, Ct),
            HttpStatusCode.BadRequest, "common.validation.failed");
        tooShort.GetProperty("errors")[0].GetProperty("code").GetString().ShouldBe("identity.password.too_short");

        // Lockout: config.users.view; zeros when the user never failed.
        (await user.GetAsync($"/api/v1/users/{alice}/lockout", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var none = await Json(await admin.GetAsync($"/api/v1/users/{alice}/lockout", Ct));
        none.GetProperty("lockedUntil").ValueKind.ShouldBe(JsonValueKind.Null);
        none.GetProperty("recentFailures").GetInt32().ShouldBe(0);
        fake.Lockout = new LockoutStatus(DateTimeOffset.Parse("2026-12-19T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), 5, 1);
        var locked = await Json(await admin.GetAsync($"/api/v1/users/{alice}/lockout", Ct));
        locked.GetProperty("lockedUntil").GetDateTimeOffset().ShouldBe(fake.Lockout.LockedUntil!.Value);
        (locked.GetProperty("recentFailures").GetInt32(), locked.GetProperty("lockCount24h").GetInt32()).ShouldBe((5, 1));
        await ProblemTests.ProblemOf(await admin.GetAsync($"/api/v1/users/{Guid.NewGuid()}/lockout", Ct), HttpStatusCode.NotFound, "identity.user.not_found");

        // Unlock and MFA reset: config.users.edit, 204, unknown user 404.
        (await user.PostAsync($"/api/v1/users/{alice}/unlock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsync($"/api/v1/users/{alice}/unlock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        fake.Unlocked.ShouldBe([Fakes.Alice]);
        await ProblemTests.ProblemOf(await admin.PostAsync($"/api/v1/users/{Guid.NewGuid()}/unlock", null, Ct), HttpStatusCode.NotFound, "identity.user.not_found");
        (await user.PostAsync($"/api/v1/users/{alice}/mfa/reset", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsync($"/api/v1/users/{alice}/mfa/reset", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        fake.MfaResets.ShouldBe([Fakes.Alice]);
        await ProblemTests.ProblemOf(await admin.PostAsync($"/api/v1/users/{Guid.NewGuid()}/mfa/reset", null, Ct), HttpStatusCode.NotFound, "identity.user.not_found");
        fake.Contexts.ShouldAllBe(c => c.Origin == "api" && c.Actor != null);
    }

    [Fact]
    public async Task API_U_064_Admin_target_refusals_are_403_and_session_policy_values_of_the_wrong_type_are_field_errors()
    {
        var fake = new Fakes();
        await using var host = await StartAsync(fake);
        using var editor = host.ClientFor(admin: true);
        var alice = Fakes.Alice.Value;

        // U8 (IDN §3): the directory refuses a non-administrator acting on an administrator or break-glass; the API answers 403.
        fake.NextPassword = IdentityErrors.AdminRequired();
        await ProblemTests.ProblemOf(await editor.PostAsJsonAsync($"/api/v1/users/{alice}/password", new { password = "N3w-Password!" }, Ct),
            HttpStatusCode.Forbidden, "identity.user.admin_required");
        fake.NextUpdate = IdentityErrors.AdminRequired();
        await ProblemTests.ProblemOf(await editor.SendAsync(Patch(alice, """{"mfa":"notRequired"}""", 7), Ct), HttpStatusCode.Forbidden,
            "identity.user.admin_required");
        fake.NextDelete = IdentityErrors.AdminRequired();
        await ProblemTests.ProblemOf(await editor.DeleteAsync($"/api/v1/users/{alice}", Ct), HttpStatusCode.Forbidden, "identity.user.admin_required");

        // sessionPolicy: a string, a boolean, null or a fraction is a format error, a missing member is required; never a 500.
        var problem = await ProblemTests.ProblemOf(await editor.SendAsync(Patch(alice,
            """{"sessionPolicy":{"maxConcurrentSessions":"x","idleLockMinutes":true}}""", 7), Ct), HttpStatusCode.BadRequest, "common.validation.failed");
        Codes(problem).ShouldBe(new Dictionary<string, string>
        {
            ["/sessionPolicy/maxConcurrentSessions"] = "common.value.invalid_format",
            ["/sessionPolicy/idleLockMinutes"] = "common.value.invalid_format",
            ["/sessionPolicy/maxSessionLengthMinutes"] = "common.value.required",
        });
        problem = await ProblemTests.ProblemOf(await editor.PostAsJsonAsync("/api/v1/users",
            JsonDocument.Parse("""{"login":"x.y","displayName":"X","sessionPolicy":{"maxConcurrentSessions":null,"idleLockMinutes":1.5,"maxSessionLengthMinutes":"60"}}""").RootElement,
            Ct), HttpStatusCode.BadRequest, "common.validation.failed");
        Codes(problem).Values.ShouldAllBe(code => code == "common.value.invalid_format");
        Codes(problem).Count.ShouldBe(3);
        fake.Updates.ShouldBeEmpty();
        fake.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_060_Sessions_list_all_or_one_user_with_side_and_revoke_with_a_reason()
    {
        var fake = new Fakes();
        await using var host = await StartAsync(fake);
        var me = UserId.New();
        using var client = host.ClientFor(admin: true, user: me);

        // Neither: the caller's; user: that user's; all=true: every user's (the service checks admin.sessions.view).
        var own = (await Json(await client.GetAsync("/api/v1/sessions", Ct))).GetProperty("items");
        own[0].GetProperty("side").GetString().ShouldBe("configuration");
        own[0].GetProperty("clientKind").GetString().ShouldBe("desktop");
        (await client.GetAsync($"/api/v1/sessions?user={Fakes.Alice.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/sessions?all=true", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        fake.Listed.ShouldBe([(me, (UserId?)me), (me, Fakes.Alice), (me, null)]);
        Paths(await ProblemTests.ProblemOf(await client.GetAsync($"/api/v1/sessions?all=true&user={Fakes.Alice.Value}", Ct), HttpStatusCode.BadRequest,
            "common.validation.failed")).ShouldBe(["/query/all"]);
        fake.NextList = IdentityErrors.SessionForbidden();
        (await client.GetAsync("/api/v1/sessions?all=true", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Revoke: the reason goes to the service (and the audit trail); none means "api"; too long is refused.
        var session = Guid.NewGuid();
        (await client.DeleteAsync($"/api/v1/sessions/{session}?reason=Shift%20ended", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/v1/sessions/{session}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        fake.Revoked.ShouldBe([(me, session, "Shift ended"), (me, session, "api")]);
        Paths(await ProblemTests.ProblemOf(await client.DeleteAsync($"/api/v1/sessions/{session}?reason={new string('x', 501)}", Ct), HttpStatusCode.BadRequest,
            "common.validation.failed")).ShouldBe(["/query/reason"]);
        fake.Revoked.Count.ShouldBe(2);
    }

    [Fact]
    public async Task API_U_109_A_script_user_is_made_by_who_may_change_users_and_their_rights_and_has_nothing_to_sign_in_with()
    {
        var fake = new Fakes();
        HashSet<string> held = ["config.users.edit"];
        await using var host = await StartAsync(fake, new HeldPermissions(held));
        using var client = host.ClientFor(admin: false);

        var refused = await ProblemTests.ProblemOf(await client.PostAsJsonAsync("/api/v1/users", new { login = "night-robot", displayName = "Night robot", kind = "script" }, Ct),
            HttpStatusCode.Forbidden, "common.forbidden");
        refused.GetProperty("args").GetProperty("permission").GetString().ShouldBe("config.rights.edit");
        (await client.PostAsJsonAsync("/api/v1/users", new { login = "a.template", displayName = "A template", kind = "template", authSource = "none" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        held.Add("config.rights.edit");
        Paths(await ProblemTests.ProblemOf(await client.PostAsJsonAsync("/api/v1/users",
            new { login = "night-robot", displayName = "Night robot", kind = "script", authSource = "local", password = "Initial-Password-1" }, Ct), HttpStatusCode.BadRequest, "common.validation.failed"))
            .ShouldBe(["/password", "/authSource"], ignoreOrder: true);
        fake.Created.Count.ShouldBe(1);
        (await client.PostAsJsonAsync("/api/v1/users", new { login = "night-robot", displayName = "Night robot", kind = "script" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (fake.Created[^1].User.Kind, fake.Created[^1].Password).ShouldBe((UserKind.Script, null));

        // Nobody becomes one afterwards.
        Paths(await ProblemTests.ProblemOf(await client.SendAsync(Patch(Fakes.Alice.Value, """{"kind":"script"}""", 7), Ct), HttpStatusCode.BadRequest, "common.validation.failed")).ShouldBe(["/kind"]);
    }

    private sealed class HeldPermissions(HashSet<string> held) : IPermissionEvaluator
    {
        public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(held.Contains(permission.Value));

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }

    private static Task<ApiHost> StartAsync(Fakes fake, IPermissionEvaluator? permissions = null) =>
        ApiHost.StartAsync(_ => { }, services: s =>
        {
            s.AddSingleton(Implement<IUserDirectory>(fake.Directory));
            s.AddSingleton(Implement<IMfaService>(fake.Mfa));
            s.AddSingleton(Implement<ILockoutManager>(fake.Lockouts));
            s.AddSingleton(Implement<ISessionManagement>(fake.Sessions));
            if (permissions is not null)
            {
                s.AddSingleton(permissions);
            }
        });

    private static HttpRequestMessage Patch(Guid id, string json, long version)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/users/{id}") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        return request;
    }

    private static Dictionary<string, string> Codes(JsonElement problem) =>
        problem.GetProperty("errors").EnumerateArray().ToDictionary(e => e.GetProperty("path").GetString()!, e => e.GetProperty("code").GetString()!);

    private static List<string?> Paths(JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("path").GetString())];

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private static T Implement<T>(Func<MethodInfo, object?[], object?> handler)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, WorkstationEndpointTests.HandlerProxy>();
        ((WorkstationEndpointTests.HandlerProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    /// <summary>Recording fakes of the identity services behind the endpoints.</summary>
    private sealed class Fakes
    {
        public static readonly UserId Alice = UserId.New();

        private readonly Dictionary<UserId, User> _users = new()
        {
            [Alice] = new User(Alice, "alice.martin", "Alice Martin", "alice@example.test", null, "en", null, UserKind.Person, true, false, AuthSource.Directory,
                "ext-1", "corp-ldap", null, DateTimeOffset.Parse("2027-06-30T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
                new HashSet<ClientKind> { ClientKind.Web, ClientKind.Desktop }, ["w1"], new SessionPolicy(2, TimeSpan.FromMinutes(15), TimeSpan.FromHours(8)),
                MfaPolicy.NotRequired, null, false, null, null, 7),
        };

        public List<(NewUser User, string? Password)> Created { get; } = [];

        public List<(UserId Id, UserUpdate Update, long Version)> Updates { get; } = [];

        public List<UserId> Deleted { get; } = [];

        public List<(UserId Id, string Password, bool MustChange)> Passwords { get; } = [];

        public List<UserId> Unlocked { get; } = [];

        public List<UserId> MfaResets { get; } = [];

        public List<ChangeContext> Contexts { get; } = [];

        public List<(UserId Actor, UserId? ForUser)> Listed { get; } = [];

        public List<(UserId Actor, Guid Session, string Reason)> Revoked { get; } = [];

        public Error? NextUpdate { get; set; }

        public Error? NextPassword { get; set; }

        public Error? NextDelete { get; set; }

        public Error? NextList { get; set; }

        public LockoutStatus? Lockout { get; set; }

        public object? Directory(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case nameof(IUserDirectory.Get):
                    var id = (UserId)args[0]!;
                    return _users.TryGetValue(id, out var found) ? Result.Success(found) : (Result<User>)IdentityErrors.UserNotFound(id);
                case nameof(IUserDirectory.Query):
                    return new Page<User>([.. _users.Values], null);
                case nameof(IUserDirectory.CreateAsync):
                    var created = (NewUser)args[0]!;
                    Created.Add((created, (string?)args[1]));
                    Contexts.Add((ChangeContext)args[2]!);
                    var newId = UserId.New();
                    _users[newId] = _users[Alice] with { Id = newId, Login = created.Login, DisplayName = created.DisplayName, Version = 1 };
                    return Task.FromResult(Result.Success(newId));
                case nameof(IUserDirectory.UpdateAsync):
                    var target = (UserId)args[0]!;
                    Contexts.Add((ChangeContext)args[3]!);
                    if (NextUpdate is { } refusal)
                    {
                        NextUpdate = null;
                        return Task.FromResult(Result.Failure(refusal));
                    }

                    Updates.Add((target, (UserUpdate)args[1]!, (long)args[2]!));
                    _users[target] = _users[target] with { Version = _users[target].Version + 1 };
                    return Task.FromResult(Result.Success());
                case nameof(IUserDirectory.DeleteAsync):
                    var deleted = (UserId)args[0]!;
                    Contexts.Add((ChangeContext)args[1]!);
                    if (NextDelete is { } denied)
                    {
                        NextDelete = null;
                        return Task.FromResult(Result.Failure(denied));
                    }

                    if (!_users.ContainsKey(deleted))
                    {
                        return Task.FromResult(Result.Failure(IdentityErrors.UserNotFound(deleted)));
                    }

                    Deleted.Add(deleted);
                    return Task.FromResult(Result.Success());
                case nameof(IUserDirectory.SetPasswordAsync):
                    Contexts.Add((ChangeContext)args[3]!);
                    if (NextPassword is { } refused)
                    {
                        NextPassword = null;
                        return Task.FromResult(Result.Failure(refused));
                    }

                    Passwords.Add(((UserId)args[0]!, (string)args[1]!, (bool)args[2]!));
                    return Task.FromResult(Result.Success());
                default:
                    throw new NotSupportedException(method.Name);
            }
        }

        public object? Mfa(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case nameof(IMfaService.GetStatusAsync):
                    return Task.FromResult(new MfaStatus(true, [], 8));
                case nameof(IMfaService.ResetAsync):
                    MfaResets.Add((UserId)args[0]!);
                    Contexts.Add((ChangeContext)args[1]!);
                    return Task.FromResult(Result.Success());
                default:
                    throw new NotSupportedException(method.Name);
            }
        }

        public object? Lockouts(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case nameof(ILockoutManager.GetStatusAsync):
                    return Task.FromResult(Lockout);
                case nameof(ILockoutManager.UnlockAsync):
                    Unlocked.Add((UserId)args[0]!);
                    Contexts.Add((ChangeContext)args[1]!);
                    return Task.FromResult(Result.Success());
                default:
                    throw new NotSupportedException(method.Name);
            }
        }

        public object? Sessions(MethodInfo method, object?[] args)
        {
            switch (method.Name)
            {
                case nameof(ISessionManagement.ListAsync):
                    if (NextList is { } refusal)
                    {
                        NextList = null;
                        return Task.FromResult<Result<IReadOnlyList<Session>>>(refusal);
                    }

                    var actor = (UserId)args[0]!;
                    Listed.Add((actor, (UserId?)args[1]));
                    var now = DateTimeOffset.Parse("2026-12-19T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
                    IReadOnlyList<Session> list =
                    [
                        new Session(SessionId.New(), actor, ClientKind.Desktop, "inst-1", "w1", "10.0.0.5", null, null, now, now, now.AddDays(1), null, null,
                            Side: SessionSide.Configuration),
                    ];
                    return Task.FromResult(Result.Success(list));
                case nameof(ISessionManagement.RevokeAsync):
                    Revoked.Add(((UserId)args[0]!, ((SessionId)args[1]!).Value, (string)args[2]!));
                    return Task.FromResult(Result.Success());
                default:
                    throw new NotSupportedException(method.Name);
            }
        }
    }
}
