using System.Buffers.Text;
using System.IO.Pipelines;
using System.Text;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Internal.Files;

/// <summary>
/// File content on its way between the nodes (spec CLU §10, FIL §8): the JetStream Object Store bucket <c>wp_files</c>, on a connection of its own so that
/// leases do not queue behind it. One copy, a size limit and an hour at most: nothing in it is needed, so a bucket whose server is gone is made again elsewhere.
/// </summary>
internal sealed class ObjectStoreTransport(Func<NatsOpts> natsOptions, ClusterSettings settings, IClusterMembership membership, TimeProvider time, ILogger logger)
    : IFileTransport, IAsyncDisposable
{
    /// <summary>What a file that is on the way takes at the least; a smaller bucket is not made.</summary>
    internal const long SmallestBucket = 256L * 1024 * 1024;

    private const int InsufficientStorage = 10047;
    private const int StreamNotFound = 10059;
    private const int NameInUse = 10058;
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _maxAge = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly string _bucket = settings.BucketPrefix + "files";
    private readonly string _news = settings.BucketPrefix + "files.news";
    private NatsConnection? _connection;
    private Bucket? _open;
    private DateTimeOffset? _failingSince;
    private Task _listening = Task.CompletedTask;
    private int _disposed;

    public event Action? News;

    /// <summary>How long the bucket may not answer, with a majority there, before it is made again.</summary>
    internal TimeSpan RenewAfter { get; set; } = TimeSpan.FromMinutes(1);

    public IReadOnlySet<NodeId> Nodes => membership.Members
        .Where(m => m.State is NodeState.Active or NodeState.Draining or NodeState.Drained or NodeState.Standby).Select(m => m.Id)
        .Append(membership.Self).ToHashSet();

    public IReadOnlySet<NodeId> Members => membership.Members.Where(m => m.State != NodeState.Left).Select(m => m.Id).ToHashSet();

    private string Stream => "OBJ_" + _bucket;

    private string MetaSubject => "$O." + _bucket + ".M.";

    public async ValueTask<FilesUnderway?> ListAsync(CancellationToken ct)
    {
        if (!membership.HasQuorum)
        {
            _failingSince = null;
            return null;
        }

        try
        {
            var bucket = await OpenAsync(ct).ConfigureAwait(false);
            using var limit = Limit(ct);

            // One question for all: with many small files on a slow line one for each took so long that a bucket that works seemed dead.
            // Not the client's own list either: on an empty bucket it waits for the first object (3.3.2).
            var info = await JetStream().GetStreamAsync(Stream, new StreamInfoRequest { SubjectsFilter = MetaSubject + ">" }, limit.Token).ConfigureAwait(false);
            _failingSince = null;
            var hashes = (info.Info.State.Subjects?.Keys ?? []).Select(s => Encoding.UTF8.GetString(Base64Url.DecodeFromChars(s.AsSpan(MetaSubject.Length))));
            return new FilesUnderway(bucket.Capacity, info.Info.State.Bytes, hashes.ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _open = null;
            if (time.GetUtcNow() - (_failingSince ??= time.GetUtcNow()) >= RenewAfter)
            {
                // Its only server is gone, but the others are a majority: what was on the way is sent again.
                ClusterLog.FileBucketRenewed(logger, _bucket, ex.Message);
                using var limit = Limit(ct);
                await JetStream().DeleteStreamAsync(Stream, limit.Token).ConfigureAwait(false);
                _failingSince = null;
            }

            throw;
        }
    }

    public async ValueTask SendAsync(string sha256, Stream content, CancellationToken ct)
    {
        var bucket = await OpenAsync(ct).ConfigureAwait(false);
        var meta = new ObjectMetadata { Name = sha256 };
        try
        {
            await bucket.Store.PutAsync(meta, content, leaveOpen: true, ct).ConfigureAwait(false);
        }
        catch when (!string.IsNullOrEmpty(meta.Nuid))
        {
            // The client leaves the parts it has written: they would take the room of others for an hour, as those of a node that dies do.
            try
            {
                using var limit = Limit(CancellationToken.None);
                await JetStream().PurgeStreamAsync(Stream, new StreamPurgeRequest { Filter = "$O." + _bucket + ".C." + meta.Nuid }, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NatsException or OperationCanceledException)
            {
                ClusterLog.FilePartsLeft(logger, _bucket, ex.Message);
            }

            throw;
        }
    }

    public async ValueTask<Stream?> OpenAsync(string sha256, CancellationToken ct)
    {
        var bucket = await OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await bucket.Store.GetInfoAsync(sha256, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (NatsObjNotFoundException)
        {
            // The list names it as long as the note that it was removed is there.
            await ForgetAsync(sha256, ct).ConfigureAwait(false);
            return null;
        }

        return new ObjectStream(bucket.Store, sha256, time);
    }

    public async ValueTask RemoveAsync(string sha256, CancellationToken ct)
    {
        var bucket = await OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await bucket.Store.DeleteAsync(sha256, ct).ConfigureAwait(false);
        }
        catch (NatsObjNotFoundException)
        {
            // Another node was faster.
        }

        await ForgetAsync(sha256, ct).ConfigureAwait(false);
    }

    // The client leaves a note that an object was here; with many small files these would soon be most of the bucket.
    private async Task ForgetAsync(string sha256, CancellationToken ct)
    {
        var subject = MetaSubject + Convert.ToBase64String(Encoding.UTF8.GetBytes(sha256)).Replace('+', '-').Replace('/', '_');
        await JetStream().PurgeStreamAsync(Stream, new StreamPurgeRequest { Filter = subject }, ct).ConfigureAwait(false);
    }

    public async ValueTask NotifyAsync(CancellationToken ct)
    {
        if (membership.HasQuorum)
        {
            await Connection().PublishAsync(_news, membership.Self.ToString(), cancellationToken: ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _listening.ConfigureAwait(false);
        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (NatsException ex)
            {
                ClusterLog.ConnectionCloseFailed(logger, ex.Message);
            }
        }

        _stopping.Dispose();
        _opening.Dispose();
    }

    private NatsConnection Connection()
    {
        lock (_stopping)
        {
            if (_connection is null)
            {
                ObjectDisposedException.ThrowIf(_disposed == 1, this);
                _connection = new NatsConnection(natsOptions());
                _listening = Task.Run(() => ListenAsync(_connection, _stopping.Token), CancellationToken.None);
            }

            return _connection;
        }
    }

    private NatsJSContext JetStream() => new(Connection());

    private static CancellationTokenSource Limit(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        return limit;
    }

    private async Task ListenAsync(NatsConnection connection, CancellationToken ct)
    {
        var self = membership.Self.ToString();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var message in connection.SubscribeAsync<string>(_news, cancellationToken: ct).ConfigureAwait(false))
                {
                    if (message.Data != self)
                    {
                        News?.Invoke();
                    }
                }
            }
            catch (Exception ex) when (ex is NatsException or OperationCanceledException)
            {
                // The nodes look from time to time as well.
                await Task.Delay(settings.RenewInterval, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async ValueTask<Bucket> OpenAsync(CancellationToken ct)
    {
        if (_open is { } open)
        {
            return open;
        }

        await _opening.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _open ??= await FindOrCreateAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _opening.Release();
        }
    }

    private async Task<Bucket> FindOrCreateAsync(CancellationToken ct)
    {
        using var limit = Limit(ct);
        var jetStream = JetStream();
        var context = new NatsObjContext(jetStream);
        NatsJSApiException? inUse = null;
        for (var capacity = settings.FileTransportBytes; ; capacity = Math.Max(capacity / 2, SmallestBucket))
        {
            try
            {
                var existing = await jetStream.GetStreamAsync(Stream, cancellationToken: limit.Token).ConfigureAwait(false);
                return new Bucket(await context.GetObjectStoreAsync(_bucket, limit.Token).ConfigureAwait(false), existing.Info.Config.MaxBytes);
            }
            catch (NatsJSApiException ex) when (ex.Error.ErrCode == StreamNotFound)
            {
                if (inUse is not null)
                {
                    // Another node makes it, and it cannot be read yet: the next try finds it.
                    throw inUse;
                }

                // The first node makes it.
            }

            try
            {
                await context.CreateObjectStoreAsync(
                    new NatsObjConfig(_bucket) { MaxBytes = capacity, MaxAge = _maxAge, NumberOfReplicas = 1, Storage = NatsObjStorageType.File }, limit.Token).ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (ex.Error.ErrCode == InsufficientStorage && capacity > SmallestBucket)
            {
                // The event log comes first: with the room that it leaves.
            }
            catch (NatsJSApiException ex) when (ex.Error.ErrCode == NameInUse)
            {
                // Another node was faster and made it with another size: that one is taken, not made smaller here.
                inUse = ex;
            }
        }
    }

    private sealed record Bucket(INatsObjStore Store, long Capacity);

    /// <summary>An object as a stream that is read: the client writes into one. What is wrong with the object is <see cref="InvalidDataException"/>.</summary>
    private sealed class ObjectStream : Stream
    {
        private readonly CancellationTokenSource _closed = new();
        private readonly Pipe _pipe = new();
        private readonly Stream _reader;
        private readonly Task _writing;
        private readonly TimeProvider _time;

        public ObjectStream(INatsObjStore store, string name, TimeProvider time)
        {
            _time = time;
            _reader = _pipe.Reader.AsStream();
            _writing = Task.Run(() => WriteAsync(store, name), CancellationToken.None);
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>
        /// The client waits for ever for parts that are not there any more (3.3.2), for example when another node takes the object off the way at this moment; the
        /// copies of this node would stand still with it.
        /// </summary>
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var silent = new CancellationTokenSource(_timeout, _time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(silent.Token, cancellationToken);
            try
            {
                return await _reader.ReadAsync(buffer, either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (silent.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidDataException("Nothing more of it comes.", ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed.IsCancellationRequested)
            {
                _closed.Cancel();
                _reader.Dispose();
                _ = _writing.ContinueWith(_ => _closed.Dispose(), TaskScheduler.Default);
            }

            base.Dispose(disposing);
        }

        private async Task WriteAsync(INatsObjStore store, string name)
        {
            Exception? failure = null;
            try
            {
                await store.GetAsync(name, _pipe.Writer.AsStream(leaveOpen: true), leaveOpen: true, _closed.Token).ConfigureAwait(false);
            }
            catch (NatsObjException ex)
            {
                failure = new InvalidDataException(ex.Message, ex);
            }
#pragma warning disable CA1031 // Whatever it is, the reader gets it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ex;
            }

            await _pipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
        }
    }
}
