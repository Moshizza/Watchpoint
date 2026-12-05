using System.IO.Pipes;
using System.Net.Sockets;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Watchpoint.IntegrationHost;
using Watchpoint.Integrations.HostProtocol;

var (options, error) = HostOptions.Parse(args, Environment.GetEnvironmentVariable);
if (options is null)
{
    await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
    return HostExitCodes.BadArguments;
}

// The token is read once; children (none) and dumps should not see it.
Environment.SetEnvironmentVariable(HostOptions.TokenVariable, null);

using var loggers = LoggerFactory.Create(b => b.AddProvider(new StderrLoggerProvider(TimeProvider.System)).SetMinimumLevel(LogLevel.Information));
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

using var channel = HostLinkChannel.Create(options.Endpoint);
var client = new HostLink.HostLinkClient(channel);
await using var session = new HostSession(options, TimeProvider.System, loggers);
using var call = client.Session(cancellationToken: stop.Token);
return await session.RunAsync(call.ResponseStream, call.RequestStream, stop.Token).ConfigureAwait(false);

/// <summary>The channel to the node's local host link endpoint.</summary>
internal static class HostLinkChannel
{
    public static GrpcChannel Create(string endpoint)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = OperatingSystem.IsWindows()
                ? async (_, ct) =>
                {
                    var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(ct).ConfigureAwait(false);
                    return pipe;
                }
                : async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            KeepAlivePingDelay = TimeSpan.FromSeconds(10),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, MaxReceiveMessageSize = 64 * 1024 * 1024 });
    }
}
