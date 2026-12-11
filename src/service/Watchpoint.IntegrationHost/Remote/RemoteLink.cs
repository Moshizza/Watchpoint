using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>
/// The address order and pauses of a remote host's reconnection (IHO §9): the addresses are tried in their order, each with the
/// 5 s connect timeout; when all fail, the host waits 1, 2, 4… up to 60 s, then starts again from the first. A link that was up
/// and dropped starts again from the first address after 1 s.
/// </summary>
internal sealed class AddressRotation(IReadOnlyList<string> addresses) : IReconnectSchedule
{
    /// <summary>The first pause.</summary>
    public static readonly TimeSpan MinDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest pause.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private int _index;
    private int _rounds;

    /// <summary>Gets the address the next link is opened to.</summary>
    public string Current
    {
        get
        {
            lock (_lock)
            {
                return addresses[_index];
            }
        }
    }

    /// <inheritdoc/>
    public TimeSpan Next(LinkEnd end)
    {
        lock (_lock)
        {
            if (end == LinkEnd.Lost)
            {
                (_index, _rounds) = (0, 0);
                return MinDelay;
            }

            if (++_index < addresses.Count)
            {
                return TimeSpan.Zero;
            }

            _index = 0;
            var delay = TimeSpan.FromSeconds(Math.Min(MaxDelay.TotalSeconds, MinDelay.TotalSeconds * Math.Pow(2, Math.Min(_rounds, 16))));
            _rounds++;
            return delay;
        }
    }

    /// <inheritdoc/>
    public void Welcomed()
    {
        lock (_lock)
        {
            _rounds = 0;
        }
    }
}

/// <summary>
/// A remote host's links to the node (IHO §8, §9): HTTP/2 over TLS with the host's certificate, the node's certificate checked by
/// <see cref="ServerTrust"/>; one channel per link, to the address <see cref="AddressRotation"/> gives. Packages are fetched over
/// the current link's channel. The identity is replaced after a renewal and used from the next link on.
/// </summary>
internal sealed class RemoteLink : IDisposable
{
    private readonly X509Certificate2 _ca;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private X509Certificate2 _identity;
    private GrpcChannel? _channel;

    public RemoteLink(RemoteHostConfig config, X509Certificate2 identity, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(config);
        _ca = X509Certificate2.CreateFromPem(config.CaCertificate);
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _time = time;
        Addresses = new AddressRotation(config.Addresses);
    }

    /// <summary>Gets the address order and pauses.</summary>
    public AddressRotation Addresses { get; }

    /// <summary>Gets the pinned site CA.</summary>
    public X509Certificate2 Ca => _ca;

    /// <summary>Gets the host's current certificate (with its key).</summary>
    public X509Certificate2 Identity
    {
        get
        {
            lock (_lock)
            {
                return _identity;
            }
        }
    }

    /// <summary>Uses a renewed certificate from the next link on.</summary>
    public void SetIdentity(X509Certificate2 identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        lock (_lock)
        {
            _identity = identity;
        }
    }

    /// <summary>Opens a link to the current address.</summary>
    public HostLinkCall Open(CancellationToken ct)
    {
        var channel = GrpcChannel.ForAddress(Addresses.Current, new GrpcChannelOptions
        {
            HttpHandler = ServerTrust.Handler(_ca, _time, Identity),
            MaxReceiveMessageSize = 64 * 1024 * 1024,
            DisposeHttpClient = true,
        });
        lock (_lock)
        {
            _channel = channel;
        }

        var call = new HostLink.HostLinkClient(channel).Session(cancellationToken: ct);
        return new HostLinkCall(call.ResponseStream, call.RequestStream, new LinkOwner(call, new ChannelRelease(this, channel)));
    }

    /// <summary>Streams a package from the node over the current link (IHO §9).</summary>
    public IAsyncEnumerable<PackageChunk> FetchPackage(FetchPackageRequest request, CancellationToken ct)
    {
        GrpcChannel channel;
        lock (_lock)
        {
            channel = _channel ?? throw new IOException("The node is not reachable.");
        }

        var call = new HostLink.HostLinkClient(channel).FetchPackage(request, cancellationToken: ct);
        return Read(call, ct);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _channel?.Dispose();
            _channel = null;
        }

        _ca.Dispose();
    }

    private static async IAsyncEnumerable<PackageChunk> Read(AsyncServerStreamingCall<PackageChunk> call, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using (call)
        {
            while (await call.ResponseStream.MoveNext(ct).ConfigureAwait(false))
            {
                yield return call.ResponseStream.Current;
            }
        }
    }

    /// <summary>Disposes a link's channel and forgets it as the current one.</summary>
    private sealed class ChannelRelease(RemoteLink owner, GrpcChannel channel) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock)
            {
                if (ReferenceEquals(owner._channel, channel))
                {
                    owner._channel = null;
                }
            }

            channel.Dispose();
        }
    }
}
