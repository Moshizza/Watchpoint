using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Identity.Internal.Configuration;

/// <summary>The version of a user's configured fields (spec IDN §4.1): 52 bits of a hash, the same on every node and after a restart.</summary>
internal static class UserDocumentVersion
{
    /// <summary>The version.</summary>
    /// <param name="user">The user.</param>
    /// <returns>At least 1.</returns>
    public static long Of(User user)
    {
        // A JSON array of the fields in a fixed order: no field can run into the next one.
        var fields = new[]
        {
            user.Login, user.DisplayName, user.Email, user.Phone, user.Language, user.TimeZone, user.Kind.ToString(), user.Enabled ? "1" : "0", user.Administrator ? "1" : "0",
            user.AuthSource.ToString(), user.ExternalId, user.ExternalProvider, Text(user.ValidFrom), Text(user.ValidUntil),
            string.Join(',', user.AllowedClients.Order()), JsonSerializer.Serialize(user.AllowedWorkstations), Text(user.SessionPolicy.MaxConcurrentSessions),
            Text(user.SessionPolicy.IdleLock.Ticks), Text(user.SessionPolicy.MaxSessionLength.Ticks), user.Mfa.ToString(), user.Notes,
        };
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields));
        return Math.Max(1, BinaryPrimitives.ReadInt64BigEndian(hash) & 0xF_FFFF_FFFF_FFFF);
    }

    /// <summary>An instant as the database keeps it: UTC, whole milliseconds (spec STO §6.2).</summary>
    /// <param name="value">The instant.</param>
    /// <returns>The stored instant.</returns>
    public static DateTimeOffset? Stored(DateTimeOffset? value) =>
        value is { } v ? new DateTimeOffset(v.UtcTicks - (v.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero) : null;

    private static string? Text(DateTimeOffset? value) => Stored(value) is { } v ? Text(v.UtcTicks) : null;

    private static string Text(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
