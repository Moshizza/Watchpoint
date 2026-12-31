namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// The message broker under the event log: JetStream in production (<c>NatsLogBroker</c>), an in-memory fake in unit
/// tests. One call is one attempt; retries, ordering and decoding are done by the writer, reader and consumer above.
/// </summary>
internal interface ILogBroker
{
    /// <summary>Gets a value indicating whether the broker is connected.</summary>
    bool IsConnected { get; }

    /// <summary>Publishes one message and waits for its acknowledgement.</summary>
    /// <exception cref="BrokerUnavailableException">No acknowledgement: the message may or may not be stored.</exception>
    /// <exception cref="BrokerRejectedException">The broker refused the message for good.</exception>
    ValueTask<BrokerAck> PublishAsync(BrokerMessage message, CancellationToken ct);

    /// <summary>
    /// Returns the last message of a stream whose subject matches <paramref name="filter"/> (wildcards allowed), or
    /// <see langword="null"/> when there is none (fenced partition writes, spec CLU §5).
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<BrokerLastMessage?> GetLastAsync(string stream, string filter, CancellationToken ct);

    /// <summary>
    /// Returns the first and last sequence of a stream. In a cluster the last one can, for a moment, be the one of a former leader: for who
    /// looks again and again. What decides that there is no more uses <see cref="GetConfirmedStateAsync"/>.
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<BrokerStreamState> GetStateAsync(string stream, CancellationToken ct);

    /// <summary>
    /// The same, and everything that was acknowledged before the call is in it. In a cluster the leader must have heard from the majority after it
    /// answered: at once while the stream is written, up to about a second when it is quiet.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="mark">
    /// Only for a recovery, for which nobody serves meanwhile: when nobody was heard after 50 ms, one mark is written to the stream for all who
    /// wait, and its confirmation is the end.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<BrokerStreamState> GetConfirmedStateAsync(string stream, bool mark, CancellationToken ct);

    /// <summary>Returns the message at a sequence, or <see langword="null"/> when the stream holds none there.</summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<BrokerStoredMessage?> GetMessageAsync(string stream, long sequence, CancellationToken ct);

    /// <summary>
    /// Returns the first message at or after a sequence, with that message's sequence, or <see langword="null"/> when
    /// there is none. Sequences have holes: deleted targets are purged, and retention removes messages.
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<(long Sequence, BrokerStoredMessage Message)?> GetNextMessageAsync(string stream, long sequence, CancellationToken ct);

    /// <summary>
    /// Reads the messages matching <paramref name="filters"/> with sequences <paramref name="fromSequence"/> to
    /// <paramref name="toSequence"/> (inclusive), in sequence order, then completes: also in a cluster, only when it has read all there are.
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The read broke off, or the server that delivered is behind; the caller resumes after the last message it got.</exception>
    IAsyncEnumerable<BrokerDelivery> ReadAsync(
        string stream, IReadOnlyList<string> filters, long fromSequence, long toSequence, CancellationToken ct);

    /// <summary>
    /// The first message stored at or after a time, and not after <paramref name="toSequence"/> (<see langword="null"/>: the end, which is confirmed here);
    /// <see langword="null"/> when there is none.
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The broker cannot be reached, or the server that searched is behind.</exception>
    ValueTask<long?> FindSequenceAsync(string stream, IReadOnlyList<string> filters, DateTimeOffset from, long? toSequence, CancellationToken ct);

    /// <summary>
    /// Creates or updates a durable consumer and rewinds it to its last acknowledged message, so that messages delivered
    /// to an earlier reader but never acknowledged come first again.
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<IBrokerConsumer> OpenConsumerAsync(string stream, BrokerConsumerSettings settings, CancellationToken ct);

    /// <summary>Returns the settings of a stream, or <see langword="null"/> when it does not exist.</summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<StreamSettings?> GetStreamAsync(string name, CancellationToken ct);

    /// <summary>Creates a stream.</summary>
    /// <exception cref="BrokerNameInUseException">A stream of that name with other settings is there or is being made.</exception>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    /// <exception cref="BrokerStorageException">The broker has less storage than <see cref="StreamSettings.MaxBytes"/>.</exception>
    /// <exception cref="BrokerPlacementException">The cluster cannot place the stream on enough peers.</exception>
    /// <exception cref="BrokerRejectedException">The broker refused the settings.</exception>
    ValueTask CreateStreamAsync(StreamSettings settings, CancellationToken ct);

    /// <summary>Updates a stream.</summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    /// <exception cref="BrokerStorageException">The broker has less storage than <see cref="StreamSettings.MaxBytes"/>.</exception>
    /// <exception cref="BrokerPlacementException">The cluster cannot place the stream on enough peers.</exception>
    /// <exception cref="BrokerRejectedException">The broker refused the settings.</exception>
    ValueTask UpdateStreamAsync(StreamSettings settings, CancellationToken ct);

    /// <summary>Deletes a stream; one that does not exist is fine.</summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    /// <exception cref="BrokerRejectedException">The broker refused.</exception>
    ValueTask DeleteStreamAsync(string name, CancellationToken ct);
}

/// <summary>A durable consumer of the broker.</summary>
internal interface IBrokerConsumer : IAsyncDisposable
{
    /// <summary>
    /// Returns up to <paramref name="maxMessages"/> messages in sequence order as soon as some are available, or an empty
    /// fetch after about <paramref name="maxWait"/>.
    /// </summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer or the consumer is gone; open it again.</exception>
    /// <exception cref="BrokerDeliveriesLostException">Messages were lost on the way; open the consumer again.</exception>
    ValueTask<BrokerFetch> FetchAsync(int maxMessages, TimeSpan maxWait, CancellationToken ct);
}

