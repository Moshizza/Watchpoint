using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Licensing.Internal.Requests;

/// <summary>
/// The Ed25519 key that signs this installation's requests (spec LIC §8): one per cluster, made at the first use. The
/// private key is only in the secrets vault; the database row holds the public key and which secret is the one.
/// </summary>
internal sealed class InstallationKey(IDbContextFactory<LicensingDbContext> dbFactory, ISecretVault vault)
{
    private static readonly SecretOwner _owner = new("Licensing", null);

    /// <summary>Signs <paramref name="document"/> into a request file.</summary>
    public async Task<string> SignFileAsync(string document, CancellationToken ct)
    {
        var row = await EnsureAsync(ct).ConfigureAwait(false);
        var read = await vault.ReadAsync(SecretId.From(row.SecretId), _owner, "sign a licence request", ct).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            throw new InvalidOperationException($"The installation key cannot be read: {read.Error.Code.Value}.");
        }

        using var secret = read.Value;
        return secret.Use(key => LicenceRequestFile.Write(document, Convert.FromBase64String(row.PublicKey), key));
    }

    private async Task<InstallationKeyRecord> EnsureAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (await db.InstallationKeys.FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var (publicKey, privateKey) = Signatures.NewKeyPair();
        var created = await vault.CreateAsync("Licensing installation key", SecretKind.PrivateKey, _owner, privateKey, null, ct)
            .ConfigureAwait(false);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
        if (!created.IsSuccess)
        {
            throw new InvalidOperationException($"The installation key cannot be stored: {created.Error.Code.Value}.");
        }

        var row = new InstallationKeyRecord { Id = 1, SecretId = created.Value.Value, PublicKey = Convert.ToBase64String(publicKey) };
        db.InstallationKeys.Add(row);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return row;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.InstallationKeys.FirstOrDefaultAsync(ct).ConfigureAwait(false) is not { } theirs)
            {
                throw;
            }

            // Another node made the key at this moment: that one is the installation's, ours is thrown away.
            await vault.DeleteAsync(created.Value, _owner, CancellationToken.None).ConfigureAwait(false);
            return theirs;
        }
    }
}
