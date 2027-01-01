using Watchpoint.Kernel.Results;

namespace Watchpoint.Pipeline.Contracts;

/// <summary>Errors of the pipeline (spec PIP §11).</summary>
public static class PipelineErrors
{
    /// <summary>Code of <see cref="BatchTooLarge"/>.</summary>
    public const string BatchTooLargeCode = "pipeline.batch.too_large";

    /// <summary>Code of <see cref="RecordInvalid"/>.</summary>
    public const string RecordInvalidCode = "pipeline.record.invalid";

    /// <summary>Code of <see cref="OperationNotConfirmed"/>.</summary>
    public const string OperationNotConfirmedCode = "pipeline.operation.not_confirmed";

    /// <summary>The argument of <see cref="OperationFailed"/>.</summary>
    public const string OperationFailedArg = "failed";

    /// <summary>Code of <see cref="OperationNotTaken"/>.</summary>
    public const string OperationNotTakenCode = "pipeline.operation.not_taken";

    /// <summary>Code of <see cref="OperationNotYet"/>.</summary>
    public const string OperationNotYetCode = "pipeline.operation.not_yet";

    /// <summary>Code of <see cref="ObservationSuperseded"/>.</summary>
    public const string ObservationSupersededCode = "pipeline.observation.superseded";

    /// <summary>Code of <see cref="RecordTooLarge"/>.</summary>
    public const string RecordTooLargeCode = "pipeline.record.too_large";

    /// <summary>Code of <see cref="LogUnavailable"/>.</summary>
    public const string LogUnavailableCode = "pipeline.log.unavailable";

    /// <summary>Code of <see cref="StreamIncompatible"/>.</summary>
    public const string StreamIncompatibleCode = "pipeline.stream.incompatible";

    /// <summary>Code of <see cref="StreamTooFewPeers"/>.</summary>
    public const string StreamTooFewPeersCode = "pipeline.stream.too_few_peers";

    /// <summary>Code of <see cref="StreamsNoRoom"/>.</summary>
    public const string StreamsNoRoomCode = "pipeline.stream.no_room";

    /// <summary>Code of <see cref="ObservationMalformed"/>.</summary>
    public const string ObservationMalformedCode = "pipeline.observation.malformed";

    /// <summary>Code of <see cref="TargetUnknown"/>.</summary>
    public const string TargetUnknownCode = "pipeline.target.unknown";

    /// <summary>Code of <see cref="TargetForeign"/>.</summary>
    public const string TargetForeignCode = "pipeline.target.foreign";

    /// <summary>The partition is owned by another node of the cluster (spec CLU §6).</summary>
    public const string PartitionNotOwnedCode = "pipeline.partition.not_owned";

    /// <summary>A newer owner wrote to the partition: this node's lease token is stale (spec CLU §5).</summary>
    public const string FencedOutCode = "cluster.fence.stale_token";

    // What can be over a moment later. Any other error of the log stays as it is, such as a record that is too large.
    private static readonly HashSet<string> _passing = new(StringComparer.Ordinal)
    {
        OperationNotTakenCode, OperationNotYetCode, OperationNotConfirmedCode, LogUnavailableCode, PartitionNotOwnedCode, FencedOutCode,
    };

    /// <summary>Whether it is worth asking again, with the same id: the log or the owner of the partition does not answer now, or has just changed.</summary>
    /// <param name="error">The error.</param>
    /// <returns><see langword="false"/> for what stays as it is, and for what has nothing to do with the log.</returns>
    public static bool IsPassing(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return _passing.Contains(error.Code.Value) && !error.Args.ContainsKey(OperationFailedArg);
    }

    /// <summary>An observation misses a field its kind needs, or holds contradictory fields.</summary>
    /// <param name="reason">What is wrong (for developers).</param>
    /// <returns>The error (Validation).</returns>
    public static Error ObservationMalformed(string reason) =>
        Error.Create(ErrorKind.Validation, ObservationMalformedCode) with { DeveloperDetail = reason };

    /// <summary>A value was read by a node that no longer runs the connection: the values of the node that runs it now count.</summary>
    /// <returns>The error.</returns>
    public static Error ObservationSuperseded() => Error.Create(ErrorKind.Conflict, ObservationSupersededCode);

    /// <summary>The device or server of an observation is not in the registry.</summary>
    /// <param name="target">The device or server id.</param>
    /// <returns>The error (NotFound).</returns>
    public static Error TargetUnknown(Guid target) =>
        Error.Create(ErrorKind.NotFound, TargetUnknownCode, ("target", target.ToString()));

    /// <summary>The device or server of an observation belongs to another connection.</summary>
    /// <param name="target">The device or server id.</param>
    /// <returns>The error (Forbidden).</returns>
    public static Error TargetForeign(Guid target) =>
        Error.Create(ErrorKind.Forbidden, TargetForeignCode, ("target", target.ToString()));

    /// <summary>An ingest batch holds more observations than allowed.</summary>
    /// <param name="count">The number of observations.</param>
    /// <param name="max">The limit.</param>
    /// <returns>The error (Validation).</returns>
    public static Error BatchTooLarge(int count, int max) =>
        Error.Create(ErrorKind.Validation, BatchTooLargeCode, ("count", count), ("max", max));

