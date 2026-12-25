using Watchpoint.Kernel.Ids;

namespace Watchpoint.State.Internal;

/// <summary>When the owner last saw a property, and whether it is stale there.</summary>
/// <param name="Path">The property.</param>
/// <param name="Sequence">The record of its value: a node that holds another value leaves it out.</param>
/// <param name="LastSeen">When the value was last observed.</param>
/// <param name="Stale">Whether the owner marked it stale.</param>
internal readonly record struct SharedProperty(PropertyPath Path, long Sequence, DateTimeOffset LastSeen, bool Stale);

/// <summary>What the log does not tell about an entity.</summary>
/// <param name="Id">The device or server.</param>
/// <param name="LastContact">Its last contact, when it is later than its last change of connectivity.</param>
/// <param name="Properties">The properties that are stale or were seen after their record.</param>
internal sealed record SharedEntity(Guid Id, DateTimeOffset? LastContact, IReadOnlyList<SharedProperty> Properties);

/// <summary>A message of the owner of a partition to the other nodes (spec STA §8.5): the state that is not in the event log.</summary>
/// <param name="Fence">The fencing token of the owner's lease: the higher one is right.</param>
/// <param name="Entities">The entities with something to tell.</param>
internal sealed record SharedState(ulong Fence, IReadOnlyList<SharedEntity> Entities)
{
    private const byte Version = 1;

    /// <summary>Writes entities as messages of a limited size.</summary>
    /// <param name="fence">The fencing token.</param>
    /// <param name="entities">The entities.</param>
    /// <param name="maxBytes">The size after which a message ends; the entity that reaches it is still in it.</param>
    /// <returns>The messages; at least one, which tells the lease of the owner.</returns>
    public static IEnumerable<byte[]> Write(ulong fence, IEnumerable<SharedEntity> entities, int maxBytes)
    {
        var body = new Body();
        foreach (var entity in entities)
        {
            if (body.Length >= maxBytes)
            {
                yield return body.Close(fence);
                body.Dispose();
                body = new Body();
            }

            body.Add(entity);
        }

        yield return body.Close(fence);
        body.Dispose();
    }

    /// <summary>Reads a message.</summary>
    /// <param name="message">The message.</param>
    /// <returns>What it says, or <see langword="null"/> when another version of the software wrote it.</returns>
    /// <exception cref="IOException">It is damaged.</exception>
    public static SharedState? Read(ReadOnlyMemory<byte> message)
    {
        using var reader = new BinaryReader(new MemoryStream(message.ToArray(), writable: false));
        if (reader.ReadByte() != Version)
        {
            return null;
        }

        var fence = reader.ReadUInt64();
        var paths = new List<PropertyPath>();
        var entities = new List<SharedEntity>();
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var id = new Guid(reader.ReadBytes(16));
            var contact = reader.ReadInt64();
            var properties = new List<SharedProperty>();
            for (var more = reader.Read7BitEncodedInt(); more > 0; more--)
            {
                var index = reader.Read7BitEncodedInt();
                if (index == paths.Count)
                {
                    paths.Add(PropertyPath.FromTrusted(reader.ReadString()));
                }

                properties.Add(new SharedProperty(paths[index], reader.Read7BitEncodedInt64(), Time(reader.ReadInt64()), reader.ReadBoolean()));
            }

            entities.Add(new SharedEntity(id, contact == 0 ? null : Time(contact), properties));
        }

        return new SharedState(fence, entities);
    }

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);

    /// <summary>The entities of one message; a path is written once and then named by its number.</summary>
    private sealed class Body : IDisposable
    {
        private readonly MemoryStream _stream = new();
        private readonly BinaryWriter _writer;
        private readonly Dictionary<PropertyPath, int> _paths = [];
        private int _count;

        public Body() => _writer = new BinaryWriter(_stream);

        public long Length => _stream.Length;

        public void Dispose() => _writer.Dispose();

        public void Add(SharedEntity entity)
        {
            _count++;
            _writer.Write(entity.Id.ToByteArray());
            _writer.Write(entity.LastContact?.UtcTicks ?? 0L);
            _writer.Write7BitEncodedInt(entity.Properties.Count);
            foreach (var property in entity.Properties)
            {
                var known = _paths.TryGetValue(property.Path, out var index);
                index = known ? index : _paths.Count;
                _writer.Write7BitEncodedInt(index);
                if (!known)
                {
                    _paths[property.Path] = index;
                    _writer.Write(property.Path.Value);
                }

                _writer.Write7BitEncodedInt64(property.Sequence);
                _writer.Write(property.LastSeen.UtcTicks);
                _writer.Write(property.Stale);
            }
        }

        public byte[] Close(ulong fence)
        {
            using var message = new MemoryStream((int)_stream.Length + 16);
            using var writer = new BinaryWriter(message);
            writer.Write(Version);
            writer.Write(fence);
            writer.Write(_count);
            writer.Flush();
            _writer.Flush();
            _stream.WriteTo(message);
            return message.ToArray();
        }
    }
}
