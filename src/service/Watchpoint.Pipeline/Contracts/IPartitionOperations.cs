using System.Security.Cryptography;

namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Runs named operations on the worker of a partition, whichever node runs it (spec PIP §8.3): requests of people on what a partition
/// holds, such as the acknowledgement of an alarm. The caller has checked the rights; the handler checks the state.
/// </summary>
public interface IPartitionOperations
{
    /// <summary>
    /// Runs an operation and waits until its records are in the log. The same operation again (same id, within
    /// <see cref="PartitionOperation.Remembered"/>) is not run a second time, also when another node owns the partition by then.
    /// </summary>
    /// <param name="partition">The partition, 0…63.</param>
    /// <param name="name">The name of the operation, see <see cref="IPartitionOperationHandler.Name"/>.</param>
    /// <param name="id">The id of the operation; a repeat has the same.</param>
    /// <param name="request">What the handler gets.</param>
    /// <param name="ct">Cancels waiting; an operation that already started still completes.</param>
    /// <returns>The answer of the handler.</returns>
    /// <exception cref="PipelineException"><c>pipeline.operation.not_confirmed</c>: it may have run, repeat it with the same id;
    /// <c>pipeline.operation.not_taken</c>: no node took it, it did not run and will not;
    /// <c>pipeline.operation.not_yet</c>: the same, because the handler answered "not yet".</exception>
    Task<PartitionOperationResult> InvokeAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct);
}

/// <summary>The answer to an operation.</summary>
/// <param name="Body">What the handler answered.</param>
/// <param name="Here">Whether it ran on this node, which therefore already has its effect.</param>
public sealed record PartitionOperationResult(ReadOnlyMemory<byte> Body, bool Here);

/// <summary>Runs the operations of one name on the worker of their partition.</summary>
public interface IPartitionOperationHandler
{
    /// <summary>Gets the name, unique in the service, e.g. <c>alarms.action</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Gets the kinds of records that tell a single node, after a restart, that it did an operation already, e.g. <c>alarm.*</c>; empty when nobody asks for the same
    /// operation again after a restart. A node in a cluster looks at all records of the partition.
    /// </summary>
    IReadOnlyList<string> RepeatedKinds => [];

    /// <summary>
    /// Gets a value indicating whether it runs without a look into the log first: for what must not wait for the log, such as an alarm that comes up. When the worker holds
    /// records for a log that is away, it runs as soon as they are written, however late. <see cref="PartitionOperation.IsRecorded"/> tells nothing then: the handler knows
    /// from the state of the partition what an earlier owner did (<see cref="Knows"/>). A single node answers when it ran; in a cluster the answer waits for the record as always, because
    /// another node may take the partition before, and whoever asked has to ask again. A record that the log refuses for good is not waited for.
    /// </summary>
    bool AtOnce => false;

    /// <summary>
    /// Whether the state of a partition in a cluster tells all that an earlier owner did within <see cref="PartitionOperation.Remembered"/>. When not, an operation that
    /// is <see cref="AtOnce"/> waits for the log like the others. Any thread.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <returns>Whether it does.</returns>
    bool Knows(int partition) => true;

    /// <summary>
    /// Runs an operation. The ids of the records it emits come from <see cref="PartitionOperation.RecordId"/>, and what is
    /// <see cref="PartitionOperation.IsRecorded"/> already is answered as done.
    /// </summary>
    /// <param name="context">The partition.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>
    /// The answer. <see langword="null"/>: not yet, because this node does not know enough so far; nothing was changed. The operation counts as not taken: it is
    /// asked again, and in the end the caller gets <c>pipeline.operation.not_yet</c>.
    /// </returns>
    PartitionOperationAnswer? Run(PartitionContext context, PartitionOperation operation);
}

/// <summary>What a handler answers.</summary>
/// <param name="Body">The answer for the caller.</param>
/// <param name="Written">For records that are not emitted to the partition: ends with whether they are in their stream.</param>
/// <param name="Refused">
/// Called on the worker when the log refused an emitted record for good, perhaps one of another work: the handler takes back what it changed for records that are not in the log.
/// What is <see cref="IPartitionOperationHandler.AtOnce"/> counts as done all the same.
/// </param>
public sealed record PartitionOperationAnswer(ReadOnlyMemory<byte> Body, Task<bool>? Written = null, Action? Refused = null);

/// <summary>An operation as its handler gets it.</summary>
/// <param name="id">The id.</param>
/// <param name="request">What the caller sent.</param>
/// <param name="recorded">The records an earlier owner of the partition may have written for it.</param>
public sealed class PartitionOperation(Guid id, ReadOnlyMemory<byte> request, IReadOnlySet<Guid>? recorded = null)
{
    /// <summary>How long a repeat is recognised.</summary>
    public static readonly TimeSpan Remembered = TimeSpan.FromMinutes(10);

    /// <summary>Gets the id; a repeat has the same.</summary>
    public Guid Id { get; } = id;

    /// <summary>Gets what the caller sent.</summary>
    public ReadOnlyMemory<byte> Request { get; } = request;

    /// <summary>Whether an earlier owner of the partition already wrote a record of this operation.</summary>
    /// <param name="recordId">The id of the record.</param>
    /// <returns>Whether it is in the log.</returns>
    public bool IsRecorded(Guid recordId) => recorded?.Contains(recordId) == true;

    /// <summary>The id of a record of an operation: the same on every node and at every repeat.</summary>
    /// <param name="operation">The operation.</param>
    /// <param name="subject">What the record is about, e.g. the alarm.</param>
    /// <param name="index">The number of the record among those of the operation about the subject; the ids are in this order.</param>
    /// <returns>The id.</returns>
    public static Guid RecordId(Guid operation, Guid subject, int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, 0xFFF);
        Span<byte> source = stackalloc byte[32];
        operation.TryWriteBytes(source, bigEndian: true, out _);
        subject.TryWriteBytes(source[16..], bigEndian: true, out _);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(source, hash);
        var bytes = hash[..16];
        bytes[6] = (byte)(0x80 | (index >> 8));
        bytes[7] = (byte)index;
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
