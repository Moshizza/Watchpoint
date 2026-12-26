using System.Buffers.Binary;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>
/// The video calls of every connection of the cluster (spec IRT §7.7, VID §5): here when this node runs the connection, else a question to the node that
/// does. The answer can hold the password of a camera, so both are sealed: a listener on the event log servers reads nothing, and nobody but a node can ask.
/// </summary>
internal sealed class NodeVideoChannel(ConnectionManager local, IWorkOwnership ownership, INodeCalls calls, INodeSeal seal, TimeProvider time, ILogger<NodeVideoChannel> logger)
    : BackgroundService, IConnectionVideoChannel
{
    public const string Topic = "video";

    /// <summary>What the clocks of two nodes may differ (as the leases, spec CLU §5).</summary>
    private static readonly TimeSpan _skew = TimeSpan.FromSeconds(2);

    /// <summary>The owner says no by itself after <see cref="IConnectionVideoChannel.Timeout"/>; that answer is waited for.</summary>
    private static readonly TimeSpan _patience = IConnectionVideoChannel.Timeout + _skew;
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(5);
    private const int Head = 8 + 16;

    private readonly Dictionary<ConnectionId, Listener> _listening = [];
    /// <summary>The questions of the last seconds: none is answered twice.</summary>
    private readonly Dictionary<Guid, DateTimeOffset> _answered = [];
    private readonly SemaphoreSlim _changed = new(0, 1);

    public async Task<Result<VideoMessage>> CallAsync(ConnectionId connection, VideoMessage request, CancellationToken ct)
    {
        if (!ownership.IsClustered || ownership.OwnsConnection(connection) || local.Runtime(connection) is null)
        {
            return await local.CallAsync(connection, request, ct).ConfigureAwait(false);
        }

        var id = Guid.NewGuid();
        var question = new byte[Head + request.Json.Length];
        BinaryPrimitives.WriteInt64BigEndian(question, time.GetUtcNow().UtcTicks);
        id.TryWriteBytes(question.AsSpan(8));
        request.Json.Span.CopyTo(question.AsSpan(Head));
        var asked = await calls.CallAsync(Topic, connection.Value, seal.Seal(Question(connection), question), _patience, ct).ConfigureAwait(false);
        if (!asked.TryGetValue(out var answer, out var error))
        {
            return error.Code.Value == PipelineErrors.OperationNotTakenCode ? IntegrationErrors.NotRunning(connection, "elsewhere") : VideoProviderErrors.SourceFailedError();
        }

        if (!seal.Open(Answer(connection, id), answer).TryGetValue(out var opened, out _))
        {
            IntegrationLog.VideoMessageRefused(logger, connection.Value);
            return VideoProviderErrors.SourceFailedError();
        }

        using (opened)
        {
            return new VideoMessage(opened.Use(bytes => bytes.ToArray()), default);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        foreach (var listener in _listening.Values)
        {
            await listener.EndAsync(logger).ConfigureAwait(false);
        }

        _listening.Clear();
    }

    public override void Dispose()
    {
        _changed.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ownership.IsClustered)
        {
            return;
        }

        ownership.Changed += OnChanged;
        try
        {
            while (true)
            {
                try
                {
                    await ListenAsync(stoppingToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // An error that leaves a background service ends the host.
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    IntegrationLog.VideoNotListening(logger, ex.GetType().Name);
                }

                using var nap = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(Task.Delay(_interval, time, nap.Token), _changed.WaitAsync(nap.Token)).ConfigureAwait(false);
                await nap.CancelAsync().ConfigureAwait(false);
                stoppingToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The node stops.
        }
        finally
        {
            ownership.Changed -= OnChanged;
        }
    }

    /// <summary>Listens for exactly the connections of this node. What goes wrong is tried again in the next round: this must not end the node.</summary>
    private async Task ListenAsync(CancellationToken ct)
    {
        var owned = local.Known.Where(ownership.OwnsConnection).ToHashSet();
        foreach (var lost in _listening.Keys.Where(id => !owned.Contains(id)).ToList())
        {
            _listening.Remove(lost, out var listener);
            await listener!.EndAsync(logger).ConfigureAwait(false);
        }

        foreach (var gained in owned.Where(id => !_listening.ContainsKey(id)))
        {
            var listener = new Listener(question => AnswerAsync(gained, question));
            try
            {
                listener.Subscription = await calls.ListenAsync(Topic, gained.Value, listener.AnswerAsync, ct).ConfigureAwait(false);
                _listening[gained] = listener;
            }
#pragma warning disable CA1031 // Until the next round the other nodes hear that the connection does not run.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                listener.Ended = true;
                IntegrationLog.VideoNotListening(logger, ex is PipelineException known ? known.Error.Code.Value : ex.GetType().Name);
            }
        }
    }

    private async Task<byte[]> AnswerAsync(ConnectionId connection, ReadOnlyMemory<byte> sealedQuestion)
    {
        if (!seal.Open(Question(connection), sealedQuestion.Span).TryGetValue(out var opened, out _))
        {
            IntegrationLog.VideoMessageRefused(logger, connection.Value);
            return [];
        }

        byte[] question;
        using (opened)
        {
            question = opened.Use(bytes => bytes.ToArray());
        }

        if (question.Length < Head || !IsNew(new Guid(question.AsSpan(8, 16)), BinaryPrimitives.ReadInt64BigEndian(question)))
        {
            IntegrationLog.VideoMessageRefused(logger, connection.Value);
            return [];
        }

        var answered = await local.CallAsync(connection, new VideoMessage(question.AsMemory(Head), default), CancellationToken.None).ConfigureAwait(false);
        var answer = answered.TryGetValue(out var message, out var refused) ? message : VideoCalls.Refuse(refused);
        if (answer.Data.Length > 0 || answer.Json.Length > INodeCalls.MaxMessageBytes / 2)
        {
            // Pictures and exports are stored by the node that has them (VID §5).
            answer = VideoCalls.Refuse(VideoProviderErrors.SourceFailedError());
        }

        return seal.Seal(Answer(connection, new Guid(question.AsSpan(8, 16))), answer.Json.Span);
    }

    /// <summary>Whether a question is one of now that was not asked before: somebody who kept one cannot send it again.</summary>
    private bool IsNew(Guid id, long sentAt)
    {
        var now = time.GetUtcNow();
        var life = _patience + _skew;
        if (Math.Abs(now.UtcTicks - sentAt) > life.Ticks)
        {
            return false;
        }

        lock (_answered)
        {
            // Kept for as long as the time in it can still be right.
            foreach (var old in _answered.Where(a => now - a.Value > life * 2).Select(a => a.Key).ToList())
            {
                _answered.Remove(old);
            }

            return _answered.TryAdd(id, now);
        }
    }

    private void OnChanged(WorkOwnershipChange change)
    {
        if (!change.Work.IsPartition && _changed.CurrentCount == 0)
        {
            try
            {
                _changed.Release();
            }
            catch (SemaphoreFullException)
            {
                // Two changes at once: one round sees both.
            }
        }
    }

    private static string Question(ConnectionId connection) => $"video|{connection.Value:N}";

    private static string Answer(ConnectionId connection, Guid id) => $"video|{connection.Value:N}|{id:N}";

    /// <summary>
    /// A subscription. Once it was given up it answers nobody, also when its end failed and questions still arrive: another one, here or on the next
    /// node, may answer them.
    /// </summary>
    private sealed class Listener(Func<ReadOnlyMemory<byte>, Task<byte[]>> answer)
    {
        private volatile bool _ended;

        public bool Ended
        {
            set => _ended = value;
        }

        public IAsyncDisposable? Subscription { get; set; }

        public Task<byte[]> AnswerAsync(ReadOnlyMemory<byte> question) =>
            _ended ? throw new InvalidOperationException("This node no longer listens for the connection.") : answer(question);

        public async Task EndAsync(ILogger logger)
        {
            _ended = true;
            try
            {
                await Subscription!.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // It answers nobody any more; the others still have to be ended.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                IntegrationLog.VideoNotListening(logger, ex.GetType().Name);
            }
        }
    }
}
