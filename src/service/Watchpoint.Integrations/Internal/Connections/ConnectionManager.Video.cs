using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>The video calls of the running connections (<see cref="IConnectionVideoChannel"/>).</summary>
internal sealed partial class ConnectionManager : IConnectionVideoChannel
{
    public Task<Result<VideoMessage>> CallAsync(ConnectionId connection, VideoMessage request, CancellationToken ct) =>
        VideoCalls.MoveOf(request) is null ? CallProviderAsync(connection, request, ct) : throw new InvalidOperationException("A camera is moved through its lock (IPtzChannel).");

    private async Task<Result<VideoMessage>> CallProviderAsync(ConnectionId connection, VideoMessage request, CancellationToken ct)
    {
        if (!_runtimes.TryGetValue(connection, out var runtime))
        {
            return IntegrationErrors.ConnectionNotFoundError(connection);
        }

        if (runtime.Running is not { Hosted: { } hosted, Services: { } services })
        {
            return IntegrationErrors.NotRunning(connection, ConnectionColumns.StateText(runtime.Status.State));
        }

        if (!ConnectorFeatures.Has<IVideoProvider>(hosted.Connector))
        {
            return VideoProviderErrors.NoProviderError();
        }

        using var late = new CancellationTokenSource(IConnectionVideoChannel.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        try
        {
            // A camera that is slow must not cost the connection of all others: the call ends here, before the limit that is a fault.
            return await runtime.CallAsync("video", (connector, token) => VideoCalls.ServeAsync((IVideoProvider)connector, services.Map, request, token).AsTask().WaitAsync(token),
                IConnectionVideoChannel.Timeout * 2, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return VideoProviderErrors.SourceFailedError();
        }
    }
}
