namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Tells the other nodes of a cluster what the owner of a partition knows and the event log does not have (spec PIP §8.2). A message can get
/// lost, and nothing keeps it: the sender repeats what matters. Messages of one node arrive in the order they were sent.
/// </summary>
public interface IPartitionBroadcast
{
    /// <summary>The largest message, in bytes.</summary>
    const int MaxMessageBytes = 512 * 1024;

    /// <summary>Sends a message to every node that listens for the topic, this one included.</summary>
    /// <param name="topic">What it is about: lowercase letters, one word.</param>
    /// <param name="partition">The partition.</param>
    /// <param name="message">The message, at most <see cref="MaxMessageBytes"/>.</param>
    /// <param name="ct">Cancels the sending.</param>
    /// <returns>A task completing when the message was handed to the connection.</returns>
    /// <exception cref="PipelineException">It could not be sent.</exception>
    Task PublishAsync(string topic, int partition, ReadOnlyMemory<byte> message, CancellationToken ct);

    /// <summary>Listens for the messages of a topic, of every partition, until the result is disposed.</summary>
    /// <param name="topic">The topic.</param>
    /// <param name="handler">Called with the partition and the message, one call at a time; must not wait.</param>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>The subscription.</returns>
    /// <exception cref="PipelineException">The nodes cannot be reached.</exception>
    Task<IAsyncDisposable> SubscribeAsync(string topic, Action<int, ReadOnlyMemory<byte>> handler, CancellationToken ct);
}
