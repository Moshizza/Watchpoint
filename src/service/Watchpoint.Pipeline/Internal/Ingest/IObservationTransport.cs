namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>Carries the observations between the nodes of a cluster (spec PIP §8.1).</summary>
internal interface IObservationTransport : IPartitionRequests;

/// <summary>Carries the operations between the nodes of a cluster (spec PIP §8.3).</summary>
internal interface IOperationTransport : IPartitionRequests;

/// <summary>Requests to the node that owns a partition, and its answers.</summary>
internal interface IPartitionRequests
{
    /// <summary>Sends a request to the node that listens for a partition.</summary>
    /// <exception cref="NoOwnerException">No node listens: the request reached nobody.</exception>
    /// <exception cref="TimeoutException">No answer: the owner may have processed the request.</exception>
    /// <exception cref="RequestTooLargeException">The server does not take a message of this size.</exception>
    Task<byte[]> RequestAsync(int partition, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct);

    /// <summary>Listens for the requests of a partition until the result is disposed; requests are handled concurrently.</summary>
    Task<IAsyncDisposable> ListenAsync(int partition, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct);
}

/// <summary>No node listens for the partition.</summary>
internal sealed class NoOwnerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The request is larger than the server allows.</summary>
internal sealed class RequestTooLargeException(string message, Exception? inner = null) : Exception(message, inner);
