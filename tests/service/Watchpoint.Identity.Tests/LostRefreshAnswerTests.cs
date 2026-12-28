using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Tokens;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Tests;

/// <summary>The node renewed a session and its answer did not reach the client, which comes again with the token of before (spec IDN §6.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class LostRefreshAnswerTests : IDisposable
{
    private const string Password = "ValidPassword123!";
    private const string Reused = "identity.refresh.reused";
    private const string Superseded = "identity.refresh.superseded";
    private const string Repeated = "identity.refreshRepeated";

    private static readonly ChangeContext _ctx = new(null, "test");
    private readonly TestIdentityHarness _harness = new();
    private readonly List<IDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _owned.ForEach(d => d.Dispose());
        _harness.Dispose();
    }

    [Theory]
    [InlineData(ClientKind.Desktop)]
    [InlineData(ClientKind.Web)]
    public async Task IDN_U_196_After_a_lost_answer_the_token_of_before_continues_the_session(ClientKind kind)
    {
        var (auth, client, first) = await SignedAsync(kind);
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();

        // For ten seconds it may be a request of the same moment, which gets nothing and ends nothing.
        _harness.Clock.Advance(TimeSpan.FromSeconds(10));
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Error.Code.Value.ShouldBe(Superseded);
        _harness.SessionRegistry.IsRevoked(first.Session).ShouldBeFalse();
        _harness.Audit.Of(Repeated).ShouldBeEmpty();

        // This answer is lost too: the token of before is still the direct predecessor of the newest one.
        _harness.Clock.Advance(TimeSpan.FromSeconds(1));
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));
        var received = await auth.RefreshAsync(first.RefreshToken, client, Ct);

        received.IsSuccess.ShouldBeTrue();
        received.Value.Session.ShouldBe(first.Session);
        (await _harness.TokenService.ValidateAccessTokenAsync(received.Value.AccessToken)).IsSuccess.ShouldBeTrue();
        _harness.SessionRegistry.IsRevoked(first.Session).ShouldBeFalse();
        var entries = _harness.Audit.Of(Repeated).ToList();
        entries.Count.ShouldBe(2);
        entries.ShouldAllBe(e => e.Severity == IdentityAuditSeverity.Normal && e.Outcome == IdentityAuditOutcome.Success
            && e.Details["sessionId"] == first.Session.ToString() && e.Details["clientKind"] == kind.ToString());

        // The one that arrived works as any other, and then the token of before is a reuse.
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));
        (await auth.RefreshAsync(received.Value.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();
        await ShouldEndAsync(auth, first.RefreshToken, client, first.Session);
        _harness.Audit.Of(Repeated).Count().ShouldBe(2);
    }

    [Theory]
    [InlineData(ClientKind.Desktop)]
    [InlineData(ClientKind.Web)]
    public async Task IDN_U_197_The_successor_that_ended_is_a_reuse_when_it_comes_later(ClientKind kind)
    {
        var (auth, client, first) = await SignedAsync(kind);
        var ended = (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Value;
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));
        var newest = (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Value;

        // At once, also on the web: it is no token of another tab, for no browser ever had it as its cookie.
        await ShouldEndAsync(auth, ended.RefreshToken, client, first.Session);
        (await auth.RefreshAsync(newest.RefreshToken, client, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Theory]
    [InlineData(ClientKind.Desktop, ClientKind.Desktop, "other")]
    [InlineData(ClientKind.Web, ClientKind.Web, "other")]
    [InlineData(ClientKind.Desktop, ClientKind.Web, "one")]
    public async Task IDN_U_198_Another_client_instance_or_kind_with_the_token_of_before_is_a_reuse(ClientKind kind, ClientKind otherKind, string otherInstance)
    {
        var (auth, client, first) = await SignedAsync(kind);
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));

        await ShouldEndAsync(auth, first.RefreshToken, new ClientContext(otherKind, otherInstance), first.Session);
        _harness.Audit.Of(Repeated).ShouldBeEmpty();
    }

    [Fact]
    public async Task IDN_U_199_The_token_of_before_passes_the_checks_of_any_refresh_and_not_its_own_end()
    {
        // A refusal that will pass, as in maintenance, changes nothing.
        var refusal = new Refusal();
        _harness.Admissions.Add(refusal);
        var (auth, client, first) = await SignedAsync(ClientKind.Desktop);
        var lost = (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Value;
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));
        refusal.Now = true;
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Error.Code.Value.ShouldBe("maintenance.active");
        refusal.Now = false;
        _harness.SessionRegistry.IsRevoked(first.Session).ShouldBeFalse();
        _harness.Audit.Of(Repeated).ShouldBeEmpty();
        var received = (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Value;
        received.RefreshToken.ShouldNotBe(lost.RefreshToken);

        // The successor lives longer than the token of before (idle 12 h, session 7 days).
        _harness.Clock.Advance(TimeSpan.FromHours(6));
        var last = (await auth.RefreshAsync(received.RefreshToken, client, Ct)).Value;
        _harness.Clock.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));
        await ShouldEndAsync(auth, received.RefreshToken, client, first.Session);
        (await auth.RefreshAsync(last.RefreshToken, client, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task IDN_U_199_A_session_that_was_ended_is_not_continued()
    {
        var (auth, client, first) = await SignedAsync(ClientKind.Desktop);
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();
        await _harness.SessionRegistry.RevokeAsync(first.Session, "Explicit sign-out", null, Ct);

        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeFalse();
        _harness.Audit.Of(Repeated).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ClientKind.Desktop)]
    [InlineData(ClientKind.Web)]
    public async Task IDN_U_200_Two_nodes_asked_at_the_same_moment_one_wins_and_the_session_goes_on(ClientKind kind)
    {
        var (auth, client, first) = await SignedAsync(kind);
        var (a, b) = (await StoreOfAnotherNodeAsync(), await StoreOfAnotherNodeAsync());
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));

        // Both nodes have read the tokens before one of them writes: the hook of A lets B go first.
        string? ofB = null;
        var lost = await a.RotateRefreshTokenAsync(first.RefreshToken, client, async (_, ct) =>
        {
            ofB = (await b.RotateRefreshTokenAsync(first.RefreshToken, client, ct)).Value.NewToken;
            return Result.Success();
        }, Ct);

        lost.Error.Code.Value.ShouldBe(Superseded);
        _harness.SessionRegistry.IsRevoked(first.Session).ShouldBeFalse();
        (await a.RotateRefreshTokenAsync(ofB!, client, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(ClientKind.Desktop)]
    [InlineData(ClientKind.Web)]
    public async Task IDN_U_200_The_newest_token_used_at_the_same_moment_wins_over_the_token_of_before(ClientKind kind)
    {
        var (auth, client, first) = await SignedAsync(kind);
        var (a, b) = (await StoreOfAnotherNodeAsync(), await StoreOfAnotherNodeAsync());
        var newest = (await auth.RefreshAsync(first.RefreshToken, client, Ct)).Value.RefreshToken;
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));

        string? ofB = null;
        var lost = await a.RotateRefreshTokenAsync(first.RefreshToken, client, async (_, ct) =>
        {
            ofB = (await b.RotateRefreshTokenAsync(newest, client, ct)).Value.NewToken;
            return Result.Success();
        }, Ct);

        lost.Error.Code.Value.ShouldBe(Superseded);
        (await a.RotateRefreshTokenAsync(ofB!, client, Ct)).IsSuccess.ShouldBeTrue();

        // Not at the same moment any more: the newest one was used.
        await ShouldEndAsync(auth, first.RefreshToken, client, first.Session);
    }

    [Theory]
    [InlineData(ClientKind.Desktop)]
    [InlineData(ClientKind.Web)]
    public async Task IDN_U_200_Many_at_the_same_moment_on_one_node_one_wins(ClientKind kind)
    {
        var (auth, client, first) = await SignedAsync(kind);
        (await auth.RefreshAsync(first.RefreshToken, client, Ct)).IsSuccess.ShouldBeTrue();
        _harness.Clock.Advance(TimeSpan.FromMinutes(1));

        // The first one holds the token until the other seven wait for it.
        var hold = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var winner = _harness.RefreshStore.RotateRefreshTokenAsync(first.RefreshToken, client, async (_, _) =>
        {
            entered.SetResult();
            await hold.Task;
            return Result.Success();
        }, Ct);
        (await Task.WhenAny(entered.Task, winner)).ShouldBe(entered.Task, "the token of before reaches the checks");
        var others = Enumerable.Range(0, 7).Select(_ => _harness.RefreshStore.RotateRefreshTokenAsync(first.RefreshToken, client, Ct)).ToList();
        hold.SetResult();

        var next = (await winner).Value.NewToken;
        (await Task.WhenAll(others)).ShouldAllBe(r => !r.IsSuccess && r.Error.Code.Value == Superseded);
        _harness.SessionRegistry.IsRevoked(first.Session).ShouldBeFalse();
        (await _harness.RefreshStore.RotateRefreshTokenAsync(next, client, Ct)).IsSuccess.ShouldBeTrue();
    }

    private async Task<(AuthenticationService Auth, ClientContext Client, TokenPair First)> SignedAsync(ClientKind kind)
    {
        (await _harness.UserDirectory.CreateAsync(new NewUser("lost.answer", "Operator"), Password, _ctx, Ct)).IsSuccess.ShouldBeTrue();
        var auth = _harness.CreateAuthService();
        var client = new ClientContext(kind, "one");
        var signed = (await auth.SignInLocalAsync(new SignInRequest("lost.answer", Password, client), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        return (auth, client, signed.Tokens);
    }

    private async Task ShouldEndAsync(AuthenticationService auth, string token, ClientContext client, Watchpoint.Kernel.Ids.SessionId session)
    {
        _harness.SessionRegistry.IsRevoked(session).ShouldBeFalse();
        (await auth.RefreshAsync(token, client, Ct)).Error.Code.Value.ShouldBe(Reused);
        _harness.SessionRegistry.IsRevoked(session).ShouldBeTrue();
    }

    private async Task<RefreshTokenStore> StoreOfAnotherNodeAsync()
    {
        var sessions = new SessionRegistry(_harness.DbFactory, _harness.Clock);
        await sessions.LoadAsync(Ct);
        var store = new RefreshTokenStore(_harness.DbFactory, sessions, _harness.Clock);
        _owned.Add(store);
        _owned.Add(sessions);
        return store;
    }

    private sealed class Refusal : ISessionAdmission
    {
        public bool Now { get; set; }

        public int Order => 0;

        public ValueTask<Result> AdmitAsync(User user, ClientContext client, AdmissionPhase phase, CancellationToken ct) =>
            ValueTask.FromResult(Now ? Result.Failure(Error.Create(ErrorKind.Unavailable, "maintenance.active")) : Result.Success());
    }
}
