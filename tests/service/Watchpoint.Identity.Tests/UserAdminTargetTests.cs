using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Tests;

/// <summary>
/// U8 (spec IDN §3): an administrator or break-glass account is changed, deleted or given a password only by an enabled
/// administrator, IDN-U-144; U9: another user's password and authentication source too, IDN-U-145.
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class UserAdminTargetTests : IDisposable
{
    private const string Password = "ValidPassword123!";
    private const string BreakGlassPassword = "Sealed-Envelope-Password-7731!";
    private static readonly ChangeContext _system = new(null, "test");
    private readonly TestIdentityHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One change per sensitive field group of a user.</summary>
    public static TheoryData<string, UserUpdate> FieldGroups => new()
    {
        { "identity", new UserUpdate(DisplayName: "Taken Over", Email: "attacker@example.test", Notes: "mine now") },
        { "status", new UserUpdate(Enabled: false) },
        { "validity", new UserUpdate(ValidUntil: DateTimeOffset.UtcNow.AddYears(5), Clear: UserClearFields.ValidFrom) },
        { "authentication", new UserUpdate(AuthSource: AuthSource.Oidc, ExternalId: "attacker", ExternalProvider: "evil-idp") },
        { "mfa", new UserUpdate(Mfa: MfaPolicy.NotRequired) },
        { "access", new UserUpdate(AllowedClients: new HashSet<ClientKind> { ClientKind.Api }, AllowedWorkstations: ["w-attacker"],
            SessionPolicy: new SessionPolicy(9, TimeSpan.FromHours(8), TimeSpan.FromDays(7))) },
    };

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task IDN_U_144_A_non_administrator_cannot_set_the_password_of_an_administrator_or_break_glass()
    {
        var (_, editor) = await PeopleAsync();
        var admin = await CreateAsync("other.admin", administrator: true);
        var breakGlass = await BreakGlassAsync();
        var ctx = new ChangeContext(editor, "test");

        foreach (var target in new[] { admin, breakGlass })
        {
            var before = _h.UserDirectory.Get(target).Value.Version;
            (await _h.UserDirectory.SetPasswordAsync(target, "Attacker-Password-99!", mustChange: false, ctx, Ct)).Error.Code.Value
                .ShouldBe("identity.user.admin_required");
            _h.UserDirectory.Get(target).Value.Version.ShouldBe(before, "nothing was written");
            _h.Audit.Of("identity.passwordReset").ShouldContain(r => r.Outcome == IdentityAuditOutcome.Denied && r.Actor == editor && r.Subject == target);
        }
    }

    [Theory]
    [MemberData(nameof(FieldGroups))]
    public async Task IDN_U_144_A_non_administrator_cannot_change_an_administrator_or_break_glass(string group, UserUpdate update)
    {
        var (_, editor) = await PeopleAsync();
        var admin = await CreateAsync("other.admin", administrator: true);
        var breakGlass = await BreakGlassAsync();

        foreach (var target in new[] { admin, breakGlass })
        {
            var user = _h.UserDirectory.Get(target).Value;
            (await _h.UserDirectory.UpdateAsync(target, update, user.Version, new ChangeContext(editor, "test"), Ct)).Error.Code.Value
                .ShouldBe("identity.user.admin_required", group);
            _h.UserDirectory.Get(target).Value.Version.ShouldBe(user.Version, group);
            _h.Audit.Of("identity.userUpdated").ShouldContain(r => r.Outcome == IdentityAuditOutcome.Denied && r.Actor == editor && r.Subject == target);
        }
    }

    [Fact]
    public async Task IDN_U_144_A_non_administrator_cannot_delete_an_administrator_or_break_glass()
    {
        var (_, editor) = await PeopleAsync();
        var admin = await CreateAsync("other.admin", administrator: true);
        var breakGlass = await BreakGlassAsync();

        foreach (var target in new[] { admin, breakGlass })
        {
            (await _h.UserDirectory.DeleteAsync(target, new ChangeContext(editor, "test"), Ct)).Error.Code.Value.ShouldBe("identity.user.admin_required");
            _h.UserDirectory.Get(target).IsSuccess.ShouldBeTrue("still there");
            _h.Audit.Of("identity.userDeleted").ShouldContain(r => r.Outcome == IdentityAuditOutcome.Denied && r.Actor == editor && r.Subject == target);
        }
    }

    [Fact]
    public async Task IDN_U_144_A_disabled_administrator_is_not_an_administrator_for_U8()
    {
        var (_, _) = await PeopleAsync();
        var target = await CreateAsync("other.admin", administrator: true);
        var disabled = await CreateAsync("disabled.admin", administrator: true);
        var user = _h.UserDirectory.Get(disabled).Value;
        (await _h.UserDirectory.UpdateAsync(disabled, new UserUpdate(Enabled: false), user.Version, _system, Ct)).IsSuccess.ShouldBeTrue();

        (await _h.UserDirectory.SetPasswordAsync(target, "Attacker-Password-99!", mustChange: false, new ChangeContext(disabled, "test"), Ct))
            .Error.Code.Value.ShouldBe("identity.user.admin_required");
    }

    [Fact]
    public async Task IDN_U_144_The_same_changes_work_on_a_normal_user_and_by_an_administrator()
    {
        var (admin, editor) = await PeopleAsync();
        var normal = await CreateAsync("normal.user", administrator: false);
        var other = await CreateAsync("other.admin", administrator: true);
        var breakGlass = await BreakGlassAsync();
        var asEditor = new ChangeContext(editor, "test");
        var asAdmin = new ChangeContext(admin, "test");

        // A non-administrator with the right still changes a normal user (every group but authentication, U9) and deletes them.
        foreach (var update in FieldGroups.Where(row => (string)row.Data.Item1 != "authentication").Select(row => (UserUpdate)row.Data.Item2))
        {
            var version = _h.UserDirectory.Get(normal).Value.Version;
            (await _h.UserDirectory.UpdateAsync(normal, update with { Enabled = null }, version, asEditor, Ct)).IsSuccess.ShouldBeTrue();
        }

        (await _h.UserDirectory.DeleteAsync(normal, asEditor, Ct)).IsSuccess.ShouldBeTrue();

        // An enabled administrator manages administrators and break-glass; the system (no acting user) too.
        var reset = await _h.UserDirectory.SetPasswordAsync(other, "Fresh-Secret-Phrase-42!", mustChange: true, asAdmin, Ct);
        reset.IsSuccess.ShouldBeTrue(reset.IsSuccess ? null : reset.Error.Code.Value);
        (await _h.UserDirectory.SetPasswordAsync(breakGlass, "Another-Sealed-Password-8842!", mustChange: false, asAdmin, Ct)).IsSuccess.ShouldBeTrue();
        var otherUser = _h.UserDirectory.Get(other).Value;
        (await _h.UserDirectory.UpdateAsync(other, new UserUpdate(DisplayName: "Renamed"), otherUser.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.UserDirectory.DeleteAsync(other, asAdmin, Ct)).IsSuccess.ShouldBeTrue();
        _h.Audit.Records.ShouldNotContain(r => r.Outcome == IdentityAuditOutcome.Denied);
    }

    [Fact]
    public async Task IDN_U_145_Setting_another_users_password_needs_an_administrator()
    {
        var (admin, editor) = await PeopleAsync();
        var normal = await CreateAsync("normal.user", administrator: false);
        var before = _h.UserDirectory.Get(normal).Value.Version;

        (await _h.UserDirectory.SetPasswordAsync(normal, "Attacker-Password-99!", mustChange: false, new ChangeContext(editor, "test"), Ct))
            .Error.Code.Value.ShouldBe("identity.user.admin_required");
        _h.UserDirectory.Get(normal).Value.Version.ShouldBe(before);
        _h.Audit.Of("identity.passwordReset").ShouldContain(r => r.Outcome == IdentityAuditOutcome.Denied && r.Actor == editor && r.Subject == normal);

        (await _h.UserDirectory.SetPasswordAsync(normal, "Fresh-Secret-Phrase-42!", mustChange: true, new ChangeContext(admin, "test"), Ct)).IsSuccess.ShouldBeTrue();
        (await _h.UserDirectory.SetPasswordAsync(normal, "Third-Secret-Phrase-43!", mustChange: true, _system, Ct)).IsSuccess.ShouldBeTrue();

        // Creating a user with a password stays allowed: a new user holds no rights.
        (await _h.UserDirectory.CreateAsync(new NewUser("new.person", "New Person"), Password, new ChangeContext(editor, "test"), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData("authSource")]
    [InlineData("externalId")]
    [InlineData("externalProvider")]
    public async Task IDN_U_145_Changing_another_users_authentication_source_or_external_identity_needs_an_administrator(string field)
    {
        var (admin, editor) = await PeopleAsync();
        var created = await _h.UserDirectory.CreateAsync(new NewUser("linked.user", "Linked User", AuthSource: AuthSource.Oidc, ExternalId: "sub-1",
            ExternalProvider: "corp-idp"), null, _system, Ct);
        var normal = created.Value;
        var update = field switch
        {
            "authSource" => new UserUpdate(AuthSource: AuthSource.Directory),
            "externalId" => new UserUpdate(ExternalId: "attacker"),
            _ => new UserUpdate(ExternalProvider: "evil-idp"),
        };

        var user = _h.UserDirectory.Get(normal).Value;
        (await _h.UserDirectory.UpdateAsync(normal, update, user.Version, new ChangeContext(editor, "test"), Ct)).Error.Code.Value.ShouldBe("identity.user.admin_required");
        _h.UserDirectory.Get(normal).Value.Version.ShouldBe(user.Version);
        _h.Audit.Of("identity.userUpdated").ShouldContain(r => r.Outcome == IdentityAuditOutcome.Denied && r.Actor == editor && r.Subject == normal);

        // The same values again are no change; an administrator changes it.
        (await _h.UserDirectory.UpdateAsync(normal, new UserUpdate(AuthSource: AuthSource.Oidc, ExternalId: "sub-1", ExternalProvider: "corp-idp",
            DisplayName: "Linked"), user.Version, new ChangeContext(editor, "test"), Ct)).IsSuccess.ShouldBeTrue();
        user = _h.UserDirectory.Get(normal).Value;
        (await _h.UserDirectory.UpdateAsync(normal, update, user.Version, new ChangeContext(admin, "test"), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_144_An_administrator_setting_their_own_password_through_the_change_token_flow_is_not_refused()
    {
        // ChangeContext(actor = target) is the self-service path (AuthenticationService, change token): U8 does not apply.
        var (admin, _) = await PeopleAsync();
        (await _h.UserDirectory.SetPasswordAsync(admin, "Own-New-Password-77!", mustChange: false, new ChangeContext(admin, "changeToken"), Ct))
            .IsSuccess.ShouldBeTrue();
    }

    /// <summary>An enabled administrator and a non-administrator user editor.</summary>
    private async Task<(UserId Admin, UserId Editor)> PeopleAsync() =>
        (await CreateAsync("the.admin", administrator: true), await CreateAsync("user.editor", administrator: false));

    private async Task<UserId> CreateAsync(string login, bool administrator)
    {
        var created = await _h.UserDirectory.CreateAsync(new NewUser(login, login, Administrator: administrator), Password, _system, Ct);
        created.IsSuccess.ShouldBeTrue();
        return created.Value;
    }

    private async Task<UserId> BreakGlassAsync()
    {
        var created = await _h.UserDirectory.CreateAsync(new NewUser("breakglass", "Break Glass", Kind: UserKind.BreakGlass), BreakGlassPassword, _system, Ct);
        created.IsSuccess.ShouldBeTrue();
        return created.Value;
    }
}
