using System.Net;
using Watchpoint.Integration.Abstractions.Context;

namespace Watchpoint.Integration.Testing.Fakes;

/// <summary>
/// Fake implementation of <see cref="ISecureHttp"/>.
/// </summary>
public sealed class TestSecureHttp : ISecureHttp
{
    /// <inheritdoc />
    public HttpClient CreateClient(HttpClientOptions options)
    {
        return new HttpClient();
    }
}

/// <summary>
/// Fake implementation of <see cref="IInboundEndpoints"/>.
/// </summary>
public sealed class TestInboundEndpoints : IInboundEndpoints
{
    private readonly Dictionary<string, TestHttpRegistration> _http = new(StringComparer.Ordinal);

    /// <summary>Gets the active HTTP registrations, by path (without leading or trailing slash).</summary>
    public IReadOnlyDictionary<string, TestHttpRegistration> Http
    {
        get
        {
            lock (_http)
            {
                return new Dictionary<string, TestHttpRegistration>(_http, StringComparer.Ordinal);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<InboundRegistration> RegisterHttpAsync(string path, InboundAuth auth, Func<InboundRequest, CancellationToken, ValueTask<InboundResponse>> handler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        var key = path.Trim('/');
        var registration = new TestHttpRegistration(key, auth, handler);
        lock (_http)
        {
            if (!_http.TryAdd(key, registration))
            {
                throw new InvalidOperationException($"Inbound path '{key}' is already registered.");
            }
        }

        return ValueTask.FromResult(new InboundRegistration($"http://localhost/inbound/{key}", () =>
        {
            lock (_http)
            {
                _http.Remove(key);
            }

            return ValueTask.CompletedTask;
        }));
    }

    /// <summary>
    /// Delivers a request to the HTTP registration of its path, as the runtime does once the caller is authenticated (the
    /// registration's <see cref="InboundAuth"/> is not checked here): 404 when no handler is registered there.
    /// </summary>
    /// <param name="request">The request (its path without leading or trailing slash).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The handler's response.</returns>
    public async ValueTask<InboundResponse> DeliverHttpAsync(InboundRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        TestHttpRegistration? registration;
        lock (_http)
        {
            _http.TryGetValue(request.Path.Trim('/'), out registration);
        }

        return registration is null ? new InboundResponse(404) : await registration.Handler(request, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<InboundRegistration> RegisterTcpAsync(int port, IPAddress bindAddress, Func<Stream, CancellationToken, ValueTask> handler, CancellationToken ct)
    {
        return ValueTask.FromResult(new InboundRegistration($"{bindAddress}:{port}", () => ValueTask.CompletedTask));
    }

    private readonly List<TestUdpRegistration> _udp = [];

    /// <summary>Gets the active UDP registrations.</summary>
    public IReadOnlyList<TestUdpRegistration> Udp
    {
        get
        {
            lock (_udp)
            {
                return [.. _udp];
            }
        }
    }

    /// <summary>Gets or sets an exception <see cref="RegisterUdpAsync"/> throws (e.g. a port in use).</summary>
    public Exception? UdpFailure { get; set; }

    /// <inheritdoc />
    public ValueTask<InboundRegistration> RegisterUdpAsync(int port, IPAddress bindAddress, string? shareKey, Func<UdpDatagram, CancellationToken, ValueTask> handler, CancellationToken ct)
    {
        if (UdpFailure is { } failure)
        {
            return ValueTask.FromException<InboundRegistration>(failure);
        }

        var registration = new TestUdpRegistration(port, bindAddress, shareKey, handler);
        lock (_udp)
        {
            _udp.Add(registration);
        }

        return ValueTask.FromResult(new InboundRegistration($"{bindAddress}:{port}", () =>
        {
            lock (_udp)
            {
                _udp.Remove(registration);
            }

            return ValueTask.CompletedTask;
        }));
    }

    /// <summary>Delivers a datagram to every UDP registration, as the runtime's dispatcher does.</summary>
    /// <param name="data">The payload.</param>
    /// <param name="remote">The sender.</param>
    /// <param name="reply">The reply function the handlers get, if any.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task completing when every handler returned.</returns>
    public async ValueTask DeliverUdpAsync(ReadOnlyMemory<byte> data, IPEndPoint remote, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? reply = null,
        CancellationToken ct = default)
    {
        foreach (var registration in Udp)
        {
            await registration.Handler(new UdpDatagram(data, remote) { Reply = reply }, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>A UDP registration recorded by <see cref="TestInboundEndpoints"/>.</summary>
/// <param name="Port">The port.</param>
/// <param name="BindAddress">The bind address.</param>
/// <param name="ShareKey">The share key, if any.</param>
/// <param name="Handler">The datagram handler.</param>
public sealed record TestUdpRegistration(int Port, IPAddress BindAddress, string? ShareKey, Func<UdpDatagram, CancellationToken, ValueTask> Handler);

/// <summary>An HTTP registration recorded by <see cref="TestInboundEndpoints"/>.</summary>
/// <param name="Path">The path (without leading or trailing slash).</param>
/// <param name="Auth">How callers are to be authenticated.</param>
/// <param name="Handler">The request handler.</param>
public sealed record TestHttpRegistration(string Path, InboundAuth Auth, Func<InboundRequest, CancellationToken, ValueTask<InboundResponse>> Handler);
