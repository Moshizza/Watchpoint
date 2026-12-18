using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// Serves the script host link on a local endpoint (as IHO §5.1): a Unix domain socket readable by the service account only
/// (Linux, macOS) or a pipe of the current user (Windows). Stopping it stops the script host first.
/// </summary>
internal sealed class ScriptHostServer(ScriptHostManager manager, ILoggerFactory loggers) : IHostedService, IAsyncDisposable
{
    private WebApplication? _app;

    /// <summary>A per-process endpoint name: a socket in the temporary folder, or a pipe name.</summary>
    public static string DefaultEndpoint(string configured)
    {
        if (configured.Length > 0)
        {
            return configured;
        }

        var name = $"wp-scripthost-{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        return OperatingSystem.IsWindows() ? name : Path.Combine(Path.GetTempPath(), name + ".sock");
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var endpoint = manager.Endpoint;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggers);
        builder.Services.AddSingleton(manager);
        builder.Services.AddGrpc(o =>
        {
            o.MaxReceiveMessageSize = 64 * 1024 * 1024;
            o.MaxSendMessageSize = 64 * 1024 * 1024;
        });
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (OperatingSystem.IsWindows())
            {
                kestrel.ListenNamedPipe(endpoint, o => o.Protocols = HttpProtocols.Http2);
            }
            else
            {
                if (File.Exists(endpoint))
                {
                    File.Delete(endpoint);
                }

                kestrel.ListenUnixSocket(endpoint, o => o.Protocols = HttpProtocols.Http2);
            }
        });
        var app = _app = builder.Build();
        app.MapGrpcService<ScriptHostLinkService>();
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await manager.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_app is { } app)
        {
            await app.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is { } app)
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }

        if (!OperatingSystem.IsWindows() && File.Exists(manager.Endpoint))
        {
            File.Delete(manager.Endpoint);
        }
    }
}

/// <summary>The gRPC service of the script host link: one session per host process.</summary>
internal sealed class ScriptHostLinkService(ScriptHostManager manager) : ScriptHostLink.ScriptHostLinkBase
{
    public override Task Session(IAsyncStreamReader<HostMessage> requestStream, IServerStreamWriter<NodeMessage> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return manager.AcceptAsync(requestStream, responseStream, context.CancellationToken);
    }
}
