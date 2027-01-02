using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Contacts;

/// <summary>The verified addresses of users: only these are used for notifications (spec NOT §5).</summary>
internal sealed class VerifiedAddresses(IDbContextFactory<NotificationsDbContext> factory)
{
    private static readonly IReadOnlySet<(Guid, ChannelKind, string)> _none = new HashSet<(Guid, ChannelKind, string)>();

    /// <summary>The verified (user, channel, address) triples of the users; for push the address is the user, when there is a phone.</summary>
    /// <param name="users">The users.</param>
    /// <param name="skip">Skip the lookup (verification messages use unverified addresses).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The triples.</returns>
    public async Task<IReadOnlySet<(Guid User, ChannelKind Channel, string Address)>> GetAsync(IReadOnlyCollection<Guid> users, bool skip, CancellationToken ct)
    {
        if (skip || users.Count == 0)
        {
            return _none;
        }

        var ids = users.Distinct().ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Verifications.AsNoTracking().Where(v => ids.Contains(v.UserId) && v.VerifiedAt != null).ToListAsync(ct).ConfigureAwait(false);
        var withPhone = await db.PushPhones.AsNoTracking().Where(p => ids.Contains(p.UserId)).Select(p => p.UserId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(r => (r.UserId, (ChannelKind)r.Channel, r.Address)).Concat(withPhone.Select(u => (u, ChannelKind.Push, u.ToString()))).ToHashSet();
    }
}

/// <summary>
/// Verification of a user's own e-mail address or phone (spec NOT §5): a 6-digit code sent to the address (kind
/// <c>contact.verification</c>, the only kind that uses unverified addresses), valid 15 minutes, 5 wrong attempts at most. Changing the
/// address in the profile makes it unverified again (verification is bound to the address).
/// </summary>
internal sealed class ContactVerification(
    IDbContextFactory<NotificationsDbContext> factory,
    IUserDirectory users,
    INotificationService notifications,
    IOptions<NotificationsOptions> options,
    TimeProvider time)
{
    public async Task<Result> StartAsync(UserId user, ChannelKind channel, CancellationToken ct)
    {
        if (Address(user, channel) is not { } address)
        {
            return Error.Unprocessable(NotificationErrors.RecipientNoAddress, ("channel", channel.ToString().ToLowerInvariant()));
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var now = time.GetUtcNow();
        var lifetime = options.Value.VerificationCodeLifetime;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var row = await db.Verifications.AsTracking().FirstOrDefaultAsync(v => v.UserId == user.Value && v.Channel == (short)channel, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new VerificationRecord { UserId = user.Value, Channel = (short)channel };
                db.Verifications.Add(row);
            }

            row.Address = address;
            row.CodeHash = Hash(user, channel, code);
            row.ExpiresAt = now + lifetime;
            row.Attempts = 0;
            row.VerifiedAt = null;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var model = NotificationsJson.Element(new System.Text.Json.Nodes.JsonObject
        {
            ["verification"] = new System.Text.Json.Nodes.JsonObject
            {
                ["code"] = code,
                ["expiresInMinutes"] = (int)lifetime.TotalMinutes,
                ["channel"] = channel.ToString().ToLowerInvariant(),
            },
        });
        var sent = await notifications.SendAsync(new NotificationRequest(NotificationKind.ContactVerification, [new RecipientRef.User(user)], [channel], null, model,
            NotificationPriority.Critical, new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Notifications", user))), ct).ConfigureAwait(false);
        return sent.TryGetValue(out _, out var error) ? Result.Success() : Result.Failure(error);
    }

    public async Task<Result> ConfirmAsync(UserId user, ChannelKind channel, string code, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Verifications.AsTracking().FirstOrDefaultAsync(v => v.UserId == user.Value && v.Channel == (short)channel, ct).ConfigureAwait(false);
        if (row?.CodeHash is null || row.ExpiresAt is not { } expires || expires <= now || Address(user, channel) != row.Address)
        {
            return Error.Unprocessable(NotificationErrors.VerificationExpired);
        }

        if (row.Attempts >= options.Value.VerificationMaxAttempts)
        {
            return Error.Create(ErrorKind.TooManyRequests, NotificationErrors.VerificationTooManyAttempts);
        }

        var expected = Convert.FromHexString(row.CodeHash);
        var actual = Convert.FromHexString(Hash(user, channel, code ?? string.Empty));
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            row.Attempts++;
            var exhausted = row.Attempts >= options.Value.VerificationMaxAttempts;
            if (exhausted)
            {
                row.CodeHash = null;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return exhausted
                ? Error.Create(ErrorKind.TooManyRequests, NotificationErrors.VerificationTooManyAttempts)
                : Error.Unprocessable(NotificationErrors.VerificationInvalidCode, ("attemptsLeft", options.Value.VerificationMaxAttempts - row.Attempts));
        }

        row.CodeHash = null;
        row.ExpiresAt = null;
        row.VerifiedAt = now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Result.Success();
    }

    private string? Address(UserId user, ChannelKind channel) => users.Get(user).TryGetValue(out var u, out _)
        ? channel switch
        {
            ChannelKind.Email => u.Email,
            ChannelKind.Sms => u.Phone,
            _ => null,
        }
        : null;

    private static string Hash(UserId user, ChannelKind channel, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Value.ToString("N") + ":" + (int)channel + ":" + code)));
}
