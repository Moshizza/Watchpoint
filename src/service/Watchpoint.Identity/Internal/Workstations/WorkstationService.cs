using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Lockout;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Identity.Internal.Workstations;

/// <summary>Workstation store, enrolment codes, revocation list and certificate check (spec IDN §12.1).</summary>
internal sealed class WorkstationService(
    IDbContextFactory<IdentityDbContext> dbFactory,
    ISiteCertificateService certificates,
    ISessionRegistry sessions,
    IdentityAuditor auditor,
    SignInRateLimiter rateLimiter,
    TimeProvider clock,
    ILogger<WorkstationService>? logger = null) : IWorkstationService
{
    /// <summary>Crockford base32 (no I, L, O, U).</summary>
    internal const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    internal const int CodeLength = 12;

    internal static readonly TimeSpan CertificateValidity = TimeSpan.FromDays(730);

    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    private static readonly string[] _operatingSystems = ["win32", "linux", "darwin"];

    private readonly ILogger _logger = logger ?? NullLogger<WorkstationService>.Instance;

    public async Task<Result<EnrolmentCode>> CreateEnrolmentCodeAsync(string? name, int validMinutes, UserId actor, CancellationToken ct)
    {
        var fields = new List<FieldError>();
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (name is { Length: > 100 })
        {
            fields.Add(FieldError.Create("/name", CommonErrorCodes.ValueTooLong, ("max", 100)));
        }

        if (validMinutes is < 5 or > 1440)
        {
            fields.Add(FieldError.Create("/validMinutes", CommonErrorCodes.ValueOutOfRange, ("min", 5), ("max", 1440)));
        }

        if (fields.Count > 0)
        {
            return Error.Validation(CommonErrorCodes.ValidationFailed.Value, fields);
        }

        var canonical = RandomNumberGenerator.GetString(Alphabet, CodeLength);
        var now = clock.GetUtcNow();
        var expiresAt = now.AddMinutes(validMinutes);
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            // Codes long expired are of no use, not even to tell "used" from "unknown" (the answer is the same).
            var stale = now.AddDays(-1);
            var old = (await db.WorkstationEnrolmentCodes.ToListAsync(ct).ConfigureAwait(false)).Where(c => c.ExpiresAt < stale).ToList();
            db.WorkstationEnrolmentCodes.RemoveRange(old);
            db.WorkstationEnrolmentCodes.Add(new WorkstationEnrolmentCodeEntity
            {
                CodeHash = Hash(canonical),
                Name = name,
                CreatedBy = actor,
                CreatedAt = now,
                ExpiresAt = expiresAt,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await auditor.RecordAsync("identity.workstationCodeCreated", IdentityAuditOutcome.Success, actor, null, IdentityAuditSeverity.Normal, ct, null,
            ("name", name), ("expiresAt", expiresAt.ToString("o", CultureInfo.InvariantCulture))).ConfigureAwait(false);
        return new EnrolmentCode(Display(canonical), expiresAt);
    }

    public async Task<Result<EnrolledWorkstation>> EnrollAsync(WorkstationEnrolment request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The sign-in limit per address (no login: the code is not one, and guessing codes is what it slows down).
        if (!rateLimiter.TryAcquire(request.RemoteIp, string.Empty))
        {
            return IdentityErrors.RateLimited();
        }

        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        if (Normalize(request.Code) is not { } canonical)
        {
            return WorkstationErrors.InvalidCode();
        }

        // The CSR is checked before the code is looked at, so that its answer says nothing about the code.
        var id = Guid.NewGuid();
        var issued = await certificates.IssueFromCsrAsync(request.CsrPem,
            new CertificateRequestSpec(id.ToString(), [], [], CertificateUsage.Client, CertificateValidity), ct).ConfigureAwait(false);
        if (!issued.TryGetValue(out var certificate, out _))
        {
            return WorkstationErrors.InvalidCsr();
        }

        using (certificate)
        {
            var hash = Hash(canonical);
            var now = clock.GetUtcNow();
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var code = await db.WorkstationEnrolmentCodes.AsNoTracking().FirstOrDefaultAsync(c => c.CodeHash == hash, ct).ConfigureAwait(false);
            if (code is null || code.UsedAt is not null || code.ExpiresAt <= now)
            {
                return WorkstationErrors.InvalidCode();
            }

            var workstation = new WorkstationEntity
            {
                Id = id,
                Name = code.Name ?? request.Name.Trim(),
                Os = request.Os,
                OsVersion = string.IsNullOrWhiteSpace(request.OsVersion) ? null : request.OsVersion.Trim(),
                ShellVersion = request.ShellVersion.Trim(),
                ClientInstanceId = request.ClientInstanceId,
                EnrolledAt = now,
                EnrolledBy = code.CreatedBy,
                CertificateSerial = certificate.SerialNumber,
                CertificateNotAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime()),
            };

            await using (var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                // Consumed only while still unused: of two enrolments racing for one code, one wins.
                var consumed = await db.WorkstationEnrolmentCodes
                    .Where(c => c.CodeHash == hash && c.UsedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.UsedAt, now).SetProperty(c => c.WorkstationId, id), ct).ConfigureAwait(false);
                if (consumed != 1)
                {
                    return WorkstationErrors.InvalidCode();
                }

                db.Workstations.Add(workstation);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }

            IdentityLog.WorkstationEnrolled(_logger, id, workstation.Name, code.CreatedBy.Value);
            await auditor.RecordAsync("identity.workstationEnrolled", IdentityAuditOutcome.Success, code.CreatedBy, null, IdentityAuditSeverity.Normal, ct, null,
                ("workstationId", id.ToString()), ("name", workstation.Name), ("os", workstation.Os), ("shellVersion", workstation.ShellVersion)).ConfigureAwait(false);
            return new EnrolledWorkstation(id, certificate.ExportCertificatePem(), workstation.CertificateNotAfter);
        }
    }

    public async Task<IReadOnlyList<Workstation>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var all = await db.Workstations.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return [.. all.OrderByDescending(w => w.EnrolledAt).ThenBy(w => w.Id)
            .Select(w => new Workstation(w.Id, w.Name, w.Os, w.OsVersion, w.ShellVersion, w.EnrolledAt, w.EnrolledBy, w.LastSeenAt, w.CertificateNotAfter, w.RevokedAt))];
    }

    public async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Workstations.AsNoTracking().Where(w => ids.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, ct).ConfigureAwait(false);
    }

    public async Task<Result> RevokeAsync(Guid id, UserId actor, CancellationToken ct)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var workstation = await db.Workstations.AsTracking().FirstOrDefaultAsync(w => w.Id == id, ct).ConfigureAwait(false);
            if (workstation is null)
            {
                return WorkstationErrors.NotFound(id);
            }

            if (workstation.RevokedAt is not null)
            {
                return Result.Success();
            }

            workstation.RevokedAt = clock.GetUtcNow();
            workstation.RevokedBy = actor;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var key = id.ToString();
        var revoked = await sessions.RevokeWhereAsync(s => string.Equals(s.WorkstationId, key, StringComparison.OrdinalIgnoreCase), "workstation revoked", ct)
            .ConfigureAwait(false);
        IdentityLog.WorkstationRevoked(_logger, id, actor.Value, revoked);
        await auditor.RecordAsync("identity.workstationRevoked", IdentityAuditOutcome.Success, actor, null, IdentityAuditSeverity.Sensitive, ct, null,
            ("workstationId", key), ("sessionsRevoked", revoked.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result<Guid>> AuthenticateAsync(X509Certificate2 certificate, string? shellVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var now = clock.GetUtcNow();
        if (Refusal(certificate, now) is { } reason)
        {
            return Refuse(certificate, reason);
        }

        var id = Guid.Parse(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var workstation = await db.Workstations.AsTracking().FirstOrDefaultAsync(w => w.Id == id, ct).ConfigureAwait(false);
        if (workstation is null)
        {
            return Refuse(certificate, "unknown workstation");
        }

        if (workstation.RevokedAt is not null)
        {
            return Refuse(certificate, "workstation revoked");
        }

        if (!string.Equals(workstation.CertificateSerial, certificate.SerialNumber, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(certificate, "not the certificate issued at enrolment");
        }

        workstation.LastSeenAt = now;
        if (!string.IsNullOrWhiteSpace(shellVersion) && shellVersion.Trim().Length <= 50)
        {
            workstation.ShellVersion = shellVersion.Trim();
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>The canonical code (12 Crockford characters, upper case), or <see langword="null"/> when it cannot be one.</summary>
    internal static string? Normalize(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 40)
        {
            return null;
        }

        var builder = new StringBuilder(CodeLength);
        foreach (var c in code.ToUpperInvariant())
        {
            var mapped = c switch
            {
                '-' or ' ' => '\0',
                'O' => '0',
                'I' or 'L' => '1',
                _ => c,
            };
            if (mapped == '\0')
            {
                continue;
            }

            if (!Alphabet.Contains(mapped, StringComparison.Ordinal))
            {
                return null;
            }

            builder.Append(mapped);
        }

        return builder.Length == CodeLength ? builder.ToString() : null;
    }

    internal static string Hash(string canonical) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(canonical)));

    private static string Display(string canonical) => $"{canonical[..4]}-{canonical[4..8]}-{canonical[8..]}";

    private static Error? Validate(WorkstationEnrolment request)
    {
        var fields = new List<FieldError>();
        Text(request.Code, "/code", 40, fields);
        Text(request.CsrPem, "/csr", 16 * 1024, fields);
        Text(request.Name, "/name", 100, fields);
        Text(request.ShellVersion, "/shellVersion", 50, fields);
        if (!_operatingSystems.Contains(request.Os, StringComparer.Ordinal))
        {
            fields.Add(FieldError.Create("/os", CommonErrorCodes.ValueNotAllowed));
        }

        if (request.OsVersion is { Length: > 100 })
        {
            fields.Add(FieldError.Create("/osVersion", CommonErrorCodes.ValueTooLong, ("max", 100)));
        }

        if (!Guid.TryParse(request.ClientInstanceId, out _))
        {
            fields.Add(FieldError.Create("/clientInstanceId", CommonErrorCodes.ValueInvalidFormat));
        }

        return fields.Count > 0 ? Error.Validation(CommonErrorCodes.ValidationFailed.Value, fields) : null;
    }

    private static void Text(string? value, string path, int max, List<FieldError> fields)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            fields.Add(FieldError.Create(path, CommonErrorCodes.ValueRequired));
        }
        else if (value.Trim().Length > max)
        {
            fields.Add(FieldError.Create(path, CommonErrorCodes.ValueTooLong, ("max", max)));
        }
    }

    /// <summary>Why the certificate itself is refused (before the store is asked), or <see langword="null"/>.</summary>
    private string? Refusal(X509Certificate2 certificate, DateTimeOffset now)
    {
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            return "outside its validity";
        }

        if (!Guid.TryParse(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), out _))
        {
            return "subject is not a workstation id";
        }

        var ca = certificates.GetCaCertificate(); // the service's own instance: not disposed here
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));
        if (!chain.Build(certificate))
        {
            return "chain: " + string.Join("; ", chain.ChainStatus.Select(s => s.Status));
        }

        // A chain of one element is the CA itself presented as a client certificate.
        return chain.ChainElements.Count < 2 ? "the site CA is not a workstation certificate" : null;
    }

    private Error Refuse(X509Certificate2 certificate, string reason)
    {
        IdentityLog.WorkstationCertificateRefused(_logger, certificate.Subject, certificate.SerialNumber, reason);
        return WorkstationErrors.CertificateInvalid();
    }
}
