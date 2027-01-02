using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Session;

/// <summary>
/// How each link stands, in the database, so that every node can say it. Each session has a number, one more than the last one of its link: what an older
/// session still wants to write, on a node that does not know yet that it was replaced, is refused.
/// </summary>
internal sealed class LinkStates(IDbContextFactory<FederationDbContext> databases, LinkStore links, LocalSite site, TimeProvider time) : IFederationConnections
{
    /// <summary>A node that died cannot say so: without a sign for so long its session is over.</summary>
    private static readonly TimeSpan _silent = TimeSpan.FromSeconds(60);

    public async Task<IReadOnlyList<FederationConnection>> ReadAsync(CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return [.. (await db.LinkStates.ToListAsync(ct).ConfigureAwait(false)).Select(s =>
        {
            var alive = s.Connected && now - (s.SeenAt ?? s.Since) < _silent;
            return new FederationConnection(FederationLinkId.From(s.LinkId), alive, s.Connected && !alive ? s.SeenAt ?? s.Since : s.Since,
                s.Connected && !alive ? FedErrors.LinkSilentCode : s.Reason, s.Node, s.PeerVersion, s.ClockDifferenceMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        })];
    }

    /// <summary>Takes the link for a new session.</summary>
    /// <returns>The number of the session.</returns>
    public async Task<long> BeginAsync(FederationLinkId link, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        while (true)
        {
            var last = await db.LinkStates.Where(s => s.LinkId == link.Value).Select(s => (long?)s.Session).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (last is null)
            {
                await InsertAsync(db, link, FedErrors.LinkUnreachableCode, ct).ConfigureAwait(false);
            }
            else if (await db.LinkStates.Where(s => s.LinkId == link.Value && s.Session == last).ExecuteUpdateAsync(u => u.SetProperty(s => s.Session, last + 1), ct).ConfigureAwait(false) == 1)
            {
                return last.Value + 1;
            }
        }
    }

    public Task<bool> ConnectedAsync(FederationLinkId link, long session, string version, int protocol, TimeSpan clock, IEnumerable<Guid> sites, CancellationToken ct)
    {
        var (now, ms, below) = (time.GetUtcNow(), (long)clock.TotalMilliseconds, JsonSerializer.Serialize(sites));
        return UpdateAsync(s => s.LinkId == link.Value && s.Session == session, u => u
            .SetProperty(s => s.Connected, true).SetProperty(s => s.Since, now).SetProperty(s => s.SeenAt, now).SetProperty(s => s.Reason, (string?)null)
            .SetProperty(s => s.Node, site.Node).SetProperty(s => s.PeerVersion, version).SetProperty(s => s.Protocol, protocol).SetProperty(s => s.ClockDifferenceMs, ms)
            .SetProperty(s => s.Sites, below), ct);
    }

    /// <returns>Whether the session is still the newest of its link.</returns>
    public Task<bool> SeenAsync(FederationLinkId link, long session, DateTimeOffset at, TimeSpan clock, CancellationToken ct)
    {
        var ms = (long)clock.TotalMilliseconds;
        return UpdateAsync(s => s.LinkId == link.Value && s.Session == session, u => u.SetProperty(s => s.SeenAt, at).SetProperty(s => s.ClockDifferenceMs, ms), ct);
    }

    public Task<bool> SitesAsync(FederationLinkId link, long session, IEnumerable<Guid> sites, CancellationToken ct)
    {
        var below = JsonSerializer.Serialize(sites);
        return UpdateAsync(s => s.LinkId == link.Value && s.Session == session, u => u.SetProperty(s => s.Sites, below), ct);
    }

    /// <summary>A session is over.</summary>
    public Task<bool> EndedAsync(FederationLinkId link, long session, string reason, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return UpdateAsync(s => s.LinkId == link.Value && s.Session == session, u => u
            .SetProperty(s => s.Connected, false).SetProperty(s => s.Since, now).SetProperty(s => s.Reason, reason), ct);
    }

    /// <summary>No session came about. The time stays when it was not connected before either.</summary>
    public async Task FailedAsync(FederationLinkId link, string reason, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (!await UpdateAsync(s => s.LinkId == link.Value, u => u
                .SetProperty(s => s.Since, s => s.Connected ? now : s.Since).SetProperty(s => s.Connected, false).SetProperty(s => s.Reason, reason).SetProperty(s => s.Node, site.Node), ct)
            .ConfigureAwait(false))
        {
            await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
            await InsertAsync(db, link, reason, ct).ConfigureAwait(false);
        }
    }

    /// <summary>This site and every site whose data reaches it: what a central above it must not be among (spec FED §4).</summary>
    public async Task<IReadOnlySet<Guid>> SitesBelowAsync(CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        var below = new HashSet<Guid> { site.Id.Value };
        foreach (var state in await db.LinkStates.ToListAsync(ct).ConfigureAwait(false))
        {
            if (links.Find(FederationLinkId.From(state.LinkId))?.Link is { Role: FederationRole.Central, Status: not FederationLinkStatus.Revoked })
            {
                below.UnionWith(JsonSerializer.Deserialize<Guid[]>(state.Sites) ?? []);
            }
        }

        return below;
    }

    private async Task<bool> UpdateAsync(Expression<Func<LinkStateRecord, bool>> which, Action<UpdateSettersBuilder<LinkStateRecord>> set, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.LinkStates.Where(which).ExecuteUpdateAsync(set, ct).ConfigureAwait(false) == 1;
    }

    private async Task InsertAsync(FederationDbContext db, FederationLinkId link, string reason, CancellationToken ct)
    {
        db.LinkStates.Add(new LinkStateRecord { LinkId = link.Value, Node = site.Node, Since = time.GetUtcNow(), Reason = reason });
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (links.Find(link) is not null)
        {
            // Another node was faster: the row is there.
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
