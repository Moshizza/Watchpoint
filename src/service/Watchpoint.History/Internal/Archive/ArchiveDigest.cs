using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Archive;

/// <summary>Counts rows and hashes the values of every column in order: two digests are equal when the rows are.</summary>
internal sealed class ArchiveDigest : IDisposable
{
    private readonly IncrementalHash[] _columns;

    public ArchiveDigest(int columns) => _columns = [.. Enumerable.Range(0, columns).Select(_ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256))];

    public long Rows { get; private set; }

    public void Add(HistoryArchiveRows rows)
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            Add(_columns[i], rows.Columns[i], rows.Count);
        }

        Rows += rows.Count;
    }

    /// <summary>The number of rows and the hash of each column; ends the digest.</summary>
    public string Finish() => Rows + ":" + string.Join(',', _columns.Select(c => Convert.ToHexStringLower(c.GetHashAndReset())));

    public void Dispose()
    {
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    private static void Add(IncrementalHash hash, Array column, int count)
    {
        // A flag before every value: an empty text is not a missing one.
        Span<byte> buffer = stackalloc byte[17];
        for (var i = 0; i < count; i++)
        {
            var length = 0;
            string? text = null;
            switch (column)
            {
                case DateTime?[] v when v[i] is { } time: BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], time.Ticks); length = 8; break;
                case Guid?[] v when v[i] is { } id: id.TryWriteBytes(buffer[1..]); length = 16; break;
                case long?[] v when v[i] is { } integer: BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], integer); length = 8; break;
                case double?[] v when v[i] is { } number: BinaryPrimitives.WriteDoubleLittleEndian(buffer[1..], number); length = 8; break;
                case bool?[] v when v[i] is { } flag: buffer[1] = flag ? (byte)1 : (byte)0; length = 1; break;
                case string?[] v when v[i] is { } value: text = value; BinaryPrimitives.WriteInt32LittleEndian(buffer[1..], value.Length); length = 4; break;
                default: break;
            }

            buffer[0] = length == 0 ? (byte)0 : (byte)1;
            hash.AppendData(buffer[..(length + 1)]);
            if (text is not null)
            {
                hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan()));
            }
        }
    }
}
