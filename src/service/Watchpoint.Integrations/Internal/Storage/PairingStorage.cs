using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Watchpoint.Integrations.Internal.Storage;

/// <summary>
/// A row of <c>wp_integrations.host_pairing_codes</c> (IHO §8): a remote host pairing code, stored as the SHA-256 of the
/// normalised code (never the code), with the host id it will pair as.
/// </summary>
internal sealed class PairingCodeRecord
{
    public string CodeHash { get; set; } = string.Empty;

    public Guid HostId { get; set; }

    public string? Name { get; set; }

    public string? ExpectedMachine { get; set; }

    public Guid CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public int FailedAttempts { get; set; }

    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>A row of <c>wp_integrations.revoked_host_certificates</c>: the certificate of a deleted remote host, kept until it expires.</summary>
internal sealed class RevokedHostCertificateRecord
{
    public string Thumbprint { get; set; } = string.Empty;

    public Guid HostId { get; set; }

    public DateTimeOffset RevokedAt { get; set; }

    public DateTimeOffset NotAfter { get; set; }
}

[DbContext(typeof(IntegrationsPostgresDbContext))]
[Migration("20261210000000_RemoteHosts")]
internal sealed class RemoteHostsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "cert_previous_thumbprint", schema: "wp_integrations", table: "hosts", type: "text", nullable: true);

        migrationBuilder.CreateTable(
            name: "host_pairing_codes",
            schema: "wp_integrations",
            columns: table => new
            {
                code_hash = table.Column<string>(type: "text", nullable: false),
                host_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "text", nullable: true),
                expected_machine = table.Column<string>(type: "text", nullable: true),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
                failed_attempts = table.Column<int>(type: "integer", nullable: false),
                used_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_host_pairing_codes", x => x.code_hash));

        migrationBuilder.CreateTable(
            name: "revoked_host_certificates",
            schema: "wp_integrations",
            columns: table => new
            {
                thumbprint = table.Column<string>(type: "text", nullable: false),
                host_id = table.Column<Guid>(type: "uuid", nullable: false),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
                not_after = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_revoked_host_certificates", x => x.thumbprint));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "revoked_host_certificates", schema: "wp_integrations");
        migrationBuilder.DropTable(name: "host_pairing_codes", schema: "wp_integrations");
        migrationBuilder.DropColumn(name: "cert_previous_thumbprint", schema: "wp_integrations", table: "hosts");
    }
}

/// <summary>A stored pairing code.</summary>
internal sealed record PairingCodeRow(string CodeHash, Guid HostId, string? Name, string? ExpectedMachine, Guid CreatedBy, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, int FailedAttempts, DateTimeOffset? UsedAt);

/// <summary>Pairing codes and revoked host certificates (IHO §8, §14).</summary>
internal interface IPairingRepository
{
    Task AddCodeAsync(PairingCodeRow row, CancellationToken ct);

    Task<PairingCodeRow?> FindCodeAsync(string codeHash, CancellationToken ct);

    /// <summary>
    /// Marks the code used when it is unused, unexpired and under <paramref name="maxFailures"/> failed attempts, in one statement:
    /// of two concurrent requests with the same code, only one gets <see langword="true"/>.
    /// </summary>
    Task<bool> ConsumeCodeAsync(string codeHash, DateTimeOffset now, int maxFailures, CancellationToken ct);

    /// <summary>Counts a refused request made with a valid code; returns the new count.</summary>
    Task<int> FailCodeAsync(string codeHash, CancellationToken ct);

    /// <summary>Deletes codes that expired before <paramref name="before"/> and revoked certificates past their end.</summary>
    Task PurgeAsync(DateTimeOffset before, CancellationToken ct);

    Task RevokeAsync(IReadOnlyList<string> thumbprints, Guid hostId, DateTimeOffset revokedAt, DateTimeOffset notAfter, CancellationToken ct);

    Task<IReadOnlyList<string>> RevokedAsync(CancellationToken ct);
}

/// <summary>Pairing codes in the configuration store.</summary>
internal sealed class EfPairingRepository(IDbContextFactory<IntegrationsDbContext> factory) : IPairingRepository
{
    public async Task AddCodeAsync(PairingCodeRow row, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.PairingCodes.Add(new PairingCodeRecord
        {
            CodeHash = row.CodeHash,
            HostId = row.HostId,
            Name = row.Name,
            ExpectedMachine = row.ExpectedMachine,
            CreatedBy = row.CreatedBy,
            CreatedAt = row.CreatedAt,
            ExpiresAt = row.ExpiresAt,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<PairingCodeRow?> FindCodeAsync(string codeHash, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var r = await db.PairingCodes.AsNoTracking().FirstOrDefaultAsync(c => c.CodeHash == codeHash, ct).ConfigureAwait(false);
        return r is null ? null : new PairingCodeRow(r.CodeHash, r.HostId, r.Name, r.ExpectedMachine, r.CreatedBy, r.CreatedAt, r.ExpiresAt, r.FailedAttempts, r.UsedAt);
    }

    public async Task<bool> ConsumeCodeAsync(string codeHash, DateTimeOffset now, int maxFailures, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PairingCodes
            .Where(c => c.CodeHash == codeHash && c.UsedAt == null && c.ExpiresAt > now && c.FailedAttempts < maxFailures)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct).ConfigureAwait(false) == 1;
    }

    public async Task<int> FailCodeAsync(string codeHash, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.PairingCodes.Where(c => c.CodeHash == codeHash)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.FailedAttempts, c => c.FailedAttempts + 1), ct).ConfigureAwait(false);
        return await db.PairingCodes.Where(c => c.CodeHash == codeHash).Select(c => c.FailedAttempts).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task PurgeAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.PairingCodes.Where(c => c.ExpiresAt < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.RevokedHostCertificates.Where(c => c.NotAfter < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    public async Task RevokeAsync(IReadOnlyList<string> thumbprints, Guid hostId, DateTimeOffset revokedAt, DateTimeOffset notAfter, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var known = await db.RevokedHostCertificates.Where(c => thumbprints.Contains(c.Thumbprint)).Select(c => c.Thumbprint).ToListAsync(ct).ConfigureAwait(false);
        db.RevokedHostCertificates.AddRange(thumbprints.Except(known, StringComparer.Ordinal)
            .Select(t => new RevokedHostCertificateRecord { Thumbprint = t, HostId = hostId, RevokedAt = revokedAt, NotAfter = notAfter }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> RevokedAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.RevokedHostCertificates.AsNoTracking().Select(c => c.Thumbprint).ToListAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Pairing codes in memory (tests, and nodes without a configuration store).</summary>
internal sealed class InMemoryPairingRepository : IPairingRepository
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PairingCodeRow> _codes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _revoked = new(StringComparer.Ordinal);

    public Task AddCodeAsync(PairingCodeRow row, CancellationToken ct)
    {
        lock (_lock)
        {
            _codes.Add(row.CodeHash, row);
        }

        return Task.CompletedTask;
    }

    public Task<PairingCodeRow?> FindCodeAsync(string codeHash, CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult(_codes.GetValueOrDefault(codeHash));
        }
    }

    public Task<bool> ConsumeCodeAsync(string codeHash, DateTimeOffset now, int maxFailures, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_codes.TryGetValue(codeHash, out var row) || row.UsedAt is not null || row.ExpiresAt <= now || row.FailedAttempts >= maxFailures)
            {
                return Task.FromResult(false);
            }

            _codes[codeHash] = row with { UsedAt = now };
            return Task.FromResult(true);
        }
    }

    public Task<int> FailCodeAsync(string codeHash, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_codes.TryGetValue(codeHash, out var row))
            {
                return Task.FromResult(0);
            }

            _codes[codeHash] = row with { FailedAttempts = row.FailedAttempts + 1 };
            return Task.FromResult(row.FailedAttempts + 1);
        }
    }

    public Task PurgeAsync(DateTimeOffset before, CancellationToken ct)
    {
        lock (_lock)
        {
            foreach (var hash in _codes.Where(c => c.Value.ExpiresAt < before).Select(c => c.Key).ToList())
            {
                _codes.Remove(hash);
            }

            foreach (var thumbprint in _revoked.Where(c => c.Value < before).Select(c => c.Key).ToList())
            {
                _revoked.Remove(thumbprint);
            }
        }

        return Task.CompletedTask;
    }

    public Task RevokeAsync(IReadOnlyList<string> thumbprints, Guid hostId, DateTimeOffset revokedAt, DateTimeOffset notAfter, CancellationToken ct)
    {
        lock (_lock)
        {
            foreach (var thumbprint in thumbprints)
            {
                _revoked[thumbprint] = notAfter;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> RevokedAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. _revoked.Keys]);
        }
    }
}