/// <summary>A message to publish.</summary>
internal sealed record BrokerMessage(
    string Stream, string Subject, string MessageId, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Payload)
{
    /// <summary>
    /// Gets the sequence the last message matching <see cref="ExpectedLastSubjectSequenceSubject"/> must have
    /// (<c>Nats-Expected-Last-Subject-Sequence</c>, 0 = none), for fenced partition writes (spec CLU §5).
    /// </summary>
    public long? ExpectedLastSubjectSequence { get; init; }

    /// <summary>Gets the subject filter of the expected-sequence check (<c>wp.log.&lt;pp&gt;.&gt;</c>).</summary>
    public string? ExpectedLastSubjectSequenceSubject { get; init; }
}

/// <summary>The last message of a stream matching a filter.</summary>
/// <param name="Sequence">The stream sequence.</param>
/// <param name="MessageId">The message id header, if any.</param>
internal sealed record BrokerLastMessage(long Sequence, string? MessageId);

/// <summary>What tells a stored message from another one at the same sequence.</summary>
/// <param name="MessageId">The message id header, if any.</param>
/// <param name="Time">When the stream stored it.</param>
internal sealed record BrokerStoredMessage(string? MessageId, DateTimeOffset Time);

/// <summary>The acknowledgement of a publish.</summary>
/// <param name="Sequence">The stream sequence of the message.</param>
/// <param name="Duplicate">Whether the message id was already stored (the sequence is the one of the stored message).</param>
internal readonly record struct BrokerAck(long Sequence, bool Duplicate);

/// <summary>The state of a stream.</summary>
internal readonly record struct BrokerStreamState(long FirstSequence, long LastSequence, long Messages, DateTimeOffset Created = default);

/// <summary>A message read from a stream.</summary>
internal sealed record BrokerDelivery(long Sequence, string Subject, IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Payload);

/// <summary>Messages delivered to a durable consumer.</summary>
/// <param name="Messages">The messages in sequence order.</param>
/// <param name="AckAsync">Acknowledges all of them; completes when the broker confirmed. Throws <see cref="BrokerUnavailableException"/>.</param>
internal sealed record BrokerFetch(IReadOnlyList<BrokerDelivery> Messages, Func<CancellationToken, ValueTask> AckAsync);

/// <summary>Settings of a durable consumer.</summary>
internal sealed record BrokerConsumerSettings(string Name, IReadOnlyList<string> Filters, TimeSpan AckWait, int MaxAckPending)
{
    /// <summary>
    /// Gets the generation of the stream (spec PIP §5.6): a consumer of an earlier one holds positions of a stream that was replaced and
    /// is created again, from the start.
    /// </summary>
    public int Generation { get; init; }
}

/// <summary>The settings of a stream the event log cares about (spec PIP §5.1).</summary>
internal sealed record StreamSettings
{
    public required string Name { get; init; }

    public required IReadOnlyList<string> Subjects { get; init; }

    public required TimeSpan MaxAge { get; init; }

    public required long MaxBytes { get; init; }

    public required TimeSpan DuplicateWindow { get; init; }

    public required int MaxMessageSize { get; init; }

    public required int Replicas { get; init; }

    public bool FileStorage { get; init; } = true;

    public bool LimitsRetention { get; init; } = true;

    public bool DiscardOld { get; init; } = true;

    public bool AllowDirect { get; init; } = true;

    public bool DenyDelete { get; init; } = true;

    public bool DenyPurge { get; init; } = true;
}

/// <summary>The broker did not answer in time or is not reachable; the operation can be repeated.</summary>
internal class BrokerUnavailableException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The broker answered that it has no stream of that name. Creating it helps, repeating does not.</summary>
internal sealed class BrokerStreamNotFoundException(string message, Exception? innerException = null) : BrokerUnavailableException(message, innerException);

/// <summary>
/// The broker handed messages to a durable consumer that never arrived. A pull request the client gave up (its heartbeat was
/// late) can still have been answered: JetStream then holds the messages until <c>AckWait</c> and would deliver newer ones
/// first. Opening the consumer again rewinds it to its last acknowledged message, so they come first again.
/// </summary>
internal sealed class BrokerDeliveriesLostException(long ackFloor, long lastSequence) : Exception("Deliveries of the consumer were lost on the way.")
{
    /// <summary>Gets the sequence up to which the broker knew the messages as acknowledged when it last told.</summary>
    public long AckFloor { get; } = ackFloor;

    /// <summary>Gets the sequence of the last message the broker delivered.</summary>
    public long LastSequence { get; } = lastSequence;
}

/// <summary>The broker refused the request; repeating it does not help.</summary>
internal sealed class BrokerRejectedException(string message, bool tooLarge = false, Exception? innerException = null)
    : Exception(message, innerException)
{
    public bool TooLarge { get; } = tooLarge;
}

/// <summary>
/// A stream of that name with other settings is there or is being made (JetStream error 10058). A cluster says so as soon as the creation is
/// proposed: until the stream is made it cannot be read.
/// </summary>
internal sealed class BrokerNameInUseException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// The cluster cannot place a stream on enough peers (JetStream error 10005). It may be temporary: a meta leader refuses
/// it until it has heard from the other peers.
/// </summary>
internal sealed class BrokerPlacementException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The expected last sequence of a fenced publish did not match (JetStream errors 10071, 10164).</summary>
internal sealed class BrokerWrongLastSequenceException(string message) : Exception(message);

/// <summary>The broker cannot reserve the storage a stream asks for.</summary>
internal sealed class BrokerStorageException(string message, Exception? innerException = null) : Exception(message, innerException);
