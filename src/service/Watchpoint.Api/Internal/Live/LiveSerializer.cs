using System.Buffers;
using MessagePack;
using MessagePack.Resolvers;

namespace Watchpoint.Api.Internal.Live;

/// <summary>MessagePack form of snapshot and delta items (spec API §8.3): attribute-annotated DTOs only, no contractless resolver.</summary>
internal static class LiveSerializer
{
    public static MessagePackSerializerOptions Options { get; } = MessagePackSerializerOptions.Standard.WithResolver(StandardResolver.Instance);

    /// <summary>Serialises <paramref name="items"/> as a MessagePack array, each by its runtime type.</summary>
    public static byte[] SerializeItems(IReadOnlyList<object> items)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(items.Count);
        foreach (var item in items)
        {
            MessagePackSerializer.Serialize(item.GetType(), ref writer, item, Options);
        }

        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads back an array written by <see cref="SerializeItems"/> as items of <typeparamref name="T"/>.</summary>
    public static T[] Deserialize<T>(ReadOnlyMemory<byte> bytes) => MessagePackSerializer.Deserialize<T[]>(bytes, Options);
}
