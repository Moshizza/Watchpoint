using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Identity.Internal.Tokens;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;

namespace Watchpoint.Identity.Tests;

/// <summary>Two nodes on one database (spec IDN §6.2): what node A creates and revokes reaches node B, and what B does when it cannot know.</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class SessionsOfOtherNodesTests : IDisposable
{
    private readonly TestIdentityHarness _harness = new();
    private readonly LogCollector _logs = new();
    private readonly LoggerFactory _loggers;
    private readonly CuttableFactory _databaseOfB;
    private readonly SkewedDatabaseClock _databaseClock;
    private readonly SessionRegistry _a;
    private readonly SessionRegistry _b;
    private readonly SessionRegistryLoader _loaderOfB;

    public SessionsOfOtherNodesTests()
    {
        _loggers = new LoggerFactory([_logs]);
        _databaseOfB = new CuttableFactory(_harness.DbFactory);
        _databaseClock = new SkewedDatabaseClock(_harness.Clock);
        _a = Registry(_harness.DbFactory);
        _b = Registry(_databaseOfB);
        _loaderOfB = new SessionRegistryLoader(_b, _harness.Clock, _loggers.CreateLogger<SessionRegistryLoader>());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _loaderOfB.Dispose();
        _a.Dispose();
        _b.Dispose();
        _loggers.Dispose();
        _logs.Dispose();
        _harness.Dispose();
    }

    [Fact]
    public async Task IDN_U_160_A_session_revoked_on_one_node_is_refused_on_the_others_with_the_next_read()
    {
        await _b.LoadAsync(Ct);
        var session = await SignInOnAAsync();
        var (jwt, _) = _harness.TokenService.IssueAccessToken(session, UserOf(session));
        var tokensOfB = new JwtTokenService(_harness.KeyRing, _b, _harness.Clock);
        await ReadOnBAsync();
        (await tokensOfB.ValidateAccessTokenAsync(jwt)).IsSuccess.ShouldBeTrue();
        _b.ListActive(new SessionQuery()).ShouldHaveSingleItem().Id.ShouldBe(session.Id, "a session of the other node");

        await _a.RevokeAsync(session.Id, "Signed out", null, Ct);
        await ReadOnBAsync();

        (await tokensOfB.ValidateAccessTokenAsync(jwt)).Error.Code.Value.ShouldBe("identity.token.revoked");
        _b.ListActive(new SessionQuery()).ShouldBeEmpty();
        (await _b.GetAsync(session.Id, Ct)).Value.RevokedReason.ShouldBe("Signed out");
    }

    [Fact]
    public async Task IDN_U_171_A_refresh_on_another_node_is_refused_before_that_node_has_read_the_revocation()
    {
        await _b.LoadAsync(Ct);
        var session = await SignInOnAAsync();
        await ReadOnBAsync();
        var refresh = new RefreshTokenStore(_harness.DbFactory, _b, _harness.Clock);
        var (token, _) = await refresh.CreateRefreshTokenAsync(session, Ct);

        await _a.RevokeAsync(session.Id, "Signed out", null, Ct);

        _b.IsRevoked(session.Id).ShouldBeFalse("not read yet");
        var refreshed = await refresh.RotateRefreshTokenAsync(token, new ClientContext(ClientKind.Desktop, session.ClientInstanceId), Ct);
        refreshed.Error.Code.Value.ShouldBe("identity.token.revoked");
    }

    [Fact]
    public async Task IDN_U_161_Nothing_is_missed_after_reads_that_failed_for_hours()
    {
        await _b.LoadAsync(Ct);
        var session = await SignInOnAAsync();
        await ReadOnBAsync();

        _databaseOfB.Cut = true;
        await _a.RevokeAsync(session.Id, "Signed out", null, Ct);
        for (var i = 0; i < 3; i++)
        {
            _harness.Clock.Advance(TimeSpan.FromHours(1));
            await ReadOnBAsync();
        }

        _b.IsRevoked(session.Id).ShouldBeFalse("it cannot know");
        _databaseOfB.Cut = false;
        await ReadOnBAsync();
        _b.IsRevoked(session.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_162_The_clocks_of_the_nodes_do_not_matter()
    {
        // The clocks of both nodes are two hours behind the database, then A's revocation carries the time of the database.
        _databaseClock.Ahead = TimeSpan.FromHours(2);
        await _b.LoadAsync(Ct);
        var session = await SignInOnAAsync();
        _harness.Clock.Advance(TimeSpan.FromMinutes(30));
        await ReadOnBAsync();
        await _a.RevokeAsync(session.Id, "Signed out", null, Ct);
        await ReadOnBAsync();
        _b.IsRevoked(session.Id).ShouldBeTrue();

        await using var db = _harness.DbFactory.CreateDbContext();
        (await db.Sessions.SingleAsync(s => s.Id == session.Id, Ct)).ChangedAt.ShouldBe(_harness.Clock.GetUtcNow() + TimeSpan.FromHours(2));
    }

    [Fact]
    public async Task IDN_U_163_Revoke_where_reaches_the_sessions_of_the_other_nodes_and_knows_their_side()
    {
        await _b.LoadAsync(Ct);
        var operation = await SignInOnAAsync();
        var configuration = await SignInOnAAsync(SessionSide.Configuration);

        // As maintenance does, right after the sign-ins: B has not read since.
        (await _b.RevokeWhereAsync(s => s.Side == SessionSide.Operation, "maintenance", Ct)).ShouldBe(1);

        _b.IsRevoked(operation.Id).ShouldBeTrue();
        _b.IsRevoked(configuration.Id).ShouldBeFalse();
        (await _b.GetAsync(configuration.Id, Ct)).Value.Side.ShouldBe(SessionSide.Configuration);
    }

    [Fact]
    public async Task IDN_U_164_A_node_that_cannot_read_for_a_minute_says_so_until_it_reads_again()
    {
        _b.MayMissRevocations.ShouldBeTrue("nothing read yet");
        await ReadOnBAsync();
        _b.MayMissRevocations.ShouldBeFalse();

        _databaseOfB.Cut = true;
        for (var i = 0; i < 30; i++)
        {
            _harness.Clock.Advance(SessionRegistry.ReadInterval);
            await ReadOnBAsync();
        }

        _b.MayMissRevocations.ShouldBeFalse("60 s: a failover of the database fits in");
        _harness.Clock.Advance(SessionRegistry.ReadInterval);
        await ReadOnBAsync();
        _b.MayMissRevocations.ShouldBeTrue();
        await ReadOnBAsync();
        _logs.WithEventId(2751).ShouldHaveSingleItem("once per outage, not every 2 s");
        _logs.WithEventId(2752).ShouldHaveSingleItem();

        _databaseOfB.Cut = false;
        await ReadOnBAsync();
        _b.MayMissRevocations.ShouldBeFalse();
        _logs.WithEventId(2753).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task IDN_U_165_A_single_node_makes_every_revocation_itself_and_reads_once()
    {
        using var single = new SessionRegistry(_databaseOfB, _harness.Clock, ownership: new SingleNodeWorkOwnership());
        using var loader = new SessionRegistryLoader(single, _harness.Clock);
        await loader.StartAsync(Ct);
        await loader.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _databaseOfB.Opened.ShouldBe(1);

        _databaseOfB.Cut = true;
        _harness.Clock.Advance(TimeSpan.FromHours(1));
        single.MayMissRevocations.ShouldBeFalse();
    }

    [Fact]
    public async Task IDN_U_166_A_node_of_a_cluster_reads_every_two_seconds()
    {
        await _loaderOfB.StartAsync(Ct);
        await Eventually.UntilAsync(() => _b.IsLoaded, ct: Ct);
        var session = await SignInOnAAsync();
        await _a.RevokeAsync(session.Id, "Signed out", null, Ct);

        // The loop may not wait yet when the clock moves: move it until the read has happened.
        await Eventually.UntilAsync(
            () =>
            {
                _harness.Clock.Advance(TimeSpan.FromMilliseconds(100));
                return _b.IsRevoked(session.Id);
            },
            ct: Ct);
        await _loaderOfB.StopAsync(Ct);
    }

    private async Task ReadOnBAsync() => await _loaderOfB.ReadOnceAsync(Ct);

    private SessionRegistry Registry(IDbContextFactory<IdentityDbContext> database) =>
        new(database, _harness.Clock, ownership: new TestWorkOwnership(), databaseClock: _databaseClock);

    private async Task<Session> SignInOnAAsync(SessionSide side = SessionSide.Operation)
    {
        var now = _harness.Clock.GetUtcNow();
        var session = new Session(SessionId.New(), UserId.New(), ClientKind.Desktop, "inst-" + Guid.NewGuid().ToString("N"), null, null, null, null, now, now, now.AddDays(7), null, null, Side: side);
        await _a.RegisterNewSessionAsync(session, Ct);
        return session;
    }

    private static User UserOf(Session session) => new(
        session.UserId, "token.user", "Token User", null, null, "en", null,
        UserKind.Person, true, false, AuthSource.Local, null, null, null, null,
        new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1);

    private sealed class SkewedDatabaseClock(TimeProvider clock) : IDatabaseClock
    {
        public TimeSpan Ahead { get; set; }

        public Task<DateTimeOffset> NowAsync(IdentityDbContext db, CancellationToken ct) => Task.FromResult(clock.GetUtcNow() + Ahead);
    }

    /// <summary>The way of one node to the database, which can be cut.</summary>
    private sealed class CuttableFactory(IDbContextFactory<IdentityDbContext> inner) : IDbContextFactory<IdentityDbContext>
    {
        public bool Cut { get; set; }

        public int Opened { get; private set; }

        public IdentityDbContext CreateDbContext()
        {
            Opened++;
            return Cut ? throw new TimeoutException("The database does not answer.") : inner.CreateDbContext();
        }

        public Task<IdentityDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
