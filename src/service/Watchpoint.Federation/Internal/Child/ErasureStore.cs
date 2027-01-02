using Microsoft.EntityFrameworkCore;
using Watchpoint.Events.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>Something that the centrals of this site must delete.</summary>
/// <param name="Id">Its id, the same each time it is sent.</param>
/// <param name="Before">Everything from up to this time.</param>
/// <param name="Person">The person; <see langword="null"/> for all personal data, and when there was no other site to tell.</param>
/// <param name="Link">The only link it is for, or <see langword="null"/> for all.</param>
internal sealed record Erasure(Guid Id, DateTimeOffset Before, string? Person, FederationLinkId? Link);

/// <summary>What was erased at this site, as it counts for one link.</summary>
internal sealed record ErasedBefore(DateTimeOffset? Before, IReadOnlyList<Erasure> People)
{
    public static ErasedBefore Nothing { get; } = new(null, []);
}

/// <summary>
/// What was erased at this site, until each central has confirmed it and a while longer (spec FED §7): a central that was restored from a backup has it all again. In the database, and the
/// last that this node read or wrote in memory.
/// </summary>
internal sealed class ErasureStore(IDbContextFactory<FederationDbContext> databases, LinkStore links, TimeProvider time) : ISubjectErasureRelay, IDisposable
{
    /// <summary>So long a confirmed one is kept: longer than backups are (spec DEP §9).</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(90);

    // One at a time: what was read before a write of this node never replaces what it wrote.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<Erasure> _all = [];

    public async Task<int> KeepAsync(string person, CancellationToken ct)
    {
        // Also without any link: what the log still has of before must not reach one that is made tomorrow. Then nobody needs to know who it was.
        FederationLinkId[] to = [.. links.All.Where(IsTold).Select(l => l.Id)];
        await AddAsync(to.Length == 0 ? null : person, null, to, ct).ConfigureAwait(false);
        return to.Length;
    }

    /// <summary>Asks the central of one link to delete all personal data it has from this site.</summary>
    public Task WithdrawAsync(FederationLinkId link, CancellationToken ct) => AddAsync(null, link, [link], ct);

    /// <summary>What a central has to be told: nothing of before the link, which it never had.</summary>
    public IReadOnlyList<Erasure> For(FederationLink link) =>
        [.. _all.Where(e => e.Link == link.Id || (e is { Link: null, Person: not null } && !(e.Before < link.PairedAt)))];

    /// <summary>What may not go to a central any more, as this node knows it.</summary>
    public ErasedBefore Before(FederationLinkId link)
    {
        var mine = _all.Where(e => e.Link is not { } only || only == link).ToList();
        return mine.Count == 0 ? ErasedBefore.Nothing : new ErasedBefore(mine.Max(e => e.Before), [.. mine.Where(e => e.Person is not null)]);
    }

    /// <summary>Reads what other nodes wrote.</summary>
    public async Task ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
            await ReadAsync(db, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A central has deleted it.</summary>
    /// <returns>How many it had not confirmed before.</returns>
    public async Task<int> ConfirmedAsync(FederationLinkId link, IReadOnlyCollection<Guid> erasures, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.OpenErasures.Where(o => o.LinkId == link.Value && erasures.Contains(o.ErasureId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How many a central has not confirmed.</summary>
    public async Task<int> OpenAsync(FederationLinkId link, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.OpenErasures.CountAsync(o => o.LinkId == link.Value, ct).ConfigureAwait(false);
    }

    /// <summary>Forgets what nobody has to be told any more, and the person as soon as no link is left that could be.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
            var told = (await db.Links.ToListAsync(ct).ConfigureAwait(false)).Where(l => l is { Role: (short)FederationRole.Child, PeerSiteId: not null, RevokedAt: null }).ToList();
            var open = (await db.OpenErasures.ToListAsync(ct).ConfigureAwait(false)).Where(o => told.Any(l => l.Id == o.LinkId)).Select(o => o.ErasureId).ToHashSet();
            foreach (var erasure in await db.Erasures.AsTracking().ToListAsync(ct).ConfigureAwait(false))
            {
                if (!open.Contains(erasure.Id) && erasure.Before + Kept <= time.GetUtcNow())
                {
                    db.Erasures.Remove(erasure);
                }
                else if (!told.Any(l => !(erasure.Before < l.PairedAt)))
                {
                    erasure.Person = null;
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            await ReadAsync(db, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static bool IsTold(FederationLink link) => link is { Role: FederationRole.Child, Peer: not null, Status: not FederationLinkStatus.Revoked };

    private async Task AddAsync(string? person, FederationLinkId? link, IReadOnlyList<FederationLinkId> to, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var id = Guid.CreateVersion7(now);
            db.Erasures.Add(new ErasureRecord { Id = id, Before = now, Person = person, LinkId = link?.Value });
            db.OpenErasures.AddRange(to.Select(l => new OpenErasureRecord { ErasureId = id, LinkId = l.Value }));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // Counts here from now on, whatever the database says to the next question.
            _all = [.. _all, new Erasure(id, now, person, link)];
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReadAsync(FederationDbContext db, CancellationToken ct) => _all =
        [.. (await db.Erasures.ToListAsync(ct).ConfigureAwait(false)).OrderBy(e => e.Before).ThenBy(e => e.Id).Select(e => new Erasure(e.Id, e.Before, e.Person, e.LinkId is { } l ? FederationLinkId.From(l) : null))];
}
