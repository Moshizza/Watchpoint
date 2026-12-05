using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Events.Internal;

/// <summary>Ids of derived records: the same source record always yields the same id, so a replay does not duplicate them (spec PIP §7.4).</summary>
internal static class DeterministicId
{
    /// <summary>Derives an id from a source record id and a discriminator.</summary>
    /// <param name="source">The source record id.</param>
    /// <param name="discriminator">What is derived, e.g. <c>health.wentOffline</c>.</param>
    /// <returns>A version 8 style UUID.</returns>
    public static Guid From(Guid source, string discriminator)
    {
        Span<byte> input = stackalloc byte[16 + 256];
        source.TryWriteBytes(input);
        var n = Encoding.UTF8.GetBytes(discriminator, input[16..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input[..(16 + n)], hash);
        Span<byte> id = stackalloc byte[16];
        hash[..16].CopyTo(id);
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }
}
