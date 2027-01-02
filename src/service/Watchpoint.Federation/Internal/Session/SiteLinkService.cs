using Grpc.Core;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Session;

/// <summary>The side that is dialled. The handshake of TLS let only the other end of a link in; each session looks again.</summary>
internal sealed class SiteLinkService(LinkSessions sessions, LinkStates states, LinkStore links, TimeProvider time) : SiteLink.SiteLinkBase
{
    public override async Task Session(IAsyncStreamReader<Envelope> requestStream, IServerStreamWriter<Envelope> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var entry = LinkTrust.Authenticate(context.GetHttpContext().Connection.ClientCertificate, links, time.GetUtcNow())
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, FedErrors.LinkRevokedCode));
        var (reason, connected) = await sessions.RunAsync(entry, requestStream, responseStream.WriteAsync, dials: false, context.CancellationToken).ConfigureAwait(false);
        if (!connected && reason is (FedErrors.LoopDetectedCode or FedErrors.PeerMismatchCode or FedErrors.ProtocolUnsupportedCode or FedErrors.ProtocolInvalidCode))
        {
            // The administrator of this site has to see it too, also when the other one has hung up.
            await states.FailedAsync(entry.Link.Id, reason, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
