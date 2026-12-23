using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;

namespace Watchpoint.Identity.Tests;

/// <summary>The synchronous reads of the directory come from the user cache, never a synchronous connection open (#272).</summary>
public sealed class UserCacheTests : IDisposable
{
    private const string Password = "ValidPassword123!";
    private static readonly ChangeContext _ctx = new(null, "test");
    private readonly AsyncOnlyConnections _guard = new();
    private readonly TestIdentityHarness _harness;

    public UserCacheTests()
    {
        _harness = new TestIdentityHarness(interceptor: _guard);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task IDN_U_135_Synchronous_reads_never_open_a_connection_synchronously()
    {
        var (directory, refresher, _) = CachedDirectory();
        var alice = (await directory.CreateAsync(new NewUser("alice", "Alice Martin"), Password, _ctx, Ct)).Value;
        await directory.CreateAsync(new NewUser("bob", "Bob Durand"), Password, _ctx, Ct);

        // Watchpoint's data sources refuse a synchronous open (PostgresDataSources). Before the load a read is refused, and opens none.
        _guard.Armed = true;
        Should.Throw<InvalidOperationException>(() => directory.Get(alice));
        Should.Throw<InvalidOperationException>(() => directory.FindByLogin("alice"));
        Should.Throw<InvalidOperationException>(() => directory.Query(new UserQuery(), new PageRequest(10)));

        // The loads read asynchronously; the reads are then served from memory.
        await refresher.RefreshOnceAsync(Ct);
        _harness.SessionRegistry.IsRevoked(SessionId.New()).ShouldBeFalse();
        directory.Get(alice).Value.DisplayName.ShouldBe("Alice Martin");
        directory.FindByLogin(" ALICE ").Value.Id.ShouldBe(alice);
        directory.FindByLogin("nobody").IsSuccess.ShouldBeFalse();
        directory.Query(new UserQuery(Text: "dur"), new PageRequest(10)).Items.Select(u => u.Login).ShouldBe(["bob"]);
        directory.Query(new UserQuery(), new PageRequest(10)).Items.Select(u => u.Login).ShouldBe(["alice", "bob"]);
        directory.Query(new UserQuery(Enabled: false), new PageRequest(10)).Items.ShouldBeEmpty();
        directory.Query(new UserQuery(), new PageRequest(1)).Items.Count.ShouldBe(1);

        // Writes keep the cache current at once, still without a synchronous open.
        var carol = (await directory.CreateAsync(new NewUser("carol", "Carol"), Password, _ctx, Ct)).Value;
        directory.Get(carol).Value.Login.ShouldBe("carol");
        (await directory.UpdateAsync(alice, new UserUpdate(DisplayName: "Alice M."), directory.Get(alice).Value.Version, _ctx, Ct)).IsSuccess.ShouldBeTrue();
        directory.Get(alice).Value.DisplayName.ShouldBe("Alice M.");
        (await directory.DeleteAsync(carol, _ctx, Ct)).IsSuccess.ShouldBeTrue();
        directory.Get(carol).IsSuccess.ShouldBeFalse();
        directory.FindByLogin("carol").IsSuccess.ShouldBeFalse();
        _guard.SynchronousOpens.ShouldBe(0);
    }

    [Fact]
    public async Task IDN_U_146_A_password_sign_in_updates_the_cached_user()
    {
        var bob = (await _harness.UserDirectory.CreateAsync(new NewUser("bob", "Bob Durand"), Password, _ctx, Ct)).Value;
        (await _harness.CreateAuthService().SignInLocalAsync(new SignInRequest("bob", Password, new ClientContext(ClientKind.Desktop, "d-1")), Ct)).IsSuccess.ShouldBeTrue();

        // The sign-in wrote the row: its new version is the one the next update needs.
        var cached = _harness.UserDirectory.Get(bob).Value;
        cached.LastSignInAt.ShouldBe(_harness.Clock.GetUtcNow());
        (await _harness.UserDirectory.UpdateAsync(bob, new UserUpdate(DisplayName: "Bob D."), cached.Version, _ctx, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_136_Cache_follows_the_writes_of_another_node_and_announces_them()
    {
        var (here, refresher, cache) = CachedDirectory();
        var (elsewhere, elsewhereRefresher, _) = CachedDirectory();
        await refresher.RefreshOnceAsync(Ct);
        await elsewhereRefresher.RefreshOnceAsync(Ct);
        await _harness.SessionRegistry.LoadAsync(Ct);
        _guard.Armed = true;
        var changes = new List<(UserId, string)>();
        here.Changed += (_, e) => changes.Add((e.UserId, e.ChangeType));
        var refreshRequests = 0;
        cache.RefreshRequested += () => refreshRequests++;

        // Created on another node: unknown here until a refresh, and the miss asks for one (at most one pending).
        var dave = (await elsewhere.CreateAsync(new NewUser("dave", "Dave"), Password, _ctx, Ct)).Value;
        here.Get(dave).IsSuccess.ShouldBeFalse();
        here.FindByLogin("dave").IsSuccess.ShouldBeFalse();
        refreshRequests.ShouldBe(1);
        await refresher.RefreshOnceAsync(Ct);
        here.Get(dave).Value.Enabled.ShouldBeTrue();
        changes.ShouldBe([(dave, "Created")]);

        // Disabled elsewhere: the refresh announces it (the rights evaluator rebuilds on Changed).
        (await elsewhere.UpdateAsync(dave, new UserUpdate(Enabled: false), elsewhere.Get(dave).Value.Version, _ctx, Ct)).IsSuccess.ShouldBeTrue();
        await refresher.RefreshOnceAsync(Ct);
        here.Get(dave).Value.Enabled.ShouldBeFalse();
        changes[^1].ShouldBe((dave, "Updated"));

        // Nothing changed: nothing announced.
        await refresher.RefreshOnceAsync(Ct);
        changes.Count.ShouldBe(2);

        (await elsewhere.DeleteAsync(dave, _ctx, Ct)).IsSuccess.ShouldBeTrue();
        await refresher.RefreshOnceAsync(Ct);
        here.Get(dave).IsSuccess.ShouldBeFalse();
        changes[^1].ShouldBe((dave, "Deleted"));

        // A local write announces itself once, from the directory (not again from the next refresh).
        var erin = (await here.CreateAsync(new NewUser("erin", "Erin"), Password, _ctx, Ct)).Value;
        await refresher.RefreshOnceAsync(Ct);
        changes.Count(c => c.Item1 == erin).ShouldBe(1);
        _guard.SynchronousOpens.ShouldBe(0);
    }

    /// <summary>A directory with its own cache over the harness database, as one node composes it.</summary>
    private (UserDirectory Directory, UserCacheRefresher Refresher, UserCache Cache) CachedDirectory()
    {
        var cache = new UserCache(_harness.DbFactory);
        var directory = new UserDirectory(_harness.DbFactory, _harness.SessionRegistry, _harness.PasswordPolicy, _harness.FastHasher, _harness.Clock,
            _harness.LockoutService, auditor: _harness.Auditor, cache: cache);
        return (directory, new UserCacheRefresher(cache, directory, _harness.Clock), cache);
    }

    /// <summary>Refuses synchronous connection opens once armed, like Watchpoint's PostgreSQL data sources.</summary>
    private sealed class AsyncOnlyConnections : DbConnectionInterceptor
    {
        private int _synchronousOpens;

        public bool Armed { get; set; }

        public int SynchronousOpens => _synchronousOpens;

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
