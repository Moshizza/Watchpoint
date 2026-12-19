using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Paging;

namespace Watchpoint.Identity.Tests;

/// <summary>T3.14: <see cref="UserUpdate.Clear"/> empties optional fields (spec IDN §7.2 <c>PATCH /users/{id}</c>), IDN-U-143.</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class UserUpdateClearTests : IDisposable
{
    private static readonly ChangeContext _system = new(null, "test");
    private readonly TestIdentityHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task IDN_U_143_Clear_empties_optional_fields_and_null_fields_keep_their_value()
    {
        var now = _h.Clock.GetUtcNow();
        var created = new NewUser("clear.me", "Clear Me", Email: "c@example.test", Phone: "+33 1 23", TimeZone: "Europe/Paris",
            ValidFrom: now.AddDays(-1), ValidUntil: now.AddDays(30));
        var id = (await _h.UserDirectory.CreateAsync(created, "ValidPassword123!", _system, Ct)).Value;
        var user = _h.UserDirectory.Get(id).Value;

        // Null fields keep their value.
        (await _h.UserDirectory.UpdateAsync(id, new UserUpdate(DisplayName: "Cleared"), user.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        user = _h.UserDirectory.Get(id).Value;
        (user.DisplayName, user.Email, user.Phone, user.TimeZone).ShouldBe(("Cleared", "c@example.test", "+33 1 23", "Europe/Paris"));
        user.ValidUntil.ShouldNotBeNull();

        // Clear flags empty them, whatever value the update also carries.
        var clear = UserClearFields.Email | UserClearFields.Phone | UserClearFields.TimeZone | UserClearFields.ValidFrom | UserClearFields.ValidUntil;
        (await _h.UserDirectory.UpdateAsync(id, new UserUpdate(Clear: clear), user.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        user = _h.UserDirectory.Get(id).Value;
        user.Email.ShouldBeNull();
        user.Phone.ShouldBeNull();
        user.TimeZone.ShouldBeNull();
        user.ValidFrom.ShouldBeNull();
        user.ValidUntil.ShouldBeNull();
        user.DisplayName.ShouldBe("Cleared");
    }

    [Fact]
    public async Task IDN_U_143_Clearing_validity_counts_for_the_last_administrator_rule()
    {
        // The only active administrator may not expire, but clearing an end of validity never expires anyone.
        var id = (await _h.UserDirectory.CreateAsync(new NewUser("only.admin", "Only Admin", Administrator: true, ValidUntil: _h.Clock.GetUtcNow().AddDays(5)),
            "ValidPassword123!", _system, Ct)).Value;
        _h.UserDirectory.Query(new UserQuery(), new PageRequest(100)).Items.Count(u => u.Administrator).ShouldBe(1);
        var admin = _h.UserDirectory.Get(id).Value;
        (await _h.UserDirectory.UpdateAsync(admin.Id, new UserUpdate(Clear: UserClearFields.ValidUntil), admin.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        admin = _h.UserDirectory.Get(admin.Id).Value;
        (await _h.UserDirectory.UpdateAsync(admin.Id, new UserUpdate(ValidUntil: _h.Clock.GetUtcNow().AddDays(-1)), admin.Version, _system, Ct))
            .Error.Code.Value.ShouldBe("identity.user.last_administrator");
    }
}
