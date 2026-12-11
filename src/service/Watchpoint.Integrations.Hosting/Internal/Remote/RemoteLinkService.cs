using System.IO.Compression;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Internal.Remote;

/// <summary>
/// The host link of remote hosts (IHO §5.1, §8–§9), served on the mTLS listener only. The TLS handshake already authenticated
/// the client certificate; each call checks it again (a host deleted or disabled since the connection opened is refused).
/// </summary>
internal sealed class RemoteLinkService(RemoteHostManager hosts, ILoggerFactory loggers) : HostLink.HostLinkBase
{
    /// <summary>The size of a package chunk (IHO §9).</summary>
    public const int ChunkBytes = 1024 * 1024;

    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Integrations.Hosting");

    public override async Task Session(IAsyncStreamReader<HostToNode> requestStream, IServerStreamWriter<NodeToHost> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        var (authenticated, address) = Authenticate(context);
        if (!await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false) || requestStream.Current.BodyCase != HostToNode.BodyOneofCase.Hello)
        {
            return;
        }

        await hosts.AcceptAsync(authenticated, address, requestStream.Current.Hello, requestStream, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A package a connection on a remote host uses, by id, version and manifest hash, as a zip in chunks of 1 MiB; the last
    /// chunk carries the total size. The host verifies it itself (IHO §9). Only packages of connections placed on remote hosts
    /// are served.
    /// </summary>
    public override async Task FetchPackage(FetchPackageRequest request, IServerStreamWriter<PackageChunk> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        Authenticate(context);
        if (hosts.PackageDir(request.PackageId, request.Version, request.Sha256) is not { } dir)
        {
            throw new RpcException(new Status(StatusCode.NotFound, HostingErrors.PackageTransferFailed));
        }

        var archive = Path.Combine(Path.GetTempPath(), $"wp-package-{Guid.NewGuid():N}.zip");
        try
        {
            await ZipFile.CreateFromDirectoryAsync(dir, archive, CompressionLevel.Fastest, includeBaseDirectory: false, context.CancellationToken).ConfigureAwait(false);
            await using var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var total = (ulong)stream.Length;
            var buffer = new byte[ChunkBytes];
            ulong offset = 0;
            do
            {
                var read = await stream.ReadAtLeastAsync(buffer, ChunkBytes, throwOnEndOfStream: false, context.CancellationToken).ConfigureAwait(false);
                var chunk = new PackageChunk { Offset = offset, Data = ByteString.CopyFrom(buffer, 0, read) };
                offset += (ulong)read;
                if (offset == total)
                {
                    chunk.TotalSize = total;
                }

                await responseStream.WriteAsync(chunk, context.CancellationToken).ConfigureAwait(false);
            }
            while (offset < total);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    private (RemoteAuthentication Authenticated, string Address) Authenticate(ServerCallContext context)
    {
        var connection = context.GetHttpContext().Connection;
        var address = connection.RemoteIpAddress is { } ip ? $"{ip}:{connection.RemotePort}" : "unknown";
        var authenticated = hosts.Authenticator.Authenticate(connection.ClientCertificate);
        if (!authenticated.Accepted)
        {
            HostingLog.RemoteAuthenticationRefused(_logger, address, authenticated.Refusal!, connection.ClientCertificate?.Subject ?? "-", authenticated.Thumbprint ?? "-");
            throw new RpcException(new Status(StatusCode.PermissionDenied, HostingErrors.SessionRefused));
        }

        return (authenticated, address);
    }
}
