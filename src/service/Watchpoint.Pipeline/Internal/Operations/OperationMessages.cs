using System.Text;

namespace Watchpoint.Pipeline.Internal.Operations;

/// <summary>What became of one attempt to run an operation.</summary>
internal enum OperationOutcome : byte
{
    /// <summary>It ran, its records are in the log and the body is the handler's answer.</summary>
    Done = 1,

    /// <summary>It did not run and will not.</summary>
    NotTaken = 2,

    /// <summary>It may have run.</summary>
    Unknown = 3,

    /// <summary>The handler failed.</summary>
    Failed = 4,
}

/// <summary>An operation on its way to the owner of a partition (spec PIP §8.3).</summary>
/// <param name="Name">The name.</param>
/// <param name="Id">The id.</param>
/// <param name="Until">The owner does not start it after this time.</param>
/// <param name="Body">The request for the handler.</param>
internal sealed record OperationRequest(string Name, Guid Id, DateTimeOffset Until, ReadOnlyMemory<byte> Body);

/// <summary>The answer of the owner.</summary>
/// <param name="Outcome">What became of it.</param>
/// <param name="Body">The answer of the handler.</param>
internal sealed record OperationReply(OperationOutcome Outcome, ReadOnlyMemory<byte> Body)
{
    /// <summary>Not taken, because the handler does not know enough yet. A node of an earlier version sees "not taken": it does not read the body.</summary>
    public static readonly OperationReply NotYet = new(OperationOutcome.NotTaken, new byte[] { 1 });

    /// <summary>Whether it is <see cref="NotYet"/>.</summary>
    public bool IsNotYet => Outcome == OperationOutcome.NotTaken && Body.Length > 0;
}

/// <summary>The bytes of the two messages: a version, the fields, the body.</summary>
internal static class OperationMessages
{
    private const byte Version = 1;

    public static byte[] Write(OperationRequest request)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(Version);
        writer.Write(request.Name);
        writer.Write(request.Id.ToByteArray());
        writer.Write(request.Until.UtcTicks);
        writer.Write(request.Body.Span);
        writer.Flush();
        return stream.ToArray();
    }

    /// <exception cref="FormatException">The message is not one of this version.</exception>
    public static OperationRequest ReadRequest(ReadOnlyMemory<byte> message) => Read(message, (reader, rest) =>
        new OperationRequest(reader.ReadString(), new Guid(reader.ReadBytes(16)), new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero), rest()));

    public static byte[] Write(OperationReply reply) => [Version, (byte)reply.Outcome, .. reply.Body.Span];

    /// <exception cref="FormatException">The message is not one of this version.</exception>
    public static OperationReply ReadReply(ReadOnlyMemory<byte> message) => Read(message, (reader, rest) =>
        new OperationReply((OperationOutcome)reader.ReadByte(), rest()));

    private static T Read<T>(ReadOnlyMemory<byte> message, Func<BinaryReader, Func<ReadOnlyMemory<byte>>, T> read)
    {
        try
        {
            using var stream = new MemoryStream(message.ToArray());
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            return reader.ReadByte() == Version
                ? read(reader, () => message[(int)stream.Position..])
                : throw new FormatException("Unknown version of an operation message.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            throw new FormatException("Not an operation message.", ex);
        }
    }
}
