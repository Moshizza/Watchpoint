using Grpc.Core;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>The node's host link (gRPC, IHO §5.1): each host opens one session; the first message must be Hello.</summary>
internal sealed class HostLinkService(IsolatedHostManager hosts) : HostLink.HostLinkBase
{
    public override async Task Session(IAsyncStreamReader<HostToNode> requestStream, IServerStreamWriter<NodeToHost> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        if (!await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false) || requestStream.Current.BodyCase != HostToNode.BodyOneofCase.Hello)
        {
            return;
        }

        await hosts.AcceptAsync(requestStream.Current.Hello, requestStream, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    public override Task FetchPackage(FetchPackageRequest request, IServerStreamWriter<PackageChunk> responseStream, ServerCallContext context) =>
        throw new RpcException(new Status(StatusCode.Unimplemented, "Package distribution is for remote hosts (T4.02)."));
}
