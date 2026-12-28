using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Tokens;

namespace Watchpoint.Identity.Tests;

/// <summary>
/// A client whose node was lost continues on another node with its tokens (spec CLU §7 step 5, IDN signing keys in bootstrap
/// secrets, refresh tokens and sessions in the shared database; CLU-U-056, CLU-U-057).
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClusterTokenTests : IDisposable
{
    private static readonly ChangeContext _ctx = new(null, "test");
    private readonly TestIdentityHarness _harness = new();
    private readonly IdentitySecurityTests.FakeBootstrapStore _secrets = new();
    private readonly List<IDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _owned.ForEach(d => d.Dispose());
        _harness.Dispose();
    }

    [Fact]
    public async Task CLU_U_056_Tokens_issued_by_one_node_are_valid_on_another_and_the_refresh_continues_there()
    {
        await _harness.UserDirectory.CreateAsync(new NewUser(Login: "op.one", DisplayName: "Operator"), "ValidPassword123!", _ctx, Ct);
        var a = await NodeAsync();
        var b = await NodeAsync();
        var client = new ClientContext(ClientKind.Desktop, "desk-1");

        var signed = (SignInOutcome.Signed)(await a.Auth.SignInLocalAsync(new SignInRequest("op.one", "ValidPassword123!", client), Ct)).Value;

        // Node A is lost: B validates A's access token with the key A stored, and rotates A's refresh token.
        (await b.Tokens.ValidateAccessTokenAsync(signed.Tokens.AccessToken)).IsSuccess.ShouldBeTrue();
        var refreshed = await b.Auth.RefreshAsync(signed.Tokens.RefreshToken, client, Ct);
        refreshed.IsSuccess.ShouldBeTrue();
        refreshed.Value.Session.ShouldBe(signed.Tokens.Session);
        (await a.Tokens.ValidateAccessTokenAsync(refreshed.Value.AccessToken)).IsSuccess.ShouldBeTrue("A, back, validates B's tokens too");
    }

    [Fact]
    public async Task CLU_U_057_A_refresh_token_rotated_on_one_node_cannot_be_reused_on_another()
    {
        await _harness.UserDirectory.CreateAsync(new NewUser(Login: "op.two", DisplayName: "Operator"), "ValidPassword123!", _ctx, Ct);
        var a = await NodeAsync();
        var b = await NodeAsync();
        var client = new ClientContext(ClientKind.Desktop, "desk-2");
        var signed = (SignInOutcome.Signed)(await a.Auth.SignInLocalAsync(new SignInRequest("op.two", "ValidPassword123!", client), Ct)).Value;

        var next = await b.Auth.RefreshAsync(signed.Tokens.RefreshToken, client, Ct);
        (await b.Auth.RefreshAsync(next.Value.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();

        // The client had the answer of B and used it, so a stale copy of the old refresh token presented on A is a reuse.
        var reuse = await a.Auth.RefreshAsync(signed.Tokens.RefreshToken, client, Ct);
        reuse.Error.Code.Value.ShouldBe("identity.refresh.reused");
    }

    private async Task<(AuthenticationService Auth, JwtTokenService Tokens)> NodeAsync()
    {
        var ring = new SigningKeyRing(_harness.Clock, null, _secrets);
        _owned.Add(ring);
        var sessions = new SessionRegistry(_harness.DbFactory, _harness.Clock);
        await sessions.LoadAsync(Ct);
        var tokens = new JwtTokenService(ring, sessions, _harness.Clock);
        var refresh = new RefreshTokenStore(_harness.DbFactory, sessions, _harness.Clock);
        var auth = new AuthenticationService(
            _harness.DbFactory, _harness.UserDirectory, _harness.FastHasher, tokens, refresh, sessions, _harness.LockoutService, _harness.RateLimiter,
            _harness.Admissions, _harness.Clock, _harness.Mfa, _harness.Auditor, permissions: _harness.Permissions, binding: _harness.ClientBinding,
            directory: _harness.Directory);
        return (auth, tokens);
    }
}
