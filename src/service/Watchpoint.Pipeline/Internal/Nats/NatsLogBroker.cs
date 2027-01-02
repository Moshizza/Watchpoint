using System.Collections.Concurrent;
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
    private const int StreamCreateFailed = 10049;
    private const int NameInUse = 10058;

    // The server cannot do it now: the cluster has no leader or the wrong one was asked, JetStream is not running yet, the stream is offline.
    private const int ClusterNotAvailable = 10008;
    private const int NotLeader = 10009;
    private const int NotEnabledForAccount = 10039;
    private const int NotEnabled = 10076;
    private const int StreamOffline = 10118;
    private const int StreamOfflineReason = 10194;

    /// <summary>What the server answers when it cannot write the folder of a new stream; the reason is only in its own log.</summary>
    private const string StoreNotWritten = "error creating store";
    private const string GenerationKey = "wp.generation";
    private const int WrongLastSequence = 10071;
    private const int WrongLastSequenceConstant = 10164;
    private const int NoMessageFound = 10037;
    private const int EmptyReadsBeforeFailure = 5;
    private static readonly TimeSpan _leaderContact = TimeSpan.FromSeconds(4);

    /// <summary>How often a leader is asked again until the others answered it: it hears from them at least once a second.</summary>
    private static readonly TimeSpan _askAgain = TimeSpan.FromMilliseconds(50);

    private readonly LogNaming _naming = new(options);
    private readonly ConcurrentDictionary<string, SharedMark> _marks = new(StringComparer.Ordinal);

    /// <summary>The shortest long poll JetStream accepts is just above one second.</summary>
    private static readonly TimeSpan _minLongPoll = TimeSpan.FromMilliseconds(1100);

    public bool IsConnected => connections.IsConnected;

    public async ValueTask<BrokerStatistics> ReadStatisticsAsync(string logStream, IReadOnlyList<string> streams, CancellationToken ct)
    {
        try
        {
            var js = connections.ReaderContext();
            var account = await js.GetAccountInfoAsync(ct).ConfigureAwait(false);
            var info = (await js.GetStreamAsync(logStream, new StreamInfoRequest { SubjectsFilter = _naming.MarkSubject(logStream) }, ct).ConfigureAwait(false)).Info;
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
                info.Config.MaxBytes, consumers, info.State.Subjects?.Values.Sum() ?? 0);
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

    public async ValueTask<BrokerStreamState> GetStateAsync(string stream, CancellationToken ct) =>
        await AskAsync(async token => StateOf(await LeaderAsync(stream, token).ConfigureAwait(false)), ct).ConfigureAwait(false);

    public async ValueTask<BrokerStreamState> GetConfirmedStateAsync(string stream, bool mark, CancellationToken ct) =>
        await AskAsync(
            async token =>
            {
                if (!mark || _naming.MarkSubject(stream) is not { } subject)
                {
                    return StateOf(await ConfirmedAsync(t => LeaderAsync(stream, t), stream, timeProvider, token).ConfigureAwait(false));
                }

                var shared = _marks.GetOrAdd(stream, _ => new SharedMark(() => WriteMarkAsync(stream, subject)));
                var (info, end) = await ConfirmedOrMarkedAsync(t => InfoAsync(stream, t), shared.WriteAsync, timeProvider, token).ConfigureAwait(false);
                return StateOf(info) with { LastSequence = end };
            },
            ct).ConfigureAwait(false);

    private static BrokerStreamState StateOf(StreamInfo info) =>
        new(checked((long)info.State.FirstSeq), checked((long)info.State.LastSeq), info.State.Messages, info.Created);

    private async Task<BrokerStreamState> AskAsync(Func<CancellationToken, Task<BrokerStreamState>> ask, CancellationToken ct)
    {
        using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
        try
        {
            return await ask(timeout.Token).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == StreamNotFound)
        {
            throw new BrokerStreamNotFoundException(Describe(ex), ex);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    /// <summary>Writes one mark. It has an id, as every message: the watcher of the streams recognises the stream by its last message (spec PIP §5.6).</summary>
    private async Task<long> WriteMarkAsync(string stream, string subject)
    {
        using var timeout = new Deadline(options.OperationTimeout, timeProvider, CancellationToken.None);
        return (await PublishAsync(new BrokerMessage(stream, subject, Guid.CreateVersion7().ToString("D"), [], []), timeout.Token).ConfigureAwait(false)).Sequence;
    }

    public async ValueTask<long?> FindSequenceAsync(string stream, IReadOnlyList<string> filters, DateTimeOffset from, long? toSequence, CancellationToken ct)
    {
        var start = new NatsJSOrderedConsumerOpts { DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartTime, OptStartTime = from };
        var replicated = toSequence is not null && await IsReplicatedAsync(stream, ct).ConfigureAwait(false);
        if (!replicated)
        {
            // The first message is nearly always the answer. Behind a mark there can be a day of them: they are taken together.
            var marks = false;
            await foreach (var found in ReadAvailableAsync(stream, filters, start, 1, ct).ConfigureAwait(false))
            {
                if (!LogNaming.IsMark(found.Subject))
                {
                    return found.Sequence <= (toSequence ?? long.MaxValue) ? found.Sequence : null;
                }

                marks = true;
                break;
            }

            if (marks)
            {
                await foreach (var found in ReadAvailableAsync(stream, filters, start, options.ReadPageSize, ct).ConfigureAwait(false))
                {
                    if (found.Sequence > (toSequence ?? long.MaxValue))
                    {
                        return null;
                    }

                    if (!LogNaming.IsMark(found.Subject))
                    {
                        return found.Sequence;
                    }
                }
            }

            if (toSequence is not null || !await IsReplicatedAsync(stream, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        // The server that searches may be one that has just come back (#419): there is nothing only when it got as far as the last message. With a known
        // end this is the only reading: a person may wait for it (§8.3), and it takes the marks of a page together.
        var end = toSequence ?? (await GetConfirmedStateAsync(stream, false, ct).ConfigureAwait(false)).LastSequence;
        if (await FindLastAsync(stream, 1, end, ct).ConfigureAwait(false) is not { } last || last.Time < from)
        {
            return null;
        }

        await foreach (var delivery in ReadAvailableAsync(stream, With(filters, last.Subject), start, options.ReadPageSize, ct).ConfigureAwait(false))
        {
            if (delivery.Sequence <= end && !LogNaming.IsMark(delivery.Subject) && Matches(filters, delivery))
            {
                return delivery.Sequence;
            }

            if (delivery.Sequence >= last.Sequence)
            {
                return null;
            }
        }

        throw Behind(stream, last.Sequence);
    }

    public async ValueTask<BrokerStoredMessage?> GetMessageAsync(string stream, long sequence, CancellationToken ct)
    {
        if (await FindAsync(stream, new StreamMsgGetRequest { Seq = checked((ulong)sequence) }, ct).ConfigureAwait(false) is { } message)
        {
            return new BrokerStoredMessage(MessageIdOf(message.Hdrs), message.Time);
        }

        await ConfirmNothingAsync(stream, sequence, sequence, ct).ConfigureAwait(false);
        return null;
    }

    public async ValueTask<(long Sequence, BrokerStoredMessage Message)?> GetNextMessageAsync(string stream, long sequence, CancellationToken ct)
    {
        if (await FindAsync(stream, new StreamMsgGetRequest { Seq = checked((ulong)sequence), NextBySubj = ">" }, ct).ConfigureAwait(false) is { } message)
        {
            return (checked((long)message.Seq), new BrokerStoredMessage(MessageIdOf(message.Hdrs), message.Time));
        }

        await ConfirmNothingAsync(stream, sequence, long.MaxValue, ct).ConfigureAwait(false);
        return null;
    }

    public async IAsyncEnumerable<BrokerDelivery> ReadAsync(
        string stream, IReadOnlyList<string> filters, long fromSequence, long toSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        var next = fromSequence;
        await foreach (var delivery in ReadAvailableAsync(stream, filters, From(next), options.ReadPageSize, ct).ConfigureAwait(false))
        {
            if (delivery.Sequence > toSequence)
            {
                yield break;
            }

            next = delivery.Sequence + 1;
            yield return delivery;
        }

        if (next > toSequence || !await IsReplicatedAsync(stream, ct).ConfigureAwait(false))
        {
            yield break;
        }

        // That was everything the server has that delivered it: in a cluster it may be one that has just come back (#419). A server has a
        // stream without gaps up to some point, so the rest is read again together with the last message there is: the server that delivers
        // that one had everything before it.
        if (await FindLastAsync(stream, next, toSequence, ct).ConfigureAwait(false) is not { } last)
        {
            yield break;
        }

        await foreach (var delivery in ReadAvailableAsync(stream, With(filters, last.Subject), From(next), options.ReadPageSize, ct).ConfigureAwait(false))
        {
            if (delivery.Sequence <= toSequence && Matches(filters, delivery))
            {
                yield return delivery;
            }

            if (delivery.Sequence >= last.Sequence)
            {
                yield break;
            }
        }

        throw Behind(stream, last.Sequence);

        static NatsJSOrderedConsumerOpts From(long sequence) =>
            new() { DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence, OptStartSeq = checked((ulong)sequence) };
    }

    /// <summary>What the server that JetStream chooses has, until it says that nothing more matches. That server may be behind.</summary>
    private async IAsyncEnumerable<BrokerDelivery> ReadAvailableAsync(
        string stream, IReadOnlyList<string> filters, NatsJSOrderedConsumerOpts start, int pageSize, [EnumeratorCancellation] CancellationToken ct)
    {
        INatsJSConsumer consumer;
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            consumer = await connections.ReaderContext().CreateOrderedConsumerAsync(stream, start with { FilterSubjects = [.. filters] }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }

        var emptyReads = 0;
        while (true)
        {
            var page = new List<BrokerDelivery>(pageSize);
            ulong pending;
            try
            {
                // The ordered consumer starts every request after the last message it delivered; the client detects gaps.
                using var timeout = new Deadline(options.OperationTimeout + options.OperationTimeout, timeProvider, ct);
                await foreach (var message in consumer.FetchNoWaitAsync<byte[]>(
                    new NatsJSFetchOpts { MaxMsgs = pageSize }, cancellationToken: timeout.Token).ConfigureAwait(false))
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
                yield return delivery;
            }

            if (page.Count > 0)
            {
                emptyReads = 0;
                continue;
            }

            // An empty answer is the end only when the server says nothing matched when it created the consumer.
            if (pending == 0)
            {
                yield break;
            }

            if (++emptyReads >= EmptyReadsBeforeFailure)
            {
                throw new BrokerUnavailableException($"JetStream returned no messages although {pending} are pending.");
            }
        }
    }

    private static bool Matches(IReadOnlyList<string> filters, BrokerDelivery delivery) => filters.Any(f => LogNaming.Matches(f, delivery.Subject));

    /// <summary>The filters and one subject; JetStream refuses filters that overlap.</summary>
    private static IReadOnlyList<string> With(IReadOnlyList<string> filters, string subject) =>
        filters.Any(f => LogNaming.Matches(f, subject)) ? filters : [.. filters, subject];

    private static BrokerUnavailableException Behind(string stream, long sequence) =>
        new($"The server that delivers {stream} is behind: it ended before sequence {sequence}.");

    /// <summary>One stored message, or <see langword="null"/> when the server that answered finds none: that server may be behind.</summary>
    private async Task<StoredMessage?> FindAsync(string stream, StreamMsgGetRequest request, CancellationToken ct)
    {
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            var handle = await connections.ReaderContext().GetStreamAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            return (await handle.GetAsync(request, timeout.Token).ConfigureAwait(false)).Message;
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

    /// <summary>Fails unless the stream really has no message in a range: a server that is behind finds none either.</summary>
    private async Task ConfirmNothingAsync(string stream, long fromSequence, long toSequence, CancellationToken ct)
    {
        if (!await IsReplicatedAsync(stream, ct).ConfigureAwait(false))
        {
            return;
        }

        var end = Math.Min(toSequence, (await GetConfirmedStateAsync(stream, false, ct).ConfigureAwait(false)).LastSequence);
        if (fromSequence <= end && await FindLastAsync(stream, fromSequence, end, ct).ConfigureAwait(false) is { } last)
        {
            throw Behind(stream, last.Sequence);
        }
    }

    /// <summary>
    /// The last message there is in a range that ends at or before the end of the stream; <see langword="null"/> only when a server that has
    /// the whole range says that none is left of it. A message that is found is true from any server.
    /// </summary>
    private async Task<(long Sequence, string Subject, DateTimeOffset Time)?> FindLastAsync(string stream, long fromSequence, long toSequence, CancellationToken ct)
    {
        if (toSequence < Math.Max(fromSequence, 1))
        {
            return null;
        }

        var sequence = toSequence;
        if (await FindAsync(stream, new StreamMsgGetRequest { Seq = checked((ulong)sequence) }, ct).ConfigureAwait(false) is { } message)
        {
            return (sequence, message.Subject, message.Time);
        }

        // The last ones are gone (retention, a damaged file), or the server is behind.
        StreamInfo info;
        try
        {
            using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
            info = (await connections.ReaderContext().GetStreamAsync(stream, new StreamInfoRequest { DeletedDetails = true }, timeout.Token).ConfigureAwait(false)).Info;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }

        if (checked((long)info.State.LastSeq) < toSequence)
        {
            throw Behind(stream, toSequence);
        }

        var first = Math.Max(fromSequence, checked((long)info.State.FirstSeq));
        if (info.State.Messages == 0 || first > toSequence)
        {
            return null;
        }

        var gone = (info.State.Deleted ?? []).Select(d => checked((long)d)).ToHashSet();
        while (gone.Contains(sequence))
        {
            if (--sequence < first)
            {
                return null;
            }
        }

        return await FindAsync(stream, new StreamMsgGetRequest { Seq = checked((ulong)sequence) }, ct).ConfigureAwait(false) is { } left
            ? (sequence, left.Subject, left.Time)
            : throw Behind(stream, sequence);
    }

    /// <summary>
    /// The stream as its leader has it. A server that was cut off may still take itself for the leader when it comes back,
    /// and its copy ends earlier (#419).
    /// </summary>
    private async Task<StreamInfo> LeaderAsync(string stream, CancellationToken ct)
    {
        var info = await InfoAsync(stream, ct).ConfigureAwait(false);
        return IsFromLeader(info.Cluster)
            ? info
            : throw new BrokerUnavailableException($"The server that answered for {stream} is not its leader, or not in contact with the others.");
    }

    private async Task<StreamInfo> InfoAsync(string stream, CancellationToken ct) =>
        (await connections.ReaderContext().GetStreamAsync(stream, cancellationToken: ct).ConfigureAwait(false)).Info;

    /// <summary>
    /// Whether other servers have copies: with one there is no server that could be behind, and nothing is asked twice. The stream itself is asked, its
    /// copies grow with the cluster (spec CLU §4.4).
    /// </summary>
    private async Task<bool> IsReplicatedAsync(string stream, CancellationToken ct)
    {
        using var timeout = new Deadline(options.OperationTimeout, timeProvider, ct);
        try
        {
            var info = await InfoAsync(stream, timeout.Token).ConfigureAwait(false);
            return info.Config.NumReplicas > 1 || info.Cluster?.Replicas is { Count: > 0 };
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new BrokerUnavailableException(Describe(ex), ex);
        }
    }

    /// <summary>
    /// The same for a recovery, without waiting for a quiet stream: when nobody was heard after the first answer, a mark is written, and what the majority
    /// confirmed is the end. A former leader gets no confirmation, so it gives no end either.
    /// </summary>
    internal static async Task<(StreamInfo Info, long End)> ConfirmedOrMarkedAsync(
        Func<CancellationToken, Task<StreamInfo>> ask, Func<CancellationToken, Task<long>> mark, TimeProvider timeProvider, CancellationToken ct)
    {
        var info = await ask(ct).ConfigureAwait(false);
        var answered = timeProvider.GetTimestamp();
        if (info.Cluster?.Replicas is not { Count: > 0 })
        {
            return (info, checked((long)info.State.LastSeq));
        }

        await Task.Delay(_askAgain, timeProvider, ct).ConfigureAwait(false);
        var asked = timeProvider.GetTimestamp();
        var again = (await ask(ct).ConfigureAwait(false)).Cluster;
        if (IsFromLeader(info.Cluster) && again is not null && IsSameLeader(info.Cluster, again)
            && IsInContact(again, timeProvider.GetElapsedTime(answered, asked))
            && IsSameLeader(info.Cluster, (await ask(ct).ConfigureAwait(false)).Cluster))
        {
            return (info, checked((long)info.State.LastSeq));
        }

        return (info, await mark(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The stream as its leader has it, and it was the leader when it said so. One answer does not prove that: a former leader notes that it
    /// heard from another server before it looks at what that server says, namely that there is a new leader. So the answer counts when more than
    /// half of the servers were heard after it, and when the same leader still leads after that.
    /// </summary>
    internal static async Task<StreamInfo> ConfirmedAsync(Func<CancellationToken, Task<StreamInfo>> ask, string stream, TimeProvider timeProvider, CancellationToken ct)
    {
        var info = await ask(ct).ConfigureAwait(false);
        if (info.Cluster?.Replicas is not { Count: > 0 })
        {
            return info;
        }

        var answered = timeProvider.GetTimestamp();
        var heard = false;
        while (!heard)
        {
            await Task.Delay(_askAgain, timeProvider, ct).ConfigureAwait(false);
            var asked = timeProvider.GetTimestamp();
            heard = IsInContact(await StillLeadsAsync().ConfigureAwait(false), timeProvider.GetElapsedTime(answered, asked));
        }

        await StillLeadsAsync().ConfigureAwait(false);
        return info;

        async Task<ClusterInfo> StillLeadsAsync()
        {
            var again = (await ask(ct).ConfigureAwait(false)).Cluster;
            return again is not null && IsSameLeader(info.Cluster, again)
                ? again
                : throw new BrokerUnavailableException($"The leader of {stream} has just changed.");
        }
    }

    /// <summary>
    /// Whether the leader of the stream answered: more than half of the servers, itself included, were in contact with it lately.
    /// They elect another leader only after they have heard nothing for at least four seconds.
    /// </summary>
    internal static bool IsFromLeader(ClusterInfo? cluster)
    {
        if (cluster?.Replicas is not { Count: > 0 })
        {
            return true; // one server, or a stream with one replica
        }

        return !string.IsNullOrEmpty(cluster.Leader) && IsInContact(cluster, _leaderContact);
    }

    /// <summary>Whether two answers are of one leader that did not stop leading in between.</summary>
    internal static bool IsSameLeader(ClusterInfo? one, ClusterInfo? other) =>
        string.Equals(one?.Leader, other?.Leader, StringComparison.Ordinal) && one?.LeaderSince == other?.LeaderSince;

    /// <summary>Whether the leader heard from the majority within a time. A server it has never heard of has no time: zero.</summary>
    internal static bool IsInContact(ClusterInfo cluster, TimeSpan within)
    {
        var replicas = cluster.Replicas ?? [];
        return 2 * (1 + replicas.Count(r => r.Active > TimeSpan.Zero && r.Active < within)) > 1 + replicas.Count;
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
            var delivered = consumer.Info.Delivered.ConsumerSeq;
            if (consumer.Info.NumAckPending > 0)
            {
                // A previous reader left unacknowledged deliveries: without a rewind JetStream would deliver newer
                // messages first and those ones only after AckWait, out of order.
                (consumer, delivered) = await RewindAsync(context, stream, config, consumer, timeout.Token).ConfigureAwait(false);
            }

            return new NatsBrokerConsumer(consumer, delivered, options, timeProvider);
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

    public ValueTask DeleteStreamAsync(string name, CancellationToken ct) =>
        ManageAsync(async context =>
        {
            try
            {
                await context.DeleteStreamAsync(name, ct).ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (ex.Error.Code == 404)
            {
                // Somebody else did it.
            }
        });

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
        // The code is one for every other failure too, so the text decides. The settings are not at fault: it can work a moment later.
        StreamCreateFailed when ex.Error.Description?.Contains(StoreNotWritten, StringComparison.OrdinalIgnoreCase) == true => new BrokerUnavailableException(Describe(ex), ex),
        ClusterNotAvailable or NotLeader or NotEnabledForAccount or NotEnabled or StreamOffline or StreamOfflineReason => new BrokerUnavailableException(Describe(ex), ex),
        NameInUse => new BrokerNameInUseException(Describe(ex), ex),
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

    /// <summary>Puts the consumer back to its acknowledgement floor.</summary>
    /// <returns>
    /// The consumer, and the number of its last delivery at that moment, as the server answers it with the rewind. Asked for afterwards it could count a
    /// record that the waiting request of another reader took meanwhile: nobody would miss that one, and the newer ones would be acknowledged.
    /// </returns>
    private async ValueTask<(INatsJSConsumer Consumer, ulong Delivered)> RewindAsync(
        NatsJSContext context, string stream, ConsumerConfig config, INatsJSConsumer consumer, CancellationToken ct)
    {
        if (options.UseConsumerReset)
        {
            // Sequence 0: back to the acknowledgement floor.
            var reset = await context.ResetConsumerAsync(stream, config.DurableName!, 0, ct).ConfigureAwait(false);
            return (await context.GetConsumerAsync(stream, config.DurableName!, ct).ConfigureAwait(false), reset.Delivered.ConsumerSeq);
        }

        // Servers without the reset API: re-create the consumer right after its acknowledgement floor.
        var floor = consumer.Info.AckFloor.StreamSeq;
        await context.DeleteConsumerAsync(stream, config.DurableName!, ct).ConfigureAwait(false);
        config.DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence;
        config.OptStartSeq = floor + 1;
        var created = await context.CreateOrUpdateConsumerAsync(stream, config, ct).ConfigureAwait(false);
        return (created, created.Info.Delivered.ConsumerSeq);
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
    private sealed class NatsBrokerConsumer(INatsJSConsumer consumer, ulong delivered, PipelineOptions options, TimeProvider timeProvider) : IBrokerConsumer
    {
        /// <summary>The number of the last delivery received; JetStream numbers the deliveries of a consumer without gaps.</summary>
        private ulong _lastDelivery = delivered;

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
