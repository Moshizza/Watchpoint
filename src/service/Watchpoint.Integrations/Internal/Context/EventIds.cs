using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>The record ids of events the integrated system names with a key (INT S7): the same event has the same id, also after a restart.</summary>
internal static class EventIds
{
    /// <summary>
    /// The id of an event. The connection is part of it, so none can hide the event of another; the payload is, so two events the
    /// system gave the same key and time are both recorded.
    /// </summary>
    /// <returns>A UUID v8: the source time (48 bits) as in a v7, then the hash. The version says that the time is not the one of receipt.</returns>
    public static Guid Of(ConnectionId connection, DeviceKey device, string eventPath, string key, DateTimeOffset sourceTime, IReadOnlyDictionary<string, WpValue>? payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(connection.Value.ToByteArray(bigEndian: true));
        Append(hash, device.ServerNativeId);
        Append(hash, device.NativeId);
        Append(hash, eventPath);
        Append(hash, key);

        // As exact as the link to an integration host carries it.
        Append(hash, sourceTime.UtcTicks / TimeSpan.TicksPerMicrosecond);
        foreach (var (name, value) in (payload ?? new Dictionary<string, WpValue>()).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Append(hash, name);
            Append(hash, JsonSerializer.SerializeToUtf8Bytes(value));
        }

        var id = hash.GetHashAndReset().AsSpan(0, 16);
        Span<byte> time = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(time, Math.Max(0, sourceTime.ToUnixTimeMilliseconds()));
        time[2..].CopyTo(id);
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }

    private static void Append(IncrementalHash hash, string text) => Append(hash, Encoding.UTF8.GetBytes(text));

    // With its length, so that no two fields can be read as two others.
    private static void Append(IncrementalHash hash, byte[] bytes)
    {
        Append(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void Append(IncrementalHash hash, long number)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, number);
        hash.AppendData(bytes);
    }
}
