using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Tokens;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Tests;

/// <summary>
/// A session this node does not know, e.g. created by another node, is read from the database (IDN §6.3, #385). The
/// harness is the other node; <c>_here</c> is this node's registry, loaded before that node signs anyone in.
/// </summary>
public sealed class SessionFromAnotherNodeTests : IDisposable
{
    private const string Password = "ValidPassword123!";
    private static readonly ChangeContext _ctx = new(null, "test");
    private readonly PoolExhausted _pool = new();
    private readonly TestIdentityHarness _harness;
    private readonly SessionRegistry _here;

    public SessionFromAnotherNodeTests()
    {
        _harness = new TestIdentityHarness(interceptor: _pool);
        _here = new SessionRegistry(_harness.DbFactory, _harness.Clock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _here.Dispose();
        _harness.Dispose();
    }

    [Fact]
    public async Task IDN_U_155_A_session_of_another_node_is_read_without_a_synchronous_open()
    {
        var (user, session) = await SignedInElsewhereAsync();

        _pool.Armed = true;
        var me = await CurrentUserAsync(user, session);

        me.Value.Session.Id.ShouldBe(session);
        _pool.SynchronousOpens.ShouldBe(0);

        // Now known: answered from memory, with no further read.
        _pool.Down = true;
        (await _here.GetAsync(session, Ct)).Value.Id.ShouldBe(session);
        _pool.SynchronousOpens.ShouldBe(0);
    }

    [Theory]
    [InlineData("step-up")]
    [InlineData("webauthn")]
    [InlineData("revoke")]
    [InlineData("refresh")]
    public async Task IDN_U_156_Every_reader_of_a_session_answers_for_one_of_another_node(string reader)
    {
        var (user, session) = await SignedInElsewhereAsync();
        var store = new RefreshTokenStore(_harness.DbFactory, _here, _harness.Clock);
        var (refreshToken, _) = await store.CreateRefreshTokenAsync((await _harness.SessionRegistry.GetAsync(session, Ct)).Value, Ct);

        _pool.Armed = true;
        switch (reader)
        {
            case "step-up":
                (await AuthenticationHere(store).StepUpAsync(session, new StepUpRequest(Password: Password), Ct)).IsSuccess.ShouldBeTrue();
                break;
            case "webauthn":
                // No passkey is registered: the refusal is that of the factor, not that of the session.
                var begun = await AuthenticationHere(store).BeginStepUpWebAuthnAsync(session, Ct);
                (begun.IsSuccess || begun.Error.Code.Value != "identity.stepup.invalid").ShouldBeTrue();
                break;
            case "revoke":
                var management = new SessionManagement(_here, _harness.UserDirectory, _harness.Auditor, _harness.Permissions);
                (await management.RevokeAsync(user, session, "Sign out", Ct)).IsSuccess.ShouldBeTrue();
                _here.IsRevoked(session).ShouldBeTrue();
                break;
            default:
                (await store.RotateRefreshTokenAsync(refreshToken, new ClientContext(ClientKind.Desktop, "d-1"), Ct)).IsSuccess.ShouldBeTrue();
                break;
        }

        _pool.SynchronousOpens.ShouldBe(0);
    }

    [Fact]
    public async Task IDN_U_205_A_token_used_again_is_one_audit_record_whichever_nodes_see_it()
    {
        var (user, session) = await SignedInElsewhereAsync();
        var audit = new RecordingAuditSink();
        var auditor = new IdentityAuditor(_harness.Clock, audit);
        var here = new RefreshTokenStore(_harness.DbFactory, _here, _harness.Clock, auditor: auditor);
        var there = new RefreshTokenStore(_harness.DbFactory, _harness.SessionRegistry, _harness.Clock, auditor: auditor);
        var (token, _) = await here.CreateRefreshTokenAsync((await _harness.SessionRegistry.GetAsync(session, Ct)).Value, Ct);
        (await here.RotateRefreshTokenAsync(token, new ClientContext(ClientKind.Desktop, "d-1"), Ct)).IsSuccess.ShouldBeTrue();

        var thief = new ClientContext(ClientKind.Desktop, "d-2");
        await Task.WhenAll(here.RotateRefreshTokenAsync(token, thief, Ct), there.RotateRefreshTokenAsync(token, thief, Ct));
        (await here.RotateRefreshTokenAsync(token, thief, Ct)).IsSuccess.ShouldBeFalse();

        // Two nodes may both write it; the audit stores a record with an id once.
        audit.Records.Select(r => r.RecordId).Distinct().ShouldHaveSingleItem().ShouldNotBeNull();
        var record = audit.Of("identity.tokenTheftDetected").First();
        (record.Actor, record.Subject, record.Severity).ShouldBe((null, user, IdentityAuditSeverity.Sensitive));
        record.Details.Values.ShouldNotContain(token);

        // Who signs out afterwards ends nothing.
        await _here.EndAsync(session, "Explicit sign-out", _ => throw new InvalidOperationException("it had ended"), Ct);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("unknown")]
    public async Task IDN_U_157_A_revoked_expired_or_unknown_session_of_another_node_is_refused(string state)
    {
        var (user, session) = await SignedInElsewhereAsync();
        var store = new RefreshTokenStore(_harness.DbFactory, _here, _harness.Clock);
        var (refreshToken, _) = await store.CreateRefreshTokenAsync((await _harness.SessionRegistry.GetAsync(session, Ct)).Value, Ct);
        if (state == "revoked")
        {
            (await _harness.SessionRegistry.RevokeAsync(session, "Sign out", null, Ct)).IsSuccess.ShouldBeTrue();
        }
        else if (state == "expired")
        {
            _harness.Clock.Advance(TimeSpan.FromDays(30));
        }
        else
        {
            session = SessionId.New();
        }

        _pool.Armed = true;
        var auth = AuthenticationHere(store);

        (await CurrentUserAsync(user, session)).Error.Code.Value.ShouldBe("identity.token.revoked");
        (await auth.StepUpAsync(session, new StepUpRequest(Password: Password), Ct)).Error.Code.Value.ShouldBe("identity.stepup.invalid");
        (await auth.BeginStepUpWebAuthnAsync(session, Ct)).Error.Code.Value.ShouldBe("identity.stepup.invalid");

        if (state == "revoked")
        {
            (await store.RotateRefreshTokenAsync(refreshToken, new ClientContext(ClientKind.Desktop, "d-1"), Ct)).Error.Code.Value.ShouldBe("identity.token.revoked");
        }
        else if (state == "unknown")
        {
            var management = new SessionManagement(_here, _harness.UserDirectory, _harness.Auditor, _harness.Permissions);
            (await management.RevokeAsync(user, session, "Sign out", Ct)).Error.Code.Value.ShouldBe("identity.session.not_found");
        }
        _here.IsRevoked(session).ShouldBe(state == "revoked");
        _here.ListActive(new SessionQuery()).ShouldBeEmpty();
        _pool.SynchronousOpens.ShouldBe(0);
    }

    [Fact]
    public async Task IDN_U_158_A_failed_read_lets_nobody_in_and_is_not_remembered()
    {
        var (user, session) = await SignedInElsewhereAsync();
        var auth = AuthenticationHere(new RefreshTokenStore(_harness.DbFactory, _here, _harness.Clock));
        _pool.Armed = true;
        _pool.Down = true;

        await Should.ThrowAsync<IOException>(() => CurrentUserAsync(user, session));
        await Should.ThrowAsync<IOException>(() => auth.StepUpAsync(session, new StepUpRequest(Password: Password), Ct));
        await Should.ThrowAsync<IOException>(() => auth.BeginStepUpWebAuthnAsync(session, Ct));
        _here.ListActive(new SessionQuery()).ShouldBeEmpty();

        _pool.Down = false;
        (await CurrentUserAsync(user, session)).IsSuccess.ShouldBeTrue();
    }

    private AuthenticationService AuthenticationHere(RefreshTokenStore store) =>
        new(_harness.DbFactory, _harness.UserDirectory, _harness.FastHasher, new JwtTokenService(_harness.KeyRing, _here, _harness.Clock), store, _here,
            _harness.LockoutService, _harness.RateLimiter, _harness.Admissions, _harness.Clock, _harness.Mfa, _harness.Auditor, permissions: _harness.Permissions);

    private async Task<(UserId User, SessionId Session)> SignedInElsewhereAsync()
    {
        await _here.LoadAsync(Ct);
        var user = (await _harness.UserDirectory.CreateAsync(new NewUser("bob", "Bob Durand"), Password, _ctx, Ct)).Value;
        var signedIn = await _harness.CreateAuthService().SignInLocalAsync(new SignInRequest("bob", Password, new ClientContext(ClientKind.Desktop, "d-1")), Ct);
        return (user, ((SignInOutcome.Signed)signedIn.Value).Tokens.Session);
    }

    private Task<Kernel.Results.Result<CurrentUser>> CurrentUserAsync(UserId user, SessionId session)
    {
        var claims = new AccessTokenClaims(user, session, ClientKind.Desktop, null, false, "en", "iss", "aud",
            _harness.Clock.GetUtcNow().UtcDateTime, _harness.Clock.GetUtcNow().AddMinutes(10).UtcDateTime, "jti");
        return new CurrentUserService(_harness.UserDirectory, _here, _harness.Mfa, _harness.Clock, _harness.Permissions).GetAsync(claims, Ct);
    }

    /// <summary>No pooled connection is free: a synchronous open is refused, as by Watchpoint's PostgreSQL data sources.</summary>
    private sealed class PoolExhausted : DbConnectionInterceptor
    {
        private int _synchronousOpens;

        public bool Armed { get; set; }

        /// <summary>The database cannot be reached at all.</summary>
        public bool Down { get; set; }

        public int SynchronousOpens => _synchronousOpens;

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            Down ? throw new IOException("The database cannot be reached.") : new ValueTask<InterceptionResult>(result);

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            if (Armed)
            {
                Interlocked.Increment(ref _synchronousOpens);
                throw new NotSupportedException("Watchpoint opens database connections asynchronously only.");
            }

            return result;
        }
    }
}
