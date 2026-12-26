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

    private readonly Dictionary<ConnectionId, IAsyncDisposable> _listening = [];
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
        foreach (var subscription in _listening.Values)
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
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
                await ListenAsync(stoppingToken).ConfigureAwait(false);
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

    /// <summary>Listens for exactly the connections of this node.</summary>
    private async Task ListenAsync(CancellationToken ct)
    {
        var owned = local.Known.Where(ownership.OwnsConnection).ToHashSet();
        try
        {
            foreach (var lost in _listening.Keys.Where(id => !owned.Contains(id)).ToList())
            {
                _listening.Remove(lost, out var subscription);
                await subscription!.DisposeAsync().ConfigureAwait(false);
            }

            foreach (var gained in owned.Where(id => !_listening.ContainsKey(id)))
            {
                _listening[gained] = await calls.ListenAsync(Topic, gained.Value, question => AnswerAsync(gained, question), ct).ConfigureAwait(false);
            }
        }
        catch (PipelineException ex)
        {
            // The next round tries again; until then the other nodes hear that the connection does not run.
            IntegrationLog.VideoNotListening(logger, ex.Error.Code.Value);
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

        // An old question is one somebody kept and sent again.
        if (question.Length < Head || (time.GetUtcNow() - new DateTimeOffset(BinaryPrimitives.ReadInt64BigEndian(question), TimeSpan.Zero)).Duration() > _patience + _skew)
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
}
