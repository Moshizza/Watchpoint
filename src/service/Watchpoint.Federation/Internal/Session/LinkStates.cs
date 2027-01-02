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
        var open = (await db.OpenErasures.ToListAsync(ct).ConfigureAwait(false)).CountBy(o => o.LinkId).ToDictionary();
        return [.. (await db.LinkStates.ToListAsync(ct).ConfigureAwait(false)).Select(s =>
        {
            var alive = IsAlive(s, now);
            return new FederationConnection(FederationLinkId.From(s.LinkId), alive, s.Connected && !alive ? s.SeenAt ?? s.Since : s.Since,
                s.Connected && !alive ? FedErrors.LinkSilentCode : s.Reason, s.Node, s.PeerVersion, s.ClockDifferenceMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null, open.GetValueOrDefault(s.LinkId));
        })];
    }

    /// <summary>Takes the link for a new session.</summary>
    /// <returns>The number of the session; <see langword="null"/> when there is no such link any more.</returns>
    public async Task<long?> BeginAsync(FederationLinkId link, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        var inserted = false;
        while (true)
        {
            var last = await db.LinkStates.Where(s => s.LinkId == link.Value).Select(s => (long?)s.Session).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (last is null)
            {
                if (inserted)
                {
                    return null;
                }

                inserted = true;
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
            .SetProperty(s => s.Connected, true).SetProperty(s => s.Since, now).SetProperty(s => s.SeenAt, now).SetProperty(s => s.Reason, (string?)null).SetProperty(s => s.Said, false)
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
    public Task<bool> EndedAsync(FederationLinkId link, long session, Ending ending, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var (reason, said) = (ending.Reason, ending.Said);
        return UpdateAsync(s => s.LinkId == link.Value && s.Session == session, u => u
            .SetProperty(s => s.Connected, false).SetProperty(s => s.Since, now).SetProperty(s => s.Reason, reason).SetProperty(s => s.Said, said), ct);
    }

    /// <summary>Gets the number of the last session, to name it after an attempt that failed.</summary>
    public async Task<long> LastAsync(FederationLinkId link, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.LinkStates.Where(s => s.LinkId == link.Value).Select(s => (long?)s.Session).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? 0;
    }

    /// <summary>
    /// No session came about. It changes nothing when there is one all the same, on another node or from another call; and that nobody answers does not replace
    /// what the other site said itself: a site that ended a link closes its port next. The time stays when it was not connected before either.
    /// </summary>
    /// <param name="link">The link.</param>
    /// <param name="last">The newest session before the attempt.</param>
    /// <param name="ending">Why there is none.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task FailedAsync(FederationLinkId link, long last, Ending ending, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (await db.LinkStates.SingleOrDefaultAsync(s => s.LinkId == link.Value, ct).ConfigureAwait(false) is not { } state)
        {
            await InsertAsync(db, link, ending.Reason, ct).ConfigureAwait(false);
            return;
        }

        if (state.Session != last || IsAlive(state, now))
        {
            return;
        }

        var (reason, said) = state.Said && !ending.Said && ending.Reason is FedErrors.LinkUnreachableCode or FedErrors.LinkLostCode or FedErrors.LinkSilentCode
            ? (state.Reason, true)
            : (ending.Reason, ending.Said);
        var (seen, since) = (state.SeenAt, state.Connected ? now : state.Since);
        await db.LinkStates.Where(s => s.LinkId == link.Value && s.Session == last && s.SeenAt == seen).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Since, since).SetProperty(s => s.Connected, false).SetProperty(s => s.Reason, reason).SetProperty(s => s.Said, said)
            .SetProperty(s => s.Node, site.Node), ct).ConfigureAwait(false);
    }

    /// <summary>This site and every site whose data reaches it: what a central above it must not be among (spec FED §4).</summary>
    /// <param name="heard">What the children connected to this node said last.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The sites.</returns>
    public async Task<IReadOnlySet<Guid>> SitesBelowAsync(IReadOnlyDictionary<FederationLinkId, IReadOnlySet<Guid>> heard, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        var below = new HashSet<Guid> { site.Id.Value };
        foreach (var state in await db.LinkStates.ToListAsync(ct).ConfigureAwait(false))
        {
            var link = FederationLinkId.From(state.LinkId);
            if (links.Find(link)?.Link is { Role: FederationRole.Central, Status: not FederationLinkStatus.Revoked })
            {
                below.UnionWith(heard.GetValueOrDefault(link) ?? (IEnumerable<Guid>)(JsonSerializer.Deserialize<Guid[]>(state.Sites) ?? []));
            }
        }

        return below;
    }

    private static bool IsAlive(LinkStateRecord state, DateTimeOffset now) => state.Connected && now - (state.SeenAt ?? state.Since) < _silent;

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
