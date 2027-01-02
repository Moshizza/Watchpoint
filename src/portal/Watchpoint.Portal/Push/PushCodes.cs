using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Push;

/// <summary>The text that the administrator of the site pastes into the product, and until when it is good.</summary>
internal sealed record PushCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>The key that the push relay knows (spec PSH §3.1). It makes no licence and answers no check-in.</summary>
internal sealed class PushKey
{
    private readonly byte[]? _key;

    public PushKey(IOptions<PortalOptions> options)
    {
        var settings = options.Value.PushRelay;
        Id = settings.KeyId;
        if (Id.Length == 0 || settings.Key.Trim() is not { Length: > 0 } text)
        {
            return;
        }

        var key = new byte[33];
        if (!Convert.TryFromBase64String(text, key, out var length) || length != 32)
        {
            throw new InvalidOperationException("Portal:PushRelay:Key must be a key of 32 bytes in base64.");
        }

        _key = key[..32];
        CryptographicOperations.ZeroMemory(key);
    }

    public string Id { get; }

    public bool IsSet => _key is not null;

    public byte[] Value => _key ?? throw new InvalidOperationException("Portal:PushRelay:Key and Portal:PushRelay:KeyId are not set.");
}

/// <summary>Gives the codes with which sites register with the push relay (spec LPT §8.1).</summary>
internal sealed class PushCodes(PortalDbContext db, PushKey key, TimeProvider time)
{
    private static readonly TimeSpan _good = TimeSpan.FromDays(7);

    /// <summary>A code for an installation that the person sees and that has a licence. Nobody else can use it: it names the installation's key.</summary>
    public async Task<Outcome<PushCode>> CreateAsync(Actor actor, string installationId, CancellationToken ct)
    {
        if (await db.Installations.Where(i => i.Id == installationId && db.OrganisationsOf(actor).Any(o => o.Id == i.CustomerId))
            .Select(i => new { i.PublicKey, i.CustomerId }).SingleOrDefaultAsync(ct) is not { } installation)
        {
            return Problems.NotFound;
        }

        if (!key.IsSet)
        {
            return Problems.PushUnavailable;
        }

        if (await db.NewestLicences().Where(l => l.InstallationId == installationId && l.RevokedAt == null).Select(l => l.LicenceId).SingleOrDefaultAsync(ct) is not { } licence)
        {
            return Problems.PushNoLicence;
        }

        var now = time.GetUtcNow();
        var registration = new PushRegistration(licence, installationId, installation.PublicKey, now, now + _good);
        db.Record(now, actor.UserId, "push.code", null, installation.CustomerId, new { installation = installationId });
        await db.SaveChangesAsync(ct);
        return new PushCode(PushRegistrationCode.Sign(registration, key.Id, key.Value), registration.ExpiresAt);
    }
}
