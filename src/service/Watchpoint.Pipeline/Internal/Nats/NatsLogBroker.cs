using System.Runtime.CompilerServices;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary>
/// The event log broker on NATS JetStream (spec PIP §5, ADR-001). Every call carries a cancellation token with a
/// deadline: a JetStream call on a disconnected client would otherwise wait for the connection for ever.
/// </summary>
internal sealed class NatsLogBroker(NatsConnectionProvider connections, PipelineOptions options, TimeProvider timeProvider) : ILogBroker, ILogBrokerStatistics
{
    private const int StreamNotFound = 10059;
    private const int ConsumerNotFound = 10014;
    private const int InsufficientStorage = 10047;
    private const int MessageTooLarge = 10054;
    private const int NoSuitablePeers = 10005;
    private const string GenerationKey = "wp.generation";
    private const int WrongLastSequence = 10071;
    private const int WrongLastSequenceConstant = 10164;
    private const int NoMessageFound = 10037;
    private const int EmptyReadsBeforeFailure = 5;
    private static readonly TimeSpan _leaderContact = TimeSpan.FromSeconds(4);

    /// <summary>The shortest long poll JetStream accepts is just above one second.</summary>
    private static readonly TimeSpan _minLongPoll = TimeSpan.FromMilliseconds(1100);

    public bool IsConnected => connections.IsConnected;

    public async ValueTask<BrokerStatistics> ReadStatisticsAsync(string logStream, IReadOnlyList<string> streams, CancellationToken ct)
    {
        try
        {
            var js = connections.ReaderContext();
            var account = await js.GetAccountInfoAsync(ct).ConfigureAwait(false);
            var info = (await js.GetStreamAsync(logStream, cancellationToken: ct).ConfigureAwait(false)).Info;
            var consumers = new List<(string Name, long Lag, long Position)>();
            foreach (var stream in streams)
            {
                await foreach (var consumer in js.ListConsumersAsync(stream, ct).ConfigureAwait(false))
                {
                    if (consumer.Info.Config.DurableName is { Length: > 0 } name)
                    {
                        consumers.Add((name, checked((long)consumer.Info.NumPending) + consumer.Info.NumAckPending, checked((long)consumer.Info.AckFloor.StreamSeq)));
                    }
                }
            }

            var total = Math.Max(1, info.Config.NumReplicas);
            var replicas = info.Cluster?.Replicas;
            var up = replicas is null ? total : Math.Min(total, 1 + replicas.Count(r => !r.Offline));
            return new BrokerStatistics(
                checked((long)account.Storage), account.Limits.MaxStorage > 0 ? account.Limits.MaxStorage : null,
                up, total, checked((long)info.State.Bytes), checked((long)info.State.Messages), checked((long)info.State.LastSeq),
                info.Config.MaxBytes, consumers);
        }
        catch (NatsException ex)
        {
            throw new BrokerUnavailableException(ex.Message, ex);
        }
    }

