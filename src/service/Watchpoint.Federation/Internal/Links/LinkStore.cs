using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Federation.Internal.Links;

/// <summary>A link with the CA that its other site is known by.</summary>
/// <param name="Link">The link.</param>
/// <param name="PeerCa">The CA certificate (DER), once paired.</param>
internal sealed record LinkEntry(FederationLink Link, byte[]? PeerCa);

/// <summary>The links: stored in the configuration database, kept in memory on each node (spec STO §7.4).</summary>
internal sealed class LinkStore(IDbContextFactory<FederationDbContext> databases, ILogger<LinkStore> logger) : IFederationLinks, IDisposable
{
    // One write or read at a time: what was read before a write of this node never replaces what it wrote.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<LinkEntry> _entries = [];

    public event Action? Changed;

    public IReadOnlyList<LinkEntry> Entries => _entries;

    public IReadOnlyList<FederationLink> All => [.. _entries.Select(e => e.Link)];

    public LinkEntry? Find(FederationLinkId id) => _entries.FirstOrDefault(e => e.Link.Id == id);

    public async Task ReloadAsync(CancellationToken ct)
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

        Changed?.Invoke();
    }

    public Task<Result<FederationLink>> AddAsync(LinkRecord record, CancellationToken ct) =>
        WriteAsync(FederationLinkId.From(record.Id), (db, _) =>
        {
            db.Links.Add(record);
            return Task.FromResult(Result.Success());
        }, ct);

    /// <summary>Changes a link as it is in the database now.</summary>
    /// <param name="id">The link.</param>
    /// <param name="expected">The version the caller saw, or <see langword="null"/> for any.</param>
    /// <param name="change">Changes the record, or says why not.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The changed link.</returns>
    public Task<Result<FederationLink>> ChangeAsync(FederationLinkId id, long? expected, Func<LinkRecord, Result> change, CancellationToken ct) =>
        WriteAsync(id, async (db, token) =>
        {
            var record = await db.Links.AsTracking().SingleOrDefaultAsync(l => l.Id == id.Value, token).ConfigureAwait(false);
            if (record is null)
            {
                return FedErrors.LinkNotFound(id);
            }

            return expected is { } version && version != record.RowVersion ? Conflict(version, record.RowVersion) : change(record);
        }, ct);

    public async Task<Result> DeleteAsync(FederationLinkId id, Func<LinkRecord, Result> check, CancellationToken ct)
    {
        var deleted = await WriteAsync(id, async (db, token) =>
        {
            var record = await db.Links.AsTracking().SingleOrDefaultAsync(l => l.Id == id.Value, token).ConfigureAwait(false);
            if (record is null)
            {
                return FedErrors.LinkNotFound(id);
            }

            var allowed = check(record);
            if (allowed.IsSuccess)
            {
                db.Links.Remove(record);
            }

            return allowed;
        }, ct, gone: true).ConfigureAwait(false);
        return deleted.IsSuccess ? Result.Success() : deleted.Error;
    }

    public void Dispose() => _gate.Dispose();

    private async Task<Result<FederationLink>> WriteAsync(FederationLinkId id, Func<FederationDbContext, CancellationToken, Task<Result>> write, CancellationToken ct, bool gone = false)
    {
        FederationLink? written;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
            var allowed = await write(db, ct).ConfigureAwait(false);
            if (!allowed.IsSuccess)
            {
                return allowed.Error;
            }

            var peer = db.ChangeTracker.Entries<LinkRecord>().Select(e => e.Entity).FirstOrDefault();
            written = gone ? Entry(peer!).Link : null;
            try
            {
                // From here on nobody who asked can break it off: what is stored is also known here, and its caller goes on.
                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.InnerException is DbUpdateConcurrencyException)
            {
                // Another node was faster.
                return Conflict(peer!.RowVersion - 1, peer.RowVersion);
            }
            catch (DbUpdateException) when (peer is { PeerSiteId: not null, RevokedAt: null })
            {
                // Another node paired with the same site at the same time: the index allows one link between two sites.
                db.ChangeTracker.Clear();
                if (!await db.Links.AnyAsync(l => l.PeerSiteId == peer.PeerSiteId && l.RevokedAt == null && l.Id != peer.Id, CancellationToken.None).ConfigureAwait(false))
                {
                    throw;
                }

                return FedErrors.LinkExists(peer.PeerName ?? string.Empty);
            }

            db.ChangeTracker.Clear();
            try
            {
                await ReadAsync(db, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Whatever the database says now: the link is stored.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                FederationLog.NotReadAgain(logger, ex, id.Value);
                _entries = [.. _entries.Where(e => e.Link.Id != id), .. gone ? Array.Empty<LinkEntry>() : [Entry(peer!)]];
            }

            written ??= Find(id)?.Link ?? Entry(peer!).Link;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
        return written;
    }

    private async Task ReadAsync(FederationDbContext db, CancellationToken ct) =>
        // Ordered here: SQLite cannot order by a time.
        _entries = [.. (await db.Links.ToListAsync(ct).ConfigureAwait(false)).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Select(Entry)];

    private static Error Conflict(long expected, long actual) =>
        CommonErrors.VersionConflict(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), actual.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static LinkEntry Entry(LinkRecord r) => new(
        new FederationLink(
            FederationLinkId.From(r.Id), r.Name, (FederationRole)r.Role, (FederationLinkStatus)r.Status, r.Dials, JsonSerializer.Deserialize<string[]>(r.Addresses) ?? [],
            r is { PeerSiteId: { } site, PeerCa: { } ca } ? new FederationPeer(SiteId.From(site), r.PeerName ?? string.Empty, LinkTrust.Fingerprint(ca)) : null,
            r.IdentityUserId is { } user ? UserId.From(user) : null, r.InvitationExpiresAt, r.CreatedAt, r.PairedAt, r.RevokedAt, r.RowVersion) { Filter = FilterRules.Read(r.Filter) },
        r.PeerCa);
}
