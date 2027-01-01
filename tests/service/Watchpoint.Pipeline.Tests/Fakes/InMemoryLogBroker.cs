using System.Runtime.CompilerServices;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Tests.Fakes;

/// <summary>
/// In-memory stand-in for JetStream (spec PIP §14): streams with sequences, deduplication by message id, ordered reads,
/// durable consumers with an acknowledgement floor, and stream management. Failures are injected by the tests.
/// Everything completes synchronously unless a test holds an acknowledgement or a consumer is idle.
/// </summary>
internal sealed class InMemoryLogBroker(TimeProvider timeProvider) : ILogBroker
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Stream> _streams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StreamSettings> _settings = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Stream, string Name), long> _ackFloors = [];
    private readonly List<(string MessageId, string Subject)> _publishAttempts = [];

    public bool IsConnected { get; set; } = true;

    /// <summary>Publishes fail with "unavailable" while this returns true (attempt number per message id, 1-based).</summary>
    public Func<BrokerMessage, int, PublishFault>? PublishFault { get; set; }

    /// <summary>When set, a publish is stored at once but its acknowledgement waits for this task.</summary>
    public Task? AckGate { get; set; }

    /// <summary>The next read breaks off with "unavailable" after this many messages.</summary>
    public int? BreakNextReadAfter { get; set; }

    /// <summary>The next so many searches by time are answered by a server that has not got the records yet: the broker says so.</summary>
    public int SearchesInVain { get; set; }

    /// <summary>The simple question for the state is answered by a former leader that has the streams only up to here.</summary>
    public long? FormerLeaderEnd { get; set; }

    /// <summary>How often a state was asked for that the majority confirms: each can take a second.</summary>
    public int Confirmations { get; private set; }

    /// <summary>A quiet stream of a cluster: its leader hears from nobody, so an end without a mark is not confirmed before this completes.</summary>
    public Task Contact { get; set; } = Task.CompletedTask;

    /// <summary>Questions for the state of a stream get no answer.</summary>
    public bool StateUnavailable { get; set; }

    /// <summary>The filters of the reads so far.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Reads { get; } = [];

    /// <summary>The storage JetStream can reserve for streams (sum of <see cref="StreamSettings.MaxBytes"/>).</summary>
    public long StorageLimit { get; set; } = long.MaxValue;

    /// <summary>
    /// As in a cluster: a reservation counts for the next placement only after this time (the servers report their storage at most once
    /// a second), and a stream placed meanwhile reserves more than there is.
    /// </summary>
    public TimeSpan ReservationDelay { get; set; }

    /// <summary>Stream creations and updates throw what this returns (stream name), when it returns something.</summary>
    public Func<string, Exception?>? ManagementFault { get; set; }

    /// <summary>
    /// Streams a cluster does not show yet: a new stream takes its name when it is proposed, and is read when the server that leads it has made it.
    /// </summary>
    public Func<string, bool>? NotShownYet { get; set; }

    private readonly Dictionary<string, DateTimeOffset> _reservedAt = new(StringComparer.Ordinal);

    public IReadOnlyList<(string MessageId, string Subject)> PublishAttempts
    {
        get
        {
            // Under the lock: whoever sees an attempt knows that the broker is done with it, and with the gate it has to wait for.
            lock (_gate)
            {
                return [.. _publishAttempts];
            }
        }
    }

    public List<string> ManagementCalls { get; } = [];

    public int Opens { get; private set; }

    public IReadOnlyList<StoredMessage> Messages(string stream)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(stream, out var s) ? [.. s.Messages] : [];
        }
    }

    public IReadOnlyDictionary<string, StreamSettings> Streams => _settings;

    /// <summary>Retention: removes the messages up to a sequence.</summary>
    public void Purge(string stream, long upToSequence)
    {
        lock (_gate)
        {
            _streams[stream].Messages.RemoveAll(m => m.Sequence <= upToSequence);
        }
    }

    /// <summary>The duplicate window is over: the stream no longer knows the message ids it stored.</summary>
    public void ForgetIds()
    {
        lock (_gate)
        {
            foreach (var stream in _streams.Values)
            {
                stream.Dedup.Clear();
            }
        }
    }

    public void AddStream(StreamSettings settings) => _settings[settings.Name] = settings;

    /// <summary>The server lost the stream: it says so until the stream is created again.</summary>
    public void Lose(string stream)
    {
        lock (_gate)
        {
            _streams.Remove(stream);
            _settings.Remove(stream);
            _lost.Add(stream);
            foreach (var key in _ackFloors.Keys.Where(k => k.Stream == stream).ToList())
            {
                _ackFloors.Remove(key);
            }
        }
    }

    /// <summary>A copy of a stream and its consumers, as a backup of the server's files holds it.</summary>
    public Backup Take(string stream)
    {
        lock (_gate)
        {
            var s = _streams[stream];
            return new Backup(stream, [.. s.Messages], s.LastSequence, s.Created, _ackFloors.Where(a => a.Key.Stream == stream).ToDictionary(a => a.Key, a => a.Value),
                _generations.Where(a => a.Key.Stream == stream).ToDictionary(a => a.Key, a => a.Value));
        }
    }

    /// <summary>The server's files are put back: the stream keeps its creation time and ends where it did then.</summary>
    public void Restore(Backup backup)
    {
        lock (_gate)
        {
            var s = _streams[backup.Stream] = new Stream { LastSequence = backup.LastSequence, Created = backup.Created };
            s.Messages.AddRange(backup.Messages);
            foreach (var message in backup.Messages)
            {
                s.Dedup[message.Headers[LogMessageCodec.MessageIdHeader]] = message.Sequence;
            }

            foreach (var (key, floor) in backup.Floors)
            {
                _ackFloors[key] = floor;
            }

            _restarts++;
            foreach (var key in _generations.Keys.Where(k => k.Stream == backup.Stream).ToList())
            {
                _generations.Remove(key);
            }

            foreach (var (key, generation) in backup.Generations)
            {
                _generations[key] = generation;
            }
        }
    }

    public ValueTask<(long Sequence, BrokerStoredMessage Message)?> GetNextMessageAsync(string stream, long sequence, CancellationToken ct)
    {
        lock (_gate)
        {
            var message = _streams.TryGetValue(stream, out var s) ? s.Messages.FirstOrDefault(m => m.Sequence >= sequence) : null;
            return ValueTask.FromResult<(long, BrokerStoredMessage)?>(message is null
                ? null
                : (message.Sequence, new BrokerStoredMessage(message.Headers.GetValueOrDefault(LogMessageCodec.MessageIdHeader), message.Time)));
        }
    }

    /// <summary>A message deleted out of the middle: a purge of a deleted target, or retention.</summary>
    public void Remove(string stream, long sequence)
    {
        lock (_gate)
        {
            _streams[stream].Messages.RemoveAll(m => m.Sequence == sequence);
        }
    }

    internal sealed record Backup(
        string Stream, List<StoredMessage> Messages, long LastSequence, DateTimeOffset Created,
        Dictionary<(string Stream, string Name), long> Floors, Dictionary<(string Stream, string Name), int> Generations);

    private int _restarts;
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Stream, string Name), int> _generations = [];

    public ValueTask<BrokerStoredMessage?> GetMessageAsync(string stream, long sequence, CancellationToken ct)
    {
        if (StateUnavailable)
        {
            throw new BrokerUnavailableException("injected: no answer");
        }

        lock (_gate)
        {
            var message = _streams.TryGetValue(stream, out var s) ? s.Messages.FirstOrDefault(m => m.Sequence == sequence) : null;
            return ValueTask.FromResult(message is null
                ? null
                : new BrokerStoredMessage(message.Headers.GetValueOrDefault(LogMessageCodec.MessageIdHeader), message.Time));
        }
    }

    public async ValueTask<BrokerAck> PublishAsync(BrokerMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BrokerAck ack;
        Task? gate;
        lock (_gate)
        {
            _publishAttempts.Add((message.MessageId, message.Subject));
            var attempt = _publishAttempts.Count(a => a.MessageId == message.MessageId);
            var fault = PublishFault?.Invoke(message, attempt) ?? Fakes.PublishFault.None;
            if (fault == Fakes.PublishFault.Lost)
            {
                throw new BrokerUnavailableException("injected: publish lost");
            }

            if (fault == Fakes.PublishFault.Rejected)
            {
                throw new BrokerRejectedException("injected: rejected");
            }

            if (_lost.Contains(message.Stream))
            {
                throw new BrokerUnavailableException("no response from stream");
            }

            if (!_streams.TryGetValue(message.Stream, out var stream))
            {
                _streams[message.Stream] = stream = new Stream { Created = timeProvider.GetUtcNow() };
            }

            if (stream.Dedup.TryGetValue(message.MessageId, out var existing))
            {
                ack = new BrokerAck(existing, Duplicate: true);
            }
            else if (message.ExpectedLastSubjectSequenceSubject is { } filter
                && (stream.Messages.LastOrDefault(m => LogNaming.Matches(filter, m.Subject))?.Sequence ?? 0) != message.ExpectedLastSubjectSequence)
            {
                throw new BrokerWrongLastSequenceException("wrong last sequence (10071)");
            }
            else
            {
                var sequence = ++stream.LastSequence;
                var headers = message.Headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);
                stream.Messages.Add(new StoredMessage(sequence, message.Subject, headers, message.Payload) { Time = timeProvider.GetUtcNow() });
                stream.Dedup[message.MessageId] = sequence;
                ack = new BrokerAck(sequence, Duplicate: false);
            }

            if (fault == Fakes.PublishFault.AckLost)
            {
                throw new BrokerUnavailableException("injected: acknowledgement lost");
            }

            gate = AckGate;
        }

        if (gate is not null)
        {
            await gate.WaitAsync(ct);
        }

        return ack;
    }

    public ValueTask<BrokerLastMessage?> GetLastAsync(string stream, string filter, CancellationToken ct)
    {
        lock (_gate)
        {
            var last = _streams.TryGetValue(stream, out var s) ? s.Messages.LastOrDefault(m => LogNaming.Matches(filter, m.Subject)) : null;
            return ValueTask.FromResult(last is null ? null : new BrokerLastMessage(last.Sequence, last.Headers.GetValueOrDefault(LogMessageCodec.MessageIdHeader)));
        }
    }

    public ValueTask<BrokerStreamState> GetStateAsync(string stream, CancellationToken ct) =>
        FormerLeaderEnd is { } end ? OfFormerLeaderAsync(stream, end) : StateAsync(stream);

    public async ValueTask<BrokerStreamState> GetConfirmedStateAsync(string stream, bool mark, CancellationToken ct)
    {
        Confirmations++;
        if (!mark)
        {
            await Contact.WaitAsync(ct);
        }

        return await StateAsync(stream);
    }

    private ValueTask<BrokerStreamState> StateAsync(string stream)
    {
        if (StateUnavailable)
        {
            throw new BrokerUnavailableException("injected: no answer");
        }

        lock (_gate)
        {
            if (_lost.Contains(stream))
            {
                throw new BrokerStreamNotFoundException("stream not found (10059)");
            }

            if (!_streams.TryGetValue(stream, out var s))
            {
                return ValueTask.FromResult(new BrokerStreamState(0, 0, 0));
            }

            var first = s.Messages.Count > 0 ? s.Messages[0].Sequence : s.LastSequence + 1;
            return ValueTask.FromResult(new BrokerStreamState(first, s.LastSequence, s.Messages.Count, s.Created));
        }
    }

    public ValueTask<long?> FindSequenceAsync(string stream, IReadOnlyList<string> filters, DateTimeOffset from, long? toSequence, CancellationToken ct)
    {
        lock (_gate)
        {
            if (SearchesInVain > 0)
            {
                SearchesInVain--;
                throw new BrokerUnavailableException("injected: the server that searched is behind");
            }

            return ValueTask.FromResult(_streams.TryGetValue(stream, out var s)
                ? s.Messages.FirstOrDefault(m => m.Time >= from && m.Sequence <= (toSequence ?? long.MaxValue) && !LogNaming.IsMark(m.Subject) && filters.Any(f => LogNaming.Matches(f, m.Subject)))?.Sequence
                : null);
        }
    }

    private async ValueTask<BrokerStreamState> OfFormerLeaderAsync(string stream, long end) =>
        await StateAsync(stream) is var state && state.LastSequence > end ? state with { LastSequence = end } : state;

    public async IAsyncEnumerable<BrokerDelivery> ReadAsync(
        string stream, IReadOnlyList<string> filters, long fromSequence, long toSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        filters.ToList().ForEach(Reads.Enqueue);
        var breakAfter = BreakNextReadAfter;
        BreakNextReadAfter = null;
        var delivered = 0;
        foreach (var message in Matching(stream, filters, fromSequence - 1, int.MaxValue))
        {
            if (message.Sequence > toSequence)
            {
                yield break;
            }

            if (breakAfter == delivered)
            {
                throw new BrokerUnavailableException("injected: read broke off");
            }

            delivered++;
            yield return message;
        }
    }

    public ValueTask<IBrokerConsumer> OpenConsumerAsync(string stream, BrokerConsumerSettings settings, CancellationToken ct)
    {
        Opens++;
        lock (_gate)
        {
            if (_generations.GetValueOrDefault((stream, settings.Name)) < settings.Generation)
            {
                _ackFloors.Remove((stream, settings.Name));
            }

            _generations[(stream, settings.Name)] = Math.Max(_generations.GetValueOrDefault((stream, settings.Name)), settings.Generation);
            _ackFloors.TryAdd((stream, settings.Name), 0);
        }

        // Opening rewinds to the acknowledgement floor, like the JetStream broker does.
        return ValueTask.FromResult<IBrokerConsumer>(new Consumer(this, stream, settings));
    }

    public ValueTask<StreamSettings?> GetStreamAsync(string name, CancellationToken ct)
    {
        ManagementCalls.Add("get " + name);
        return ValueTask.FromResult(NotShownYet?.Invoke(name) == true ? null : _settings.GetValueOrDefault(name));
    }

    public ValueTask CreateStreamAsync(StreamSettings settings, CancellationToken ct)
    {
        ManagementCalls.Add("create " + settings.Name);
        Fail(settings.Name); // a full server says that before it says that the name is in use
        if (_settings.TryGetValue(settings.Name, out var there)
            && (!there.Subjects.SequenceEqual(settings.Subjects) || !(there with { Subjects = settings.Subjects }).Equals(settings)))
        {
            throw new BrokerNameInUseException("stream name already in use with a different configuration (10058)");
        }

        Reserve(settings);
        return ValueTask.CompletedTask;
    }

    public ValueTask UpdateStreamAsync(StreamSettings settings, CancellationToken ct)
    {
        ManagementCalls.Add("update " + settings.Name);
        Fail(settings.Name);
        Reserve(settings);
        return ValueTask.CompletedTask;
    }

    /// <summary>How long a deletion is on its way, by how many were asked for before.</summary>
    public Func<int, TimeSpan>? DeletionDelay { get; set; }

    public async ValueTask DeleteStreamAsync(string name, CancellationToken ct)
    {
        var before = ManagementCalls.Count(c => c == "delete " + name);
        ManagementCalls.Add("delete " + name);
        if (DeletionDelay?.Invoke(before) is { } delay && delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, timeProvider, ct);
        }

        _settings.Remove(name);
        _streams.Remove(name);
    }

    private void Fail(string stream)
    {
        if (ManagementFault?.Invoke(stream) is { } fault)
        {
            throw fault;
        }
    }

    private void Reserve(StreamSettings settings)
    {
        var known = timeProvider.GetUtcNow() - ReservationDelay;
        var others = _settings.Where(s => s.Key != settings.Name && !(_reservedAt.TryGetValue(s.Key, out var at) && at > known)).Sum(s => Math.Max(0, s.Value.MaxBytes)); // without a limit nothing is reserved

        // A full server takes not even a stream that reserves nothing.
        if (settings.MaxBytes > StorageLimit - others || (settings.MaxBytes < 0 && others >= StorageLimit))
        {
            throw new BrokerStorageException("insufficient storage resources available (10047)");
        }

        _settings[settings.Name] = settings;
        if (_lost.Remove(settings.Name))
        {
            _streams[settings.Name] = new Stream { Created = timeProvider.GetUtcNow() };
        }

        _reservedAt[settings.Name] = timeProvider.GetUtcNow();
    }

    private List<BrokerDelivery> Matching(string stream, IReadOnlyList<string> filters, long afterSequence, int max)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(stream, out var s))
            {
                return [];
            }

            return [.. s.Messages
                .Where(m => m.Sequence > afterSequence && filters.Any(f => LogNaming.Matches(f, m.Subject)))
                .Take(max)
                .Select(m => new BrokerDelivery(m.Sequence, m.Subject, m.Headers, m.Payload))];
        }
    }

    internal sealed record StoredMessage(long Sequence, string Subject, IReadOnlyDictionary<string, string> Headers, byte[] Payload)
    {
        public DateTimeOffset Time { get; init; }
    }

    private sealed class Stream
    {
        public List<StoredMessage> Messages { get; } = [];

        public Dictionary<string, long> Dedup { get; } = new(StringComparer.Ordinal);

        public long LastSequence { get; set; }

        public DateTimeOffset Created { get; init; }
    }

    private sealed class Consumer(InMemoryLogBroker broker, string stream, BrokerConsumerSettings settings) : IBrokerConsumer
    {
        private long _cursor = broker._ackFloors[(stream, settings.Name)];
        private int _restarts = broker._restarts;

        public async ValueTask<BrokerFetch> FetchAsync(int maxMessages, TimeSpan maxWait, CancellationToken ct)
        {
            // After the server was restarted on other files, the consumer goes on from the position those hold.
            if (_restarts != broker._restarts)
            {
                _restarts = broker._restarts;
                _cursor = broker._ackFloors[(stream, settings.Name)];
            }

            var messages = broker.Matching(stream, settings.Filters, _cursor, maxMessages);
            if (messages.Count == 0)
            {
                await Task.Delay(maxWait, broker.TimeProvider, ct);
                return new BrokerFetch([], _ => ValueTask.CompletedTask);
            }

            _cursor = messages[^1].Sequence;
            var last = _cursor;
            return new BrokerFetch(messages, _ =>
            {
                lock (broker._gate)
                {
                    var key = (stream, settings.Name);
                    broker._ackFloors[key] = Math.Max(broker._ackFloors[key], last);
                }

                return ValueTask.CompletedTask;
            });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private TimeProvider TimeProvider => timeProvider;
}

internal enum PublishFault
{
    /// <summary>The publish succeeds.</summary>
    None,

    /// <summary>The message never reaches the stream.</summary>
    Lost,

    /// <summary>The message is stored but its acknowledgement is lost.</summary>
    AckLost,

    /// <summary>The broker refuses the message for good.</summary>
    Rejected,
}