    public async ValueTask<BrokerAck> PublishAsync(BrokerMessage message, CancellationToken ct)
    {
        var headers = new NatsHeaders(message.Headers.Count);
        foreach (var (name, value) in message.Headers)
        {
            if (!string.Equals(name, LogMessageCodec.MessageIdHeader, StringComparison.Ordinal))
            {
                headers.Add(name, value);
            }
        }

        NatsResult<PubAckResponse> result;
        try
        {
            // One attempt: repeating is the writer's job, with the same message id.
            result = await connections.WriterContext().TryPublishAsync(
                message.Subject,
                message.Payload,
                opts: new NatsJSPubOpts
                {
                    MsgId = message.MessageId,
                    RetryAttempts = 1,
                    ExpectedLastSubjectSequence = message.ExpectedLastSubjectSequence is { } expected ? (ulong)expected : null,
                    ExpectedLastSubjectSequenceSubject = message.ExpectedLastSubjectSequenceSubject,
                },
                headers: headers,
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch (NatsPayloadTooLargeException ex)
        {
            throw new BrokerRejectedException(ex.Message, tooLarge: true, ex);
        }
        catch (NatsException ex)
        {
            throw new BrokerUnavailableException(ex.Message, ex);
        }

        if (!result.Success)
        {
            throw result.Error switch
            {
                NatsPayloadTooLargeException ex => new BrokerRejectedException(ex.Message, tooLarge: true, ex),
                OperationCanceledException ex => ex,
                var ex => new BrokerUnavailableException(ex.Message, ex),
            };
        }

        var ack = result.Value;
        if (ack.Error is { } error)
        {
            throw error.ErrCode switch
            {
                MessageTooLarge => new BrokerRejectedException(error.Description ?? "message too large", tooLarge: true),
                WrongLastSequence or WrongLastSequenceConstant => new BrokerWrongLastSequenceException($"{error.Description} ({error.ErrCode})"),
                _ => new BrokerUnavailableException($"JetStream refused the publish: {error.Description} ({error.ErrCode})"),
            };
        }

        if (!string.Equals(ack.Stream, message.Stream, StringComparison.Ordinal))
        {
            throw new BrokerUnavailableException($"Subject {message.Subject} is captured by stream {ack.Stream}, not {message.Stream}.");
        }

        return new BrokerAck(checked((long)ack.Seq), ack.Duplicate);
    }

    public async ValueTask<BrokerLastMessage?> GetLastAsync(string stream, string filter, CancellationToken ct)
    {
        StreamMsgGetResponse response;
        try
        {
            var js = connections.WriterContext();
            var handle = await js.GetStreamAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            response = await handle.GetAsync(new StreamMsgGetRequest { LastBySubj = filter }, ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == NoMessageFound)
        {
            return null;
        }
        catch (NatsException ex)
        {
            throw new BrokerUnavailableException(ex.Message, ex);
        }

        return new BrokerLastMessage(checked((long)response.Message.Seq), MessageIdOf(response.Message.Hdrs));
    }

    /// <summary>Reads <c>Nats-Msg-Id</c> from the base64 header block of a stored message.</summary>
    internal static string? MessageIdOf(string? headers)
    {
        if (string.IsNullOrEmpty(headers))
        {
            return null;
        }

        var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(headers));
        foreach (var line in text.Split("\r\n"))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line.AsSpan(0, colon).Trim().Equals(LogMessageCodec.MessageIdHeader, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    public async ValueTask<BrokerStreamState> GetStateAsync(string stream, CancellationToken ct)
    {
        try
        {
            var info = (await LeaderAsync(stream, ct).ConfigureAwait(false)).Info;
            var state = info.State;
            return new BrokerStreamState(checked((long)state.FirstSeq), checked((long)state.LastSeq), state.Messages, info.Created);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == StreamNotFound)
        {
            throw new BrokerStreamNotFoundException(Describe(ex), ex);
        }
        catch (NatsException ex)
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    public async ValueTask<long?> FindSequenceAsync(string stream, IReadOnlyList<string> filters, DateTimeOffset from, CancellationToken ct)
    {
        try
        {
            using var timeout = new Deadline(options.OperationTimeout + options.OperationTimeout, timeProvider, ct);
            var consumer = await connections.ReaderContext().CreateOrderedConsumerAsync(
                stream,
                new NatsJSOrderedConsumerOpts { FilterSubjects = [.. filters], DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartTime, OptStartTime = from },
                timeout.Token).ConfigureAwait(false);
            await foreach (var message in consumer.FetchNoWaitAsync<byte[]>(new NatsJSFetchOpts { MaxMsgs = 1 }, cancellationToken: timeout.Token).ConfigureAwait(false))
            {
                return ToDelivery(message).Sequence;
            }

            return null;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    public async ValueTask<DateTimeOffset?> GetLastTimeAsync(string stream, string filter, CancellationToken ct)
    {
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            var handle = await LeaderAsync(stream, timeout.Token).ConfigureAwait(false);
            return (await handle.GetAsync(new StreamMsgGetRequest { LastBySubj = filter }, timeout.Token).ConfigureAwait(false)).Message.Time;
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == NoMessageFound)
        {
            return null;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    public async ValueTask<BrokerStoredMessage?> GetMessageAsync(string stream, long sequence, CancellationToken ct)
    {
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            var handle = await LeaderAsync(stream, timeout.Token).ConfigureAwait(false);
            var message = (await handle.GetAsync(new StreamMsgGetRequest { Seq = checked((ulong)sequence) }, timeout.Token).ConfigureAwait(false)).Message;
            return new BrokerStoredMessage(MessageIdOf(message.Hdrs), message.Time);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == NoMessageFound)
        {
            return null;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    public async ValueTask<(long Sequence, BrokerStoredMessage Message)?> GetNextMessageAsync(string stream, long sequence, CancellationToken ct)
    {
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            var handle = await LeaderAsync(stream, timeout.Token).ConfigureAwait(false);
            var request = new StreamMsgGetRequest { Seq = checked((ulong)sequence), NextBySubj = ">" };
            var message = (await handle.GetAsync(request, timeout.Token).ConfigureAwait(false)).Message;
            return (checked((long)message.Seq), new BrokerStoredMessage(MessageIdOf(message.Hdrs), message.Time));
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == NoMessageFound)
        {
            return null;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    public async IAsyncEnumerable<BrokerDelivery> ReadAsync(
        string stream, IReadOnlyList<string> filters, long fromSequence, long toSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        INatsJSConsumer consumer;
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            consumer = await connections.ReaderContext().CreateOrderedConsumerAsync(
                stream,
                new NatsJSOrderedConsumerOpts
                {
                    FilterSubjects = [.. filters],
                    DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence,
                    OptStartSeq = checked((ulong)fromSequence),
                },
                timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }

        var emptyReads = 0;
        var next = fromSequence;
        while (true)
        {
            var page = new List<BrokerDelivery>(options.ReadPageSize);
            ulong pending;
            try
            {
                // The ordered consumer starts every request after the last message it delivered; the client detects gaps.
                using var timeout = new Deadline(options.OperationTimeout + options.OperationTimeout, timeProvider, ct);
                await foreach (var message in consumer.FetchNoWaitAsync<byte[]>(
                    new NatsJSFetchOpts { MaxMsgs = options.ReadPageSize }, cancellationToken: timeout.Token).ConfigureAwait(false))
                {
                    page.Add(ToDelivery(message));
                }

                pending = consumer.Info.NumPending;
            }
            catch (Exception ex) when (IsUnavailable(ex, ct))
            {
                throw new BrokerUnavailableException(Describe(ex), ex);
            }

            foreach (var delivery in page)
            {
                if (delivery.Sequence > toSequence)
                {
                    yield break;
                }

                next = delivery.Sequence + 1;
                yield return delivery;
            }

            if (page.Count > 0)
            {
                emptyReads = 0;
                continue;
            }

            // An empty answer is the end only when the server says nothing matched when it created the consumer, and only
            // when that server has the stream up to the end: in a cluster it may be one that has just come back (#419).
            if (pending == 0)
            {
                if (next <= toSequence && await FindFirstAsync(stream, filters, next, ct).ConfigureAwait(false) is { } missed && missed <= toSequence)
                {
                    throw new BrokerUnavailableException($"The server that delivers {stream} is behind: it ended before sequence {missed}.");
                }

                yield break;
            }

            if (++emptyReads >= EmptyReadsBeforeFailure)
            {
                throw new BrokerUnavailableException($"JetStream returned no messages although {pending} are pending.");
            }
        }
    }

    /// <summary>
    /// The stream as its leader has it. A server that was cut off may still take itself for the leader when it comes back,
    /// and its copy ends earlier (#419).
    /// </summary>
    private async Task<INatsJSStream> LeaderAsync(string stream, CancellationToken ct)
    {
        var handle = await connections.ReaderContext().GetStreamAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return IsFromLeader(handle.Info.Cluster)
            ? handle
            : throw new BrokerUnavailableException($"The server that answered for {stream} is not its leader, or not in contact with the others.");
    }

    /// <summary>
    /// Whether the leader of the stream answered: more than half of the servers, itself included, were in contact with it lately.
    /// They elect another leader only after they have heard nothing for at least four seconds.
    /// </summary>
    internal static bool IsFromLeader(ClusterInfo? cluster)
    {
        if (cluster?.Replicas is not { Count: > 0 } replicas)
        {
            return true; // one server, or a stream with one replica
        }

        return !string.IsNullOrEmpty(cluster.Leader) && 2 * (1 + replicas.Count(r => r.Active < _leaderContact)) > 1 + replicas.Count;
    }

    /// <summary>The first sequence from <paramref name="fromSequence"/> on that matches a filter, as the leader of the stream has it.</summary>
    private async Task<long?> FindFirstAsync(string stream, IReadOnlyList<string> filters, long fromSequence, CancellationToken ct)
    {
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            var handle = await LeaderAsync(stream, timeout.Token).ConfigureAwait(false);
            var found = await Task.WhenAll(filters.Select(filter => FindAsync(handle, filter, timeout.Token))).ConfigureAwait(false);
            return found.Min();
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }

        async Task<long?> FindAsync(INatsJSStream handle, string filter, CancellationToken token)
        {
            try
            {
                var request = new StreamMsgGetRequest { Seq = checked((ulong)fromSequence), NextBySubj = filter };
                return checked((long)(await handle.GetAsync(request, token).ConfigureAwait(false)).Message.Seq);
            }
            catch (NatsJSApiException ex) when (ex.Error.ErrCode == NoMessageFound)
            {
                return null;
            }
        }
    }

    public async ValueTask<IBrokerConsumer> OpenConsumerAsync(string stream, BrokerConsumerSettings settings, CancellationToken ct)
    {
        var context = connections.ReaderContext();
        var config = new ConsumerConfig(settings.Name)
        {
            DurableName = settings.Name,
            AckPolicy = ConsumerConfigAckPolicy.Explicit,
            AckWait = settings.AckWait,
            DeliverPolicy = ConsumerConfigDeliverPolicy.All,
            FilterSubjects = [.. settings.Filters],
            MaxAckPending = settings.MaxAckPending,

            // Deliveries are counted by the consumer above (LogConsumer): JetStream must never drop a message by itself.
            MaxDeliver = -1,
            Metadata = new Dictionary<string, string> { [GenerationKey] = settings.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        };
        try
        {
            using var timeout = new Deadline(options.OperationTimeout + options.OperationTimeout, timeProvider, ct);

            var existing = await FindConsumerAsync(context, stream, settings.Name, timeout.Token).ConfigureAwait(false);
            if (existing is not null && GenerationOf(existing) < settings.Generation)
            {
                // Its position is one of the stream that was replaced (a restored server brings it back): read the new one from its start.
                await context.DeleteConsumerAsync(stream, settings.Name, timeout.Token).ConfigureAwait(false);
                existing = null;
            }

            // JetStream refuses to change where an existing consumer started: keep that part as it is.
            if (existing is not null)
            {
                // A node that does not know of the latest replacement yet must not turn it back.
                config.Metadata[GenerationKey] = Math.Max(GenerationOf(existing), settings.Generation).ToString(System.Globalization.CultureInfo.InvariantCulture);
                config.DeliverPolicy = existing.Info.Config.DeliverPolicy;
                config.OptStartSeq = existing.Info.Config.OptStartSeq;
            }

            var consumer = await context.CreateOrUpdateConsumerAsync(stream, config, timeout.Token).ConfigureAwait(false);
            if (consumer.Info.NumAckPending > 0)
            {
                // A previous reader left unacknowledged deliveries: without a rewind JetStream would deliver newer
                // messages first and those ones only after AckWait, out of order.
                consumer = await RewindAsync(context, stream, config, consumer, timeout.Token).ConfigureAwait(false);
            }

            return new NatsBrokerConsumer(consumer, options, timeProvider);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    private static int GenerationOf(INatsJSConsumer consumer) =>
        consumer.Info.Config.Metadata is { } metadata && metadata.TryGetValue(GenerationKey, out var text)
            && int.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var generation)
            ? generation
            : 0;

    public async ValueTask<StreamSettings?> GetStreamAsync(string name, CancellationToken ct)
    {
        try
        {
            var stream = await connections.ReaderContext().GetStreamAsync(name, cancellationToken: ct).ConfigureAwait(false);
            var config = stream.Info.Config;
            return new StreamSettings
            {
                Name = config.Name ?? name,
                Subjects = [.. config.Subjects ?? []],
                MaxAge = config.MaxAge,
                MaxBytes = config.MaxBytes,
                DuplicateWindow = config.DuplicateWindow,
                MaxMessageSize = config.MaxMsgSize,
                Replicas = config.NumReplicas,
                FileStorage = config.Storage == StreamConfigStorage.File,
                LimitsRetention = config.Retention == StreamConfigRetention.Limits,
                DiscardOld = config.Discard == StreamConfigDiscard.Old,
                AllowDirect = config.AllowDirect,
                DenyDelete = config.DenyDelete,
                DenyPurge = config.DenyPurge,
            };
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == StreamNotFound)
        {
            return null;
        }
        catch (NatsException ex)
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    public ValueTask CreateStreamAsync(StreamSettings settings, CancellationToken ct) =>
        ManageAsync(async context => await context.CreateStreamAsync(ToConfig(settings), ct).ConfigureAwait(false));

    public ValueTask UpdateStreamAsync(StreamSettings settings, CancellationToken ct) =>
        ManageAsync(async context => await context.UpdateStreamAsync(ToConfig(settings), ct).ConfigureAwait(false));

    internal static StreamConfig ToConfig(StreamSettings settings) => new(settings.Name, [.. settings.Subjects])
    {
        Storage = settings.FileStorage ? StreamConfigStorage.File : StreamConfigStorage.Memory,
        Retention = settings.LimitsRetention ? StreamConfigRetention.Limits : StreamConfigRetention.Workqueue,
        Discard = settings.DiscardOld ? StreamConfigDiscard.Old : StreamConfigDiscard.New,
        MaxAge = settings.MaxAge,
        MaxBytes = settings.MaxBytes,
        DuplicateWindow = settings.DuplicateWindow,
        MaxMsgSize = settings.MaxMessageSize,
        NumReplicas = settings.Replicas,
        AllowDirect = settings.AllowDirect,
        DenyDelete = settings.DenyDelete,
        DenyPurge = settings.DenyPurge,
    };

    /// <summary>What a refused stream creation or update means.</summary>
    internal static Exception ManagementError(NatsJSApiException ex) => ex.Error.ErrCode switch
    {
        InsufficientStorage => new BrokerStorageException(Describe(ex), ex),
        NoSuitablePeers when IsStorageShortage(ex.Error.Description) => new BrokerStorageException(Describe(ex), ex),
        NoSuitablePeers => new BrokerPlacementException(Describe(ex), ex),
        _ => new BrokerRejectedException(Describe(ex), innerException: ex),
    };

    /// <summary>
    /// Whether a 10005 refusal is only a lack of storage. A cluster names every reason it discarded a peer for in the
    /// description, and reports no storage problem for a peer it has not heard from: with such a peer also named, the
    /// cluster may still be forming. A text this does not know is taken as temporary.
    /// </summary>
    private static bool IsStorageShortage(string? description) =>
        description is not null
        && description.Contains("insufficient storage", StringComparison.OrdinalIgnoreCase)
        && !description.Contains("peer offline", StringComparison.OrdinalIgnoreCase)
        && !description.Contains("miscellaneous issue", StringComparison.OrdinalIgnoreCase);

    private static BrokerDelivery ToDelivery(INatsJSMsg<byte[]> message)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (message.Headers is { } source)
        {
            foreach (var (name, values) in source)
            {
                headers[name] = values.ToString();
            }
        }

        var sequence = message.Metadata?.Sequence.Stream ?? throw new BrokerUnavailableException("A JetStream message has no metadata.");
        return new BrokerDelivery(checked((long)sequence), message.Subject, headers, message.Data ?? []);
    }

    private static bool IsUnavailable(Exception ex, CancellationToken ct) =>
        ex is NatsException or TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static string Describe(Exception ex) => ex switch
    {
        NatsJSApiException api => $"{api.Error.Description} ({api.Error.ErrCode})",
        OperationCanceledException => "JetStream did not answer in time",
        _ => ex.Message,
    };

    private static async ValueTask<INatsJSConsumer?> FindConsumerAsync(NatsJSContext context, string stream, string name, CancellationToken ct)
    {
        try
        {
            return await context.GetConsumerAsync(stream, name, ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == ConsumerNotFound)
        {
            return null;
        }
    }

    private async ValueTask<INatsJSConsumer> RewindAsync(
        NatsJSContext context, string stream, ConsumerConfig config, INatsJSConsumer consumer, CancellationToken ct)
    {
        if (options.UseConsumerReset)
        {
            // Sequence 0: back to the acknowledgement floor.
            await context.ResetConsumerAsync(stream, config.DurableName!, 0, ct).ConfigureAwait(false);
            return await context.GetConsumerAsync(stream, config.DurableName!, ct).ConfigureAwait(false);
        }

        // Servers without the reset API: re-create the consumer right after its acknowledgement floor.
        var floor = consumer.Info.AckFloor.StreamSeq;
        await context.DeleteConsumerAsync(stream, config.DurableName!, ct).ConfigureAwait(false);
        config.DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence;
        config.OptStartSeq = floor + 1;
        return await context.CreateOrUpdateConsumerAsync(stream, config, ct).ConfigureAwait(false);
    }

    private async ValueTask ManageAsync(Func<NatsJSContext, Task> operation)
    {
        try
        {
            await operation(connections.ReaderContext()).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw ManagementError(ex);
        }
        catch (NatsException ex)
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    /// <summary>A durable pull consumer.</summary>
    private sealed class NatsBrokerConsumer(INatsJSConsumer consumer, PipelineOptions options, TimeProvider timeProvider) : IBrokerConsumer
    {
        /// <summary>The number of the last delivery received; JetStream numbers the deliveries of a consumer without gaps.</summary>
        private ulong _lastDelivery = consumer.Info.Delivered.ConsumerSeq;

        public async ValueTask<BrokerFetch> FetchAsync(int maxMessages, TimeSpan maxWait, CancellationToken ct)
        {
            var messages = new List<INatsJSMsg<byte[]>>();
            try
            {
                // A request is always read to its end: abandoning it would lose messages the server already sent.
                await NoWaitAsync(messages, maxMessages, ct).ConfigureAwait(false);
                if (messages.Count == 0)
                {
                    var poll = maxWait > _minLongPoll ? maxWait : _minLongPoll;
                    using (var timeout = new Deadline(poll + options.OperationTimeout, timeProvider, ct))
                    {
                        await foreach (var message in consumer.FetchAsync<byte[]>(
                            new NatsJSFetchOpts { MaxMsgs = 1, Expires = poll }, cancellationToken: timeout.Token).ConfigureAwait(false))
                        {
                            messages.Add(message);
                        }
                    }

                    if (messages.Count == 0)
                    {
                        // JetStream answers a request for a deleted consumer with silence: make sure it still exists.
                        using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
                        await consumer.RefreshAsync(timeout.Token).ConfigureAwait(false);
                        if (consumer.Info.Delivered.ConsumerSeq != _lastDelivery)
                        {
                            throw new BrokerDeliveriesLostException(checked((long)consumer.Info.AckFloor.StreamSeq), checked((long)consumer.Info.Delivered.StreamSeq));
                        }
                    }
                    else if (maxMessages > 1)
                    {
                        await NoWaitAsync(messages, maxMessages - 1, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (NatsJSApiException ex) when (ex.Error.ErrCode is ConsumerNotFound or StreamNotFound)
            {
                throw new BrokerUnavailableException($"The consumer is gone: {Describe(ex)}", ex);
            }
            catch (Exception ex) when (IsUnavailable(ex, ct))
            {
                throw new BrokerUnavailableException(Describe(ex), ex);
            }

            if (messages.Count > 0)
            {
                var numbers = messages.ConvertAll(static m => m.Metadata!.Value.Sequence.Consumer);
                if (numbers.Min() != _lastDelivery + 1 || numbers.Max() != _lastDelivery + (ulong)numbers.Count)
                {
                    // These messages are not acknowledged either: they come again, after the lost ones.
                    throw new BrokerDeliveriesLostException(checked((long)consumer.Info.AckFloor.StreamSeq), checked((long)messages.Max(static m => m.Metadata!.Value.Sequence.Stream)));
                }

                _lastDelivery = numbers.Max();
            }

            messages.Sort(static (a, b) => a.Metadata!.Value.Sequence.Stream.CompareTo(b.Metadata!.Value.Sequence.Stream));
            var deliveries = new List<BrokerDelivery>(messages.Count);
            foreach (var message in messages)
            {
                deliveries.Add(ToDelivery(message));
            }

            return new BrokerFetch(deliveries, token => AckAsync(messages, token));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async ValueTask NoWaitAsync(List<INatsJSMsg<byte[]>> messages, int max, CancellationToken ct)
        {
            using var timeout = new Deadline(options.OperationTimeout + options.OperationTimeout, timeProvider, ct);
            await foreach (var message in consumer.FetchNoWaitAsync<byte[]>(
                new NatsJSFetchOpts { MaxMsgs = max }, cancellationToken: timeout.Token).ConfigureAwait(false))
            {
                messages.Add(message);
            }
        }

        private async ValueTask AckAsync(List<INatsJSMsg<byte[]>> messages, CancellationToken ct)
        {
            try
            {
                // JetStream handles the acknowledgements of a consumer in the order it receives them, so the
                // confirmation of the last one covers the others.
                using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
                for (var i = 0; i < messages.Count - 1; i++)
                {
                    await messages[i].AckAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                }

                if (messages.Count > 0)
                {
                    await messages[^1].AckAsync(new AckOpts { DoubleAck = true }, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (IsUnavailable(ex, ct))
            {
                throw new BrokerUnavailableException(Describe(ex), ex);
            }
        }
    }
}
