using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Licensing.Internal.Requests;

/// <summary>
/// The Ed25519 key that signs this installation's requests (spec LIC §8): one per cluster, made at the first use. The
/// private key is only in the secrets vault; the database row holds the public key and which secret is the one.
/// </summary>
internal sealed class InstallationKey(IDbContextFactory<LicensingDbContext> dbFactory, ISecretVault vault, IAuditSink audit)
{
    private static readonly SecretOwner _owner = new("Licensing", null);

    /// <summary>Signs <paramref name="document"/> into a request file.</summary>
    public Task<Result<string>> SignFileAsync(string document, UserId? user, CancellationToken ct) =>
        UseAsync((publicKey, privateKey) => LicenceRequestFile.Write(document, publicKey, privateKey), user, ct);

    /// <summary>The signed body of a check-in; <see langword="null"/> when the key cannot be had.</summary>
    public async Task<string?> SignCheckInAsync(JsonObject fields, CancellationToken ct)
    {
        var element = JsonSerializer.SerializeToElement(fields);
        var signed = await UseAsync((publicKey, privateKey) => LicenceRequestFile.SignCheckIn(element, publicKey, privateKey), null, ct)
            .ConfigureAwait(false);
        return signed.IsSuccess ? signed.Value : null;
    }

    /// <summary>The signature of a text in base64. The caller sees to it that the text can be nothing else, e.g. no request for a licence.</summary>
    public Task<Result<string>> SignAsync(byte[] content, CancellationToken ct) =>
        UseAsync((_, privateKey) => Convert.ToBase64String(Signatures.Sign(content, privateKey)), null, ct);

    private delegate string Signing(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> privateKey);

    // A key the vault no longer has (restored or replaced) is made again, audited; any other failure of the vault keeps it
    // and refuses.
    private async Task<Result<string>> UseAsync(Signing sign, UserId? user, CancellationToken ct)
    {
        var row = await CurrentAsync(ct).ConfigureAwait(false) ?? await CreateAsync(null, user, ct).ConfigureAwait(false);
        if (row is null)
        {
            return Unavailable();
        }

        var read = await ReadAsync(row, ct).ConfigureAwait(false);
        if (!read.IsSuccess && read.Error.Code.Value == SecretsErrors.NotFoundCode)
        {
            row = await CreateAsync(row, user, ct).ConfigureAwait(false);
            if (row is null)
            {
                return Unavailable();
            }

            read = await ReadAsync(row, ct).ConfigureAwait(false);
        }

        if (!read.IsSuccess)
        {
            return Unavailable();
        }

        using var secret = read.Value;
        return secret.Use(key => sign(Convert.FromBase64String(row.PublicKey), key));
    }

    private Task<Result<SecretValue>> ReadAsync(InstallationKeyRecord row, CancellationToken ct) =>
        vault.ReadAsync(SecretId.From(row.SecretId), _owner, "sign a licence request", ct);

    private static Error Unavailable() => Error.Create(ErrorKind.Unprocessable, LicensingErrors.RequestKeyUnavailable);

    private async Task<InstallationKeyRecord?> CurrentAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.InstallationKeys.FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a key: the first one, or the replacement of <paramref name="lost"/>. When another node did so at the same
    /// moment, that one is the installation's and ours is thrown away; <see langword="null"/> when the vault stores none.
    /// </summary>
    private async Task<InstallationKeyRecord?> CreateAsync(InstallationKeyRecord? lost, UserId? user, CancellationToken ct)
    {
        var (publicKey, privateKey) = Signatures.NewKeyPair();
        var created = await vault.CreateAsync("Licensing installation key", SecretKind.PrivateKey, _owner, privateKey, null, ct)
            .ConfigureAwait(false);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
        if (!created.IsSuccess)
        {
            return null;
        }

        var row = new InstallationKeyRecord { Id = 1, SecretId = created.Value.Value, PublicKey = Convert.ToBase64String(publicKey) };
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var stored = false;
        if (lost is null)
        {
            db.InstallationKeys.Add(row);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                stored = true;
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                if (!await db.InstallationKeys.AnyAsync(ct).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
        else
        {
            // Only the row that was read is replaced.
            stored = await db.InstallationKeys.Where(k => k.SecretId == lost.SecretId).ExecuteUpdateAsync(
                set => set.SetProperty(k => k.SecretId, row.SecretId).SetProperty(k => k.PublicKey, row.PublicKey), ct)
                .ConfigureAwait(false) == 1;
        }

        if (!stored)
        {
            await vault.DeleteAsync(created.Value, _owner, CancellationToken.None).ConfigureAwait(false);
            return await db.InstallationKeys.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        if (lost is not null)
        {
            using var details = JsonDocument.Parse($$"""{"publicKey":"{{row.PublicKey}}"}""");
            await audit.WriteAsync(new AuditRecord(new AuditAction("licence.installationKeyReplaced"), AuditOutcome.Success,
                user is { } by ? AuditActor.User(by.Value, by.ToString()) : AuditActor.System("licensing"), [], null, details.RootElement.Clone(), AuditSeverity.Sensitive),
                CancellationToken.None).ConfigureAwait(false);
        }

        return row;
    }
}
