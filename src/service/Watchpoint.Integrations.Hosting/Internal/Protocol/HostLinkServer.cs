using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Internal.Isolated;

namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>
/// Serves the host link on a local endpoint only isolated hosts use (IHO §5.1, §14): a Unix domain socket readable by the
/// service account only (Linux, macOS) or a pipe of the current user (Windows). Stopping it shuts the hosts down first.
/// </summary>
internal sealed class HostLinkServer(IsolatedHostManager hosts, HostLinkEndpoint endpoint, ILoggerFactory loggers) : IHostedService, IAsyncDisposable
{
    private WebApplication? _app;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggers);
        builder.Services.AddSingleton(hosts);
        builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = 64 * 1024 * 1024);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (OperatingSystem.IsWindows())
            {
                kestrel.ListenNamedPipe(endpoint.Address, o => o.Protocols = HttpProtocols.Http2);
            }
            else
            {
                if (File.Exists(endpoint.Address))
                {
                    File.Delete(endpoint.Address);
                }

                kestrel.ListenUnixSocket(endpoint.Address, o => o.Protocols = HttpProtocols.Http2);
            }
        });
        var app = _app = builder.Build();
        app.MapGrpcService<HostLinkService>();
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(endpoint.Address, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        HostingLog.Listening(loggers.CreateLogger("Watchpoint.Integrations.Hosting"), endpoint.Address);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await hosts.ShutdownAsync(cancellationToken).ConfigureAwait(false);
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

        if (!OperatingSystem.IsWindows() && File.Exists(endpoint.Address))
        {
            File.Delete(endpoint.Address);
        }
    }
}
