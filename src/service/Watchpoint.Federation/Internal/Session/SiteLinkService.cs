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
        var last = await states.LastAsync(entry.Link.Id, context.CancellationToken).ConfigureAwait(false);
        var ending = await sessions.RunAsync(entry, requestStream, responseStream.WriteAsync, dials: false, context.CancellationToken).ConfigureAwait(false);
        if (ending is { Connected: false, Reason: FedErrors.LoopDetectedCode or FedErrors.PeerMismatchCode or FedErrors.ProtocolUnsupportedCode or FedErrors.ProtocolInvalidCode })
        {
            // The administrator of this site has to see it too, also when the other one has hung up.
            await states.FailedAsync(entry.Link.Id, last, ending, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
