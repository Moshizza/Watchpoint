using System.IO.Pipes;
using System.Net.Sockets;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.HostProtocol;

using var loggers = LoggerFactory.Create(b => b.AddProvider(new StderrLoggerProvider(TimeProvider.System)).SetMinimumLevel(LogLevel.Information));
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

var command = RemoteCommand.Parse(args);
var restarted = command is { RestartedByService: true }
    && ServiceRestart.IsCertain(flag: true, OperatingSystem.IsWindows(), Environment.UserInteractive, Environment.GetEnvironmentVariable("INVOCATION_ID"));
if (command is not null)
{
    if (command.Error is not null)
    {
        await Console.Error.WriteLineAsync(command.Error).ConfigureAwait(false);
        return HostExitCodes.BadArguments;
    }

    switch (command.Verb)
    {
        case "pair":
            return await new HostPairing(ca => ServerTrust.Handler(ca, TimeProvider.System), Console.In, Console.Out, TimeProvider.System)
                .RunAsync(new PairArguments(command.Code!, command.Address!, command.CaFingerprint, command.DataDirectory), stop.Token).ConfigureAwait(false);
        case "run" when OperatingSystem.IsWindows() && !Environment.UserInteractive:
            using (var service = new WindowsHostService(command.DataDirectory, restarted, loggers))
            {
                System.ServiceProcess.ServiceBase.Run(service);
                return service.ExitCode;
            }

        case "run":
            var exit = await RemoteHostRunner.RunAsync(command.DataDirectory, restarted, loggers, TimeProvider.System, stop.Token).ConfigureAwait(false);
            if (exit == HostExitCodes.Restart)
            {
                // Whatever a stuck connector left behind goes with the process.
                Environment.Exit(exit);
            }

            return exit;
        case "install" or "uninstall" when OperatingSystem.IsMacOS():
            await Console.Error.WriteLineAsync("Service installation is supported on Linux (systemd) and Windows.").ConfigureAwait(false);
            return HostExitCodes.BadArguments;
        case "install":
            return new ServiceInstaller(ServiceInstaller.RunProcess, ServiceInstaller.WriteFile, Console.Out)
                .Install(ServiceInstaller.CurrentCommand(), command.DataDirectory, command.User, linux: !OperatingSystem.IsWindows());
        default:
            return new ServiceInstaller(ServiceInstaller.RunProcess, ServiceInstaller.WriteFile, Console.Out)
                .Uninstall(command.DataDirectory, linux: !OperatingSystem.IsWindows());
    }
}

var (options, error) = HostOptions.Parse(args, Environment.GetEnvironmentVariable);
if (options is null)
{
    await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
    return HostExitCodes.BadArguments;
}

// The token is read once; children (none) and dumps should not see it.
Environment.SetEnvironmentVariable(HostOptions.TokenVariable, null);
NodeLifeline.Watch(Console.OpenStandardInput(), stop, loggers.CreateLogger("Watchpoint.IntegrationHost"));

await using var session = new HostSession(options, TimeProvider.System, loggers);
return await session.RunAsync(ct => HostLinkChannel.Open(options.Endpoint, ct), stop.Token).ConfigureAwait(false);

/// <summary>The channel to the node's local host link endpoint.</summary>
internal static class HostLinkChannel
{
    /// <summary>Opens a link (a new channel and call) to the node.</summary>
    public static HostLinkCall Open(string endpoint, CancellationToken ct)
    {
        var channel = Create(endpoint);
        var call = new HostLink.HostLinkClient(channel).Session(cancellationToken: ct);
        return new HostLinkCall(call.ResponseStream, call.RequestStream, new LinkOwner(call, channel));
    }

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

/// <summary>Disposes a link's call, then its channel.</summary>
internal sealed class LinkOwner(IDisposable call, IDisposable channel) : IDisposable
{
    public void Dispose()
    {
        call.Dispose();
        channel.Dispose();
    }
}
