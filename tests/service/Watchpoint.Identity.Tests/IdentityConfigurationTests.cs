using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal;
using Watchpoint.Identity.Internal.Configuration;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Tests;

/// <summary>Users and providers as published configuration (spec IDN §4.1): the rules on the state after the whole change set, and the writes in the publish transaction.</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class IdentityConfigurationTests : IDisposable
{
    private const string Password = "ValidPassword123!";
    private static readonly ChangeContext _system = new(null, "test");
    private readonly TestIdentityHarness _h = new(mfaOptions: new MfaOptions(MfaRequirement.None));
    private readonly UserWriteGate _gate = new();
    private readonly UserDirectory _directory;
    private readonly IdentityConfiguration _config;
    private readonly List<UserChangedEventArgs> _changes = [];

    public IdentityConfigurationTests()
    {
        _directory = new UserDirectory(_h.DbFactory, _h.SessionRegistry, _h.PasswordPolicy, _h.FastHasher, _h.Clock, _h.LockoutService, null, _h.Auditor, cache: _h.UserCache, gate: _gate);
        _config = new IdentityConfiguration(_h.DbFactory, _h.UserCache, _directory, _h.Providers, _h.SessionRegistry, _gate, _h.Clock, _h.Auditor);
        _directory.Changed += (_, e) => _changes.Add(e);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _gate.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task IDN_U_149_A_published_local_account_has_no_password_and_a_restored_one_loses_its_own()
    {
        var admin = await AdminAsync("admin");
        var id = UserId.New();
        var create = Create(id, new NewUser(" New.User ", "New User", Email: " ", MustChangePassword: true));

        // Known before the publish: the account will have no password.
        var preview = await _config.CheckAsync([create], admin, Ct);
        preview.ShouldHaveSingleItem().Warning.ShouldBeTrue();
        preview[0].Error.Code.Value.ShouldBe("identity.user.no_password");
        preview[0].Error.Args["login"].ShouldBe("New.User");
        preview[0].Change.ShouldBeSameAs(create);

        (await PublishAsync(admin, create)).IsSuccess.ShouldBeTrue();
        var user = _directory.Get(id).Value;
        (user.Login, user.Email, user.MustChangePassword, user.PasswordChangedAt).ShouldBe(("New.User", null, false, null));
        (await SignInAsync("New.User")).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");

        // An administrator sets one, and the account works; the version of its configuration stays the same.
        var version = _config.VersionOf(user);
        (await _directory.SetPasswordAsync(id, Password, false, new ChangeContext(admin, "test"), Ct)).IsSuccess.ShouldBeTrue();
        (await SignInAsync("New.User")).IsSuccess.ShouldBeTrue();
        user = _directory.Get(id).Value;
        user.LastSignInAt.ShouldNotBeNull();
        user.Version.ShouldBeGreaterThan(1);
        _config.VersionOf(user).ShouldBe(version);
        (await _config.CheckAsync([Update(user, u => u with { Notes = "x" })], admin, Ct)).ShouldBeEmpty("it has a password now");

        // Deleted: the sessions end. Restored under the same id: no password, no session.
        (await PublishAsync(admin, new IdentityChange.DeleteUser(id, version))).IsSuccess.ShouldBeTrue();
        _h.SessionRegistry.ListActive(new SessionQuery(UserId: id)).ShouldBeEmpty();
        _directory.Get(id).IsSuccess.ShouldBeFalse();
        (await PublishAsync(admin, create)).IsSuccess.ShouldBeTrue();
        _directory.Get(id).Value.LastSignInAt.ShouldBeNull();
        await _h.UserCache.RefreshAsync(Ct);
        _directory.Get(id).Value.Login.ShouldBe("New.User", "restored, also for the refresh of this and every other node");
        await using var db = await _h.DbFactory.CreateDbContextAsync(Ct);
        (await db.Users.SingleAsync(u => u.Id == id, Ct)).PasswordHash.ShouldBeNull();
        (await SignInAsync("New.User")).IsSuccess.ShouldBeFalse();
        _changes.Where(c => c.UserId == id).Select(c => c.ChangeType).ShouldBe(["Created", "PasswordReset", "Deleted", "Created"]);
        _h.Audit.Of("identity.userCreated").Count(r => r.Subject == id).ShouldBe(2);
    }

    [Fact]
    public async Task IDN_U_204_A_script_user_never_becomes_an_administrator()
    {
        const string code = IdentityErrors.ScriptAdministratorCode;
        var admin = await AdminAsync("admin");
        var context = new ChangeContext(admin, "test");
        void Refused(Error error) => error.FieldErrors.ShouldHaveSingleItem().Code.Value.ShouldBe(code);

        // Directly, also by an administrator and by the system.
        Refused((await _directory.CreateAsync(new NewUser("robot", "Robot", Kind: UserKind.Script, Administrator: true), null, context, Ct)).Error);
        Refused((await _directory.CreateAsync(new NewUser("robot", "Robot", Kind: UserKind.Script, Administrator: true), null, new ChangeContext(null, "test"), Ct)).Error);
        var robot = (await _directory.CreateAsync(new NewUser("robot", "Robot", Kind: UserKind.Script), null, context, Ct)).Value;
        Refused((await _directory.UpdateAsync(robot, new UserUpdate(Administrator: true), _directory.Get(robot).Value.Version, context, Ct)).Error);
        var boss = await AdminAsync("boss");
        Refused((await _directory.UpdateAsync(boss, new UserUpdate(Kind: UserKind.Script), _directory.Get(boss).Value.Version, context, Ct)).Error);

        // By a draft: a new one, one there is, and an administrator who would become one.
        (await ErrorsAsync(admin, Create(UserId.New(), new NewUser("other", "Other", Kind: UserKind.Script, Administrator: true)))).ShouldBe([code]);
        (await ErrorsAsync(admin, Update(robot, u => u with { Administrator = true }))).ShouldBe([code]);
        (await ErrorsAsync(admin, Update(boss, u => u with { Kind = UserKind.Script }))).ShouldBe([code]);
        (await PublishAsync(admin, Update(robot, u => u with { Administrator = true }))).IsSuccess.ShouldBeFalse();
        _directory.Get(robot).Value.Administrator.ShouldBeFalse();
        (await ErrorsAsync(admin, Update(robot, u => u with { DisplayName = "Robot 2" }))).ShouldBeEmpty();
    }

    [Fact]
    public async Task IDN_U_206_A_federation_identity_never_signs_in_and_never_becomes_an_administrator()
    {
        const string password = "ValidPassword123!";
        const string code = IdentityErrors.ScriptAdministratorCode;
        var admin = await AdminAsync("admin");
        var context = new ChangeContext(admin, "test");
        void Refused(Error error) => error.FieldErrors.ShouldHaveSingleItem().Code.Value.ShouldBe(code);

        Refused((await _directory.CreateAsync(new NewUser("link", "HQ", Kind: UserKind.Federation, Administrator: true), null, context, Ct)).Error);
        var link = (await _directory.CreateAsync(new NewUser("link", "HQ", Kind: UserKind.Federation), password, context, Ct)).Value;
        _directory.Get(link).Value.AuthSource.ShouldBe(AuthSource.None);
        Refused((await _directory.UpdateAsync(link, new UserUpdate(Administrator: true), _directory.Get(link).Value.Version, context, Ct)).Error);
        (await ErrorsAsync(admin, Update(link, u => u with { Administrator = true }))).ShouldBe([code]);

        // As if the row had been written by hand: a local account with a password that is right.
        (await _directory.CreateAsync(new NewUser("person", "Person"), password, context, Ct)).IsSuccess.ShouldBeTrue();
        await using (var db = await _h.DbFactory.CreateDbContextAsync(Ct))
        {
            var hash = (await db.Users.SingleAsync(u => u.LoginNorm == "person", Ct)).PasswordHash;
            var row = await db.Users.AsTracking().SingleAsync(u => u.Id == link, Ct);
            (row.AuthSource, row.PasswordHash) = (nameof(AuthSource.Local), hash);
            await db.SaveChangesAsync(Ct);
        }

        await _h.UserCache.RefreshAsync(Ct);
        var client = new ClientContext(ClientKind.Desktop, "inst1");
        (await _h.CreateAuthService().SignInLocalAsync(new SignInRequest("person", password, client), Ct)).IsSuccess.ShouldBeTrue();
        (await _h.CreateAuthService().SignInLocalAsync(new SignInRequest("link", password, client), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
    }

    [Fact]
    public async Task IDN_U_150_The_last_administrator_is_judged_on_all_the_changes_together()
    {
        var one = await AdminAsync("one");
        var two = await AdminAsync("two");
        var demoteOne = Update(one, u => u with { Administrator = false });
        var demoteTwo = Update(two, u => u with { Enabled = false });

        // Each alone is fine; the two together are not, for anybody.
        (await ErrorsAsync(null, demoteOne)).ShouldBeEmpty();
        (await ErrorsAsync(null, demoteTwo)).ShouldBeEmpty();
        var together = (await _config.CheckAsync([demoteOne, demoteTwo], null, Ct)).ShouldHaveSingleItem();
        together.Change.ShouldBeNull();
        together.Error.Code.Value.ShouldBe("identity.user.last_administrator");
        (await PublishAsync(null, demoteOne, demoteTwo)).Error.Code.Value.ShouldBe("identity.user.last_administrator");
        (await ErrorsAsync(null, demoteOne, new IdentityChange.DeleteUser(two, VersionOf(two)))).ShouldBe(["identity.user.last_administrator"]);
        (await ErrorsAsync(null, demoteOne, Update(two, u => u with { ValidUntil = _h.Clock.GetUtcNow().AddDays(-1) }))).ShouldBe(["identity.user.last_administrator"]);

        // A new administrator in the same publish cannot sign in yet, so it does not count.
        var three = Create(UserId.New(), new NewUser("three", "Three", Administrator: true));
        (await ErrorsAsync(null, demoteOne, demoteTwo, three)).ShouldBe(["identity.user.last_administrator"]);
        (await ErrorsAsync(null, demoteOne, three)).ShouldBeEmpty();

        // The one who stays has to be able to sign in: an account moved to a provider that is not there cannot.
        (await ErrorsAsync(null, demoteOne, Update(two, u => u with { AuthSource = AuthSource.None }))).ShouldBe(["identity.user.last_administrator"]);
        _directory.Get(one).Value.Administrator.ShouldBeTrue();
        _directory.Get(two).Value.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_151_The_publisher_is_held_to_U4_U5_U8_and_U9()
    {
        var admin = await AdminAsync("admin");
        var other = await AdminAsync("other");
        var editor = await UserAsync("editor");
        var guard = await UserAsync("guard");
        var gone = await UserAsync("gone");
        (await _directory.DeleteAsync(gone, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await _directory.CreateAsync(new NewUser("breakglass", "Emergency", Kind: UserKind.BreakGlass), Password, _system, Ct)).IsSuccess.ShouldBeTrue();
        var emergency = _directory.FindByLogin("breakglass").Value.Id;
        var provider = (await _h.Providers.CreateAsync(Oidc(), null, _system, Ct)).Value;
        const string Required = "identity.user.admin_required";

        // What an editor who is no administrator may publish: ordinary accounts.
        (await ErrorsAsync(editor, Create(UserId.New(), new NewUser("fresh", "Fresh")), Update(guard, u => u with { DisplayName = "Guard 2", Enabled = false }))).ShouldBeEmpty();

        // U5, U8, U9, and an account brought back with the rights stored for it.
        foreach (IdentityChange change in new IdentityChange[]
        {
            Create(UserId.New(), new NewUser("boss", "Boss", Administrator: true)), Update(guard, u => u with { Administrator = true }),
            Update(admin, u => u with { DisplayName = "Renamed" }), new IdentityChange.DeleteUser(admin, VersionOf(admin)),
            Update(guard, u => u with { AuthSource = AuthSource.Oidc, ExternalProvider = provider.Id.ToString() }), Update(guard, u => u with { ExternalId = "mine" }),
            Create(gone, new NewUser("gone", "Back again")),
            new IdentityChange.SaveProvider(Guid.NewGuid(), Oidc(), false, null), new IdentityChange.DeleteProvider(provider.Id, provider.Version),
        })
        {
            (await ErrorsAsync(editor, change)).ShouldBe([Required], change.ToString());
            (await ErrorsAsync(admin, change)).ShouldNotContain(Required, change.ToString());
            (await PublishAsync(editor, change)).Error.Code.Value.ShouldBe(Required);
        }

        // Refused attempts are recorded, and nothing was written.
        _h.Audit.Records.Count(r => r.Outcome == IdentityAuditOutcome.Denied && r.Actor == editor).ShouldBe(9);
        _directory.Get(guard).Value.Administrator.ShouldBeFalse();
        _directory.Get(gone).IsSuccess.ShouldBeFalse();

        // U4: nobody changes their own privileges, administrators included. A disabled administrator is none.
        (await ErrorsAsync(admin, Update(admin, u => u with { Administrator = false }))).ShouldBe(["identity.user.self_change_forbidden"]);
        (await ErrorsAsync(admin, Update(admin, u => u with { DisplayName = "Me" }))).ShouldBeEmpty();
        (await PublishAsync(admin, Update(other, u => u with { Enabled = false }))).IsSuccess.ShouldBeTrue();
        (await ErrorsAsync(other, Update(admin, u => u with { DisplayName = "Renamed" }))).ShouldBe([Required]);
        (await ErrorsAsync(default(UserId), Update(admin, u => u with { DisplayName = "Renamed" }))).ShouldBe([Required], "an unknown user");

        // The emergency account is not published, by anybody.
        foreach (IdentityChange change in new IdentityChange[]
        {
            Update(emergency, u => u with { DisplayName = "X" }), new IdentityChange.DeleteUser(emergency, VersionOf(emergency)),
            Create(UserId.New(), new NewUser("BreakGlass", "Second")), Create(UserId.New(), new NewUser("second", "Second", Kind: UserKind.BreakGlass)),
        })
        {
            (await ErrorsAsync(admin, change)).ShouldBe(["identity.breakglass.invalid"], change.ToString());
        }
    }

    [Fact]
    public async Task IDN_U_152_Values_logins_and_versions_are_checked()
    {
        var admin = await AdminAsync("admin");
        var guard = await UserAsync("guard");
        var gone = await UserAsync("gone");
        (await _directory.DeleteAsync(gone, _system, Ct)).IsSuccess.ShouldBeTrue();

        (await FieldsAsync(Create(UserId.New(), new NewUser("GUARD", "Again")))).ShouldBe(["/login:identity.user.login_taken"]);
        (await FieldsAsync(Create(UserId.New(), new NewUser("gone", "Too early")))).ShouldBe(["/login:identity.user.login_taken"]);
        (await FieldsAsync(Create(UserId.New(), new NewUser("a b", "")))).ShouldBe(["/login:identity.user.login_invalid", "/displayName:common.value.required"]);
        (await FieldsAsync(Create(UserId.New(), new NewUser("twin", "One")), Create(UserId.New(), new NewUser("Twin", "Two")))).ShouldBe(["/login:identity.user.login_taken", "/login:identity.user.login_taken"]);
        (await FieldsAsync(Update(guard, u => u with { Login = "guard2" }))).ShouldBe(["/login:common.value.not_allowed"]);
        (await FieldsAsync(Update(guard, u => u with { AuthSource = AuthSource.Directory }))).ShouldBe(["/externalProvider:common.value.required"]);
        (await FieldsAsync(Update(guard, u => u with { AuthSource = AuthSource.Oidc, ExternalProvider = Guid.NewGuid().ToString() }))).ShouldBe(["/externalProvider:identity.provider.not_found"]);
        var now = _h.Clock.GetUtcNow();
        (await FieldsAsync(Update(guard, u => u with { TimeZone = "Mars/Base", ValidFrom = now, ValidUntil = now.AddDays(-1), SessionPolicy = new SessionPolicy(-1, TimeSpan.FromSeconds(30), TimeSpan.Zero) })))
            .ShouldBe(["/timeZone:common.value.not_allowed", "/validUntil:common.value.out_of_range", "/sessionPolicy/maxConcurrentSessions:common.value.out_of_range",
                "/sessionPolicy/idleLockMinutes:common.value.out_of_range", "/sessionPolicy/maxSessionLengthMinutes:common.value.out_of_range"]);
        // Zero is said on purpose: the screen of this account never locks.
        (await FieldsAsync(Update(guard, u => u with { SessionPolicy = SessionPolicy.Default with { IdleLock = TimeSpan.Zero } }))).ShouldBeEmpty();

        // A template never signs in (U2): its authentication is none, whatever the document says.
        var template = UserId.New();
        (await PublishAsync(admin, Create(template, new NewUser("template", "Template", Kind: UserKind.Template)))).IsSuccess.ShouldBeTrue();
        _directory.Get(template).Value.AuthSource.ShouldBe(AuthSource.None);

        // The version is the content's: a publish on an older one is refused, also when the check of the draft was before.
        var stale = Update(guard, u => u with { DisplayName = "Mine" });
        (await PublishAsync(admin, Update(guard, u => u with { DisplayName = "Theirs", ValidFrom = now.AddTicks(7) }))).IsSuccess.ShouldBeTrue();
        (await ErrorsAsync(admin, stale)).ShouldBeEmpty();
        (await PublishAsync(admin, stale)).Error.Code.Value.ShouldBe("common.version.conflict");
        (await PublishAsync(admin, Create(guard, new NewUser("guard3", "Taken id")))).Error.Code.Value.ShouldBe("common.version.conflict");
        _directory.Get(guard).Value.DisplayName.ShouldBe("Theirs");
    }

    [Fact]
    public async Task IDN_U_153_Sessions_end_after_the_commit_and_direct_changes_wait_for_a_publish()
    {
        var admin = await AdminAsync("admin");
        var second = await AdminAsync("second");
        var guard = await UserAsync("guard");
        (await SignInAsync("second")).IsSuccess.ShouldBeTrue();
        (await SignInAsync("guard")).IsSuccess.ShouldBeTrue();

        // Prepared, not committed: sessions go on, and the last administrator cannot be removed behind the publish's back.
        await using var connection = new SqliteConnection(ConnectionString());
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var batch = (await _config.PrepareAsync([Update(second, u => u with { Administrator = false }), Update(guard, u => u with { Enabled = false })],
            new ChangeContext(admin, "publish:1"), NoSecret, connection, transaction, Ct)).Value;
        batch.Users[second].Administrator.ShouldBeFalse();
        _h.SessionRegistry.ListActive(new SessionQuery()).Count.ShouldBe(2);
        var direct = _directory.DeleteAsync(admin, _system, Ct);
        direct.IsCompleted.ShouldBeFalse();

        await transaction.CommitAsync(Ct);
        await batch.CompleteAsync();
        (await direct).Error.Code.Value.ShouldBe("identity.user.last_administrator");
        _h.SessionRegistry.ListActive(new SessionQuery()).ShouldBeEmpty();
        _h.Audit.Of("identity.userUpdated").Single(r => r.Subject == second).Severity.ShouldBe(IdentityAuditSeverity.Sensitive);

        // Rolled back: nothing changed, and direct changes go on.
        await using var undone = await connection.BeginTransactionAsync(Ct);
        batch = (await _config.PrepareAsync([Update(guard, u => u with { Enabled = true })], new ChangeContext(admin, "publish:2"), NoSecret, connection, undone, Ct)).Value;
        await undone.RollbackAsync(Ct);
        await batch.AbortAsync();
        _directory.Get(guard).Value.Enabled.ShouldBeFalse();
        (await _directory.DeleteAsync(guard, _system, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_154_Provider_secrets_are_exchanged_at_the_commit_and_never_named()
    {
        var admin = await AdminAsync("admin");
        var id = Guid.NewGuid();
        var confidential = Oidc() with { Oidc = Oidc().Oidc! with { ConfidentialClient = true } };

        (await FieldsAsync(new IdentityChange.SaveProvider(id, confidential, false, null))).ShouldBe(["/secret:common.value.required"]);
        (await FieldsAsync(new IdentityChange.SaveProvider(id, Oidc(), true, null))).ShouldBe(["/secret:common.value.not_allowed"]);
        var created = (await PublishAsync(admin, "first-secret", new IdentityChange.SaveProvider(id, confidential, true, null))).Value.Providers[id];
        (created.HasSecret, created.Version).ShouldBe((true, 1));
        Secret(id).ShouldBe("first-secret");

        // It stays with the address and the client it was stored for (§8.1).
        (await FieldsAsync(new IdentityChange.SaveProvider(id, confidential with { Oidc = confidential.Oidc! with { ClientId = "another" } }, false, 1))).ShouldBe(["/secret:common.value.required"]);

        // Kept when none comes, exchanged when one does; a refused or rolled back publish leaves the one in use.
        var kept = (await PublishAsync(admin, new IdentityChange.SaveProvider(id, confidential with { Name = "Renamed" }, false, 1))).Value.Providers[id];
        Secret(id).ShouldBe("first-secret");
        (await PublishAsync(admin, "second-secret", new IdentityChange.SaveProvider(id, confidential, true, kept.Version), new IdentityChange.DeleteUser(UserId.New(), 1))).IsSuccess.ShouldBeFalse();
        (await PublishAsync(admin, "second-secret", commit: false, new IdentityChange.SaveProvider(id, confidential, true, kept.Version))).IsSuccess.ShouldBeTrue();
        Secret(id).ShouldBe("first-secret");
        var exchanged = (await PublishAsync(admin, "second-secret", new IdentityChange.SaveProvider(id, confidential, true, kept.Version))).Value.Providers[id];
        Secret(id).ShouldBe("second-secret");

        // The administrator who signs in through it is the last one: disabling or deleting it locks everybody out.
        (await PublishAsync(null, Update(admin, u => u with { AuthSource = AuthSource.Oidc, ExternalProvider = id.ToString("D").ToUpperInvariant() }))).IsSuccess.ShouldBeTrue();
        var disable = new IdentityChange.SaveProvider(id, confidential with { Enabled = false }, false, exchanged.Version);
        var findings = await _config.CheckAsync([disable], admin, Ct);
        findings.Select(f => f.Error.Code.Value).ShouldBe(["identity.provider.users_affected", "identity.user.last_administrator"]);
        findings[0].Error.Args["count"].ShouldBe(1);
        (await ErrorsAsync(admin, new IdentityChange.DeleteProvider(id, exchanged.Version))).ShouldBe(["identity.user.last_administrator"]);

        // A public client needs no secret: it goes with the change, and with a deleted provider.
        var open = (await PublishAsync(admin, new IdentityChange.SaveProvider(id, Oidc(), false, exchanged.Version))).Value.Providers[id];
        open.HasSecret.ShouldBeFalse();
        _h.Vault.Count.ShouldBe(0);
        await AdminAsync("local");
        (await PublishAsync(admin, new IdentityChange.DeleteProvider(id, open.Version))).IsSuccess.ShouldBeTrue();
        (await _h.Providers.ListAsync(Ct)).ShouldBeEmpty();

        _h.Audit.Of("identity.providerChanged").Count().ShouldBe(5);
        _h.Audit.Records.SelectMany(r => r.Details.Values).ShouldNotContain(v => v != null && v.Contains("-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IDN_U_180_The_provider_of_the_last_administrator_is_neither_disabled_nor_deleted()
    {
        var confidential = Oidc() with { Oidc = Oidc().Oidc! with { ConfidentialClient = true } };
        var provider = (await _h.Providers.CreateAsync(confidential, "in-use", _system, Ct)).Value;
        var admin = await AdminAsync("admin");
        await MoveAsync(admin, provider.Id);

        (await _h.Providers.UpdateAsync(provider.Id, confidential with { Enabled = false }, "new", provider.Version, _system, Ct)).Error.Code.Value.ShouldBe("identity.user.last_administrator");
        (await _h.Providers.DeleteAsync(provider.Id, _system, Ct)).Error.Code.Value.ShouldBe("identity.user.last_administrator");
        var live = (await _h.Providers.GetAsync(provider.Id, Ct)).Value;
        (live.Enabled, live.Version).ShouldBe((true, provider.Version));
        Secret(provider.Id).ShouldBe("in-use");

        // Other changes go through, and so do these two once another administrator can sign in.
        live = (await _h.Providers.UpdateAsync(provider.Id, confidential with { Name = "Renamed" }, null, live.Version, _system, Ct)).Value;
        var locked = await AdminAsync("disabled");
        (await _directory.UpdateAsync(locked, new UserUpdate(Enabled: false), _directory.Get(locked).Value.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Providers.DeleteAsync(provider.Id, _system, Ct)).IsSuccess.ShouldBeFalse("a disabled administrator does not count");
        await AdminAsync("local");
        live = (await _h.Providers.UpdateAsync(provider.Id, confidential with { Enabled = false }, null, live.Version, _system, Ct)).Value;
        live.Enabled.ShouldBeFalse();
        (await _h.Providers.DeleteAsync(provider.Id, _system, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_181_A_direct_change_of_a_user_counts_only_administrators_who_can_sign_in()
    {
        var provider = (await _h.Providers.CreateAsync(Oidc(), null, _system, Ct)).Value;
        var admin = await AdminAsync("admin");
        var other = await AdminAsync("other");
        await MoveAsync(other, provider.Id);
        provider = (await _h.Providers.UpdateAsync(provider.Id, Oidc() with { Enabled = false }, null, provider.Version, _system, Ct)).Value;
        async Task<string?> TryAsync(UserUpdate update)
        {
            var result = await _directory.UpdateAsync(admin, update, _directory.Get(admin).Value.Version, _system, Ct);
            return result.IsSuccess ? null : result.Error.Code.Value;
        }

        // The other administrator is there, but their provider is disabled.
        const string Last = "identity.user.last_administrator";
        (await TryAsync(new UserUpdate(Enabled: false))).ShouldBe(Last);
        (await TryAsync(new UserUpdate(Administrator: false))).ShouldBe(Last);
        (await TryAsync(new UserUpdate(ValidUntil: _h.Clock.GetUtcNow().AddDays(-1)))).ShouldBe(Last);
        (await TryAsync(new UserUpdate(AuthSource: AuthSource.Oidc, ExternalProvider: provider.Id.ToString()))).ShouldBe(Last);
        (await TryAsync(new UserUpdate(AuthSource: AuthSource.None))).ShouldBe(Last);
        (await _directory.DeleteAsync(admin, _system, Ct)).Error.Code.Value.ShouldBe(Last);
        (await TryAsync(new UserUpdate(DisplayName: "Still here"))).ShouldBeNull();

        // Enabled again, the other one counts.
        (await _h.Providers.UpdateAsync(provider.Id, Oidc(), null, provider.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await TryAsync(new UserUpdate(AuthSource: AuthSource.None))).ShouldBeNull();

        // Nobody can sign in once the provider is gone behind the rules' back: such a site can still be repaired.
        await using (var db = await _h.DbFactory.CreateDbContextAsync(Ct))
        {
            await db.IdentityProviders.ExecuteDeleteAsync(Ct);
        }

        (await TryAsync(new UserUpdate(AuthSource: AuthSource.Local))).ShouldBeNull();
        (await _directory.SetPasswordAsync(admin, Password, false, _system, Ct)).Error.FieldErrors.Single().Code.Value.ShouldBe("identity.password.reused");
        (await _directory.SetPasswordAsync(admin, "Another" + Password, false, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await _directory.DeleteAsync(other, _system, Ct)).IsSuccess.ShouldBeTrue();
    }

    private async Task MoveAsync(UserId user, Guid provider) =>
        (await _directory.UpdateAsync(user, new UserUpdate(AuthSource: AuthSource.Oidc, ExternalProvider: provider.ToString()), _directory.Get(user).Value.Version, _system, Ct)).IsSuccess.ShouldBeTrue();

    private static IdentityProviderDraft Oidc() => new("Site SSO", IdentityProviderKind.Oidc, Oidc: new OidcProviderSettings("https://idp.example", "watchpoint"));

    private static IdentityChange.SaveUser Create(UserId id, NewUser user) => new(id, user, null);

    private static Task<Result<string>> NoSecret(Guid provider, CancellationToken ct) => throw new InvalidOperationException("No secret is expected.");

    private IdentityChange.SaveUser Update(UserId id, Func<NewUser, NewUser> change) => Update(_directory.Get(id).Value, change);

    private IdentityChange.SaveUser Update(User u, Func<NewUser, NewUser> change) => new(u.Id, change(new NewUser(u.Login, u.DisplayName, u.Email, u.Phone, u.Language, u.TimeZone, u.Kind, u.Enabled,
        u.Administrator, u.AuthSource, u.ExternalId, u.ExternalProvider, u.ValidFrom, u.ValidUntil, u.AllowedClients, u.AllowedWorkstations, u.SessionPolicy, u.Mfa, Notes: u.Notes)), _config.VersionOf(u));

    private long VersionOf(UserId id) => _config.VersionOf(_directory.Get(id).Value);

    private async Task<UserId> AdminAsync(string login) => (await _directory.CreateAsync(new NewUser(login, login, Administrator: true), Password, _system, Ct)).Value;

    private async Task<UserId> UserAsync(string login) => (await _directory.CreateAsync(new NewUser(login, login), Password, _system, Ct)).Value;

    private async Task<Result<SessionId>> SignInAsync(string login) =>
        (await _h.CreateAuthService().SignInLocalAsync(new SignInRequest(login, Password, new ClientContext(ClientKind.Web, login)), Ct)).TryGetValue(out var outcome, out var error)
            ? outcome.ShouldBeOfType<SignInOutcome.Signed>().Tokens.Session
            : error;

    private async Task<List<string>> ErrorsAsync(UserId? actor, params IdentityChange[] changes) =>
        [.. (await _config.CheckAsync(changes, actor, Ct)).Where(f => !f.Warning).Select(f => f.Error.Code.Value)];

    private async Task<List<string>> FieldsAsync(params IdentityChange[] changes) =>
        [.. (await _config.CheckAsync(changes, null, Ct)).Where(f => !f.Warning).Select(f => f.Path + ":" + f.Error.Code.Value)];

    private string Secret(Guid provider) => System.Text.Encoding.UTF8.GetString(_h.Vault.All.Single(s => s.Owner.EntityId == provider).Value);

    private string ConnectionString()
    {
        using var db = _h.DbFactory.CreateDbContext();
        return db.Database.GetConnectionString()!;
    }

    private Task<Result<IPreparedIdentityBatch>> PublishAsync(UserId? actor, params IdentityChange[] changes) => PublishAsync(actor, null, true, changes);

    private Task<Result<IPreparedIdentityBatch>> PublishAsync(UserId? actor, string secret, params IdentityChange[] changes) => PublishAsync(actor, secret, true, changes);

    private async Task<Result<IPreparedIdentityBatch>> PublishAsync(UserId? actor, string? secret, bool commit, params IdentityChange[] changes)
    {
        await using var connection = new SqliteConnection(ConnectionString());
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var result = await _config.PrepareAsync(changes, new ChangeContext(actor, "publish:test"), secret is null ? NoSecret : (_, _) => Task.FromResult<Result<string>>(secret), connection, transaction, Ct);
        if (!result.TryGetValue(out var batch, out _) || !commit)
        {
            await transaction.RollbackAsync(Ct);
            await (batch?.AbortAsync() ?? Task.CompletedTask);
            return result;
        }

        await transaction.CommitAsync(Ct);
        await batch.CompleteAsync();
        return result;
    }
}
