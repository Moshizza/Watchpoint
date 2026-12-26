using Watchpoint.Kernel.Results;

namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Asks the one node that listens for a key, e.g. the node that runs a connection (spec PIP §8.4). A question is asked once and nothing keeps it: for reads and
/// for what is worth nothing later. What must be done exactly once is an operation (<see cref="IPartitionOperations"/>).
/// </summary>
public interface INodeCalls
{
    /// <summary>The largest question or answer, in bytes.</summary>
    const int MaxMessageBytes = 1024 * 1024;

    /// <summary>Asks the node that listens.</summary>
    /// <param name="topic">What it is about: lowercase letters, one word.</param>
    /// <param name="key">Whom it is for.</param>
    /// <param name="request">The question, at most <see cref="MaxMessageBytes"/>.</param>
    /// <param name="timeout">How long to wait for the answer.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer; <c>pipeline.operation.not_taken</c> when no node listens, <c>pipeline.operation.not_confirmed</c> when none came.</returns>
    Task<Result<byte[]>> CallAsync(string topic, Guid key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct);

    /// <summary>Listens for the questions of a key until the result is disposed; they are answered side by side.</summary>
    /// <param name="topic">The topic.</param>
    /// <param name="key">The key.</param>
    /// <param name="handler">Answers a question. When it throws, the asking node gets no answer.</param>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>The subscription.</returns>
    /// <exception cref="PipelineException">The nodes cannot be reached.</exception>
    Task<IAsyncDisposable> ListenAsync(string topic, Guid key, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct);
}