    /// <summary>A record cannot be appended: its envelope is incomplete or contradictory, or its kind is not registered.</summary>
    /// <param name="recordId">The record id.</param>
    /// <param name="reason">What is wrong (for developers; never contains the body).</param>
    /// <returns>The error (Validation).</returns>
    public static Error RecordInvalid(Guid recordId, string reason) =>
        Error.Create(ErrorKind.Validation, RecordInvalidCode, ("recordId", recordId.ToString())) with { DeveloperDetail = reason };

    /// <summary>A record is larger than the maximum message size of the log.</summary>
    /// <param name="recordId">The record id.</param>
    /// <param name="size">The size of the message (headers and body) in bytes.</param>
    /// <param name="max">The limit in bytes.</param>
    /// <returns>The error (Validation).</returns>
    public static Error RecordTooLarge(Guid recordId, long size, long max) =>
        Error.Create(ErrorKind.Validation, RecordTooLargeCode, ("recordId", recordId.ToString()), ("size", size), ("max", max));

    /// <summary>JetStream is not reachable or did not acknowledge in time.</summary>
    /// <param name="reason">The last failure (for developers).</param>
    /// <returns>The error (Unavailable).</returns>
    public static Error LogUnavailable(string reason) =>
        Error.Create(ErrorKind.Unavailable, LogUnavailableCode) with { DeveloperDetail = reason };

    /// <summary>The owner of the partition did not answer in time: the operation may have run. Repeated with the same id, it runs once.</summary>
    /// <returns>The error (Unavailable).</returns>
    public static Error OperationNotConfirmed() => Error.Create(ErrorKind.Unavailable, OperationNotConfirmedCode);

    /// <summary>
    /// The handler of the operation failed; how far it came nobody knows. The same code as <see cref="OperationNotConfirmed"/>, with the argument
    /// <see cref="OperationFailedArg"/>: to ask again gives the same answer.
    /// </summary>
    /// <returns>The error (Unavailable).</returns>
    public static Error OperationFailed() => Error.Create(ErrorKind.Unavailable, OperationNotConfirmedCode, (OperationFailedArg, true));

    /// <summary>No node took the operation in time: it did not run.</summary>
    /// <returns>The error (Unavailable).</returns>
    public static Error OperationNotTaken() => Error.Create(ErrorKind.Unavailable, OperationNotTakenCode);

    /// <summary>The node that has to do it started a moment ago and does not know enough yet: it did not run.</summary>
    /// <returns>The error (Unavailable).</returns>
    public static Error OperationNotYet() => Error.Create(ErrorKind.Unavailable, OperationNotYetCode);

    /// <summary>The partition is owned by another node of the cluster.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The error (Unavailable).</returns>
    public static Error PartitionNotOwned(int partition) =>
        Error.Create(ErrorKind.Unavailable, PartitionNotOwnedCode, ("partition", partition));

    /// <summary>A newer owner wrote to the partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="token">The stale token.</param>
    /// <returns>The error (Conflict).</returns>
    public static Error FencedOut(int partition, ulong token) =>
        Error.Create(ErrorKind.Conflict, FencedOutCode, ("key", "partition." + partition.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("token", (long)token));

    /// <summary>An existing stream conflicts with the configuration and cannot be updated.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="reason">The conflicting settings (for developers).</param>
    /// <returns>The error (Internal).</returns>
    public static Error StreamIncompatible(string stream, string reason) =>
        Error.Create(ErrorKind.Internal, StreamIncompatibleCode, ("stream", stream)) with { DeveloperDetail = reason };

    /// <summary>The NATS cluster has too few peers to hold a stream with its configured replicas.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="replicas">The number of replicas the stream needs.</param>
    /// <param name="reason">The refusal of JetStream (for developers).</param>
    /// <returns>The error (Unavailable).</returns>
    public static Error StreamTooFewPeers(string stream, int replicas, string reason) =>
        Error.Create(ErrorKind.Unavailable, StreamTooFewPeersCode, ("stream", stream), ("replicas", replicas)) with { DeveloperDetail = reason };

    /// <summary>JetStream has less room than the smallest sizes of the streams need.</summary>
    /// <param name="needed">The bytes the streams need at least; less than that is free.</param>
    /// <param name="streams">How many streams need them.</param>
    /// <param name="reason">The refusal of JetStream (for developers).</param>
    /// <returns>The error (Internal).</returns>
    public static Error StreamsNoRoom(long needed, int streams, string reason) =>
        Error.Create(ErrorKind.Internal, StreamsNoRoomCode, ("needed", needed), ("neededGb", Math.Ceiling(needed / (double)(1L << 30) * 10) / 10), ("streams", streams)) with
        {
            DeveloperDetail = $"JetStream cannot reserve {needed} bytes, the least for {streams} stream(s); less than that is free: {reason}. Raise max_file_store on every "
                + "NATS server and restart them (the bundled server takes 20 % of the free disk: free or add disk space); no data is lost.",
        };
}
