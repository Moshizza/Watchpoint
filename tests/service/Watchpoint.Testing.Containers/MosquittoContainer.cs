using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// A plain (no TLS, anonymous) Mosquitto broker (<see cref="ContainerImages.Mosquitto"/>), for tests that only need an
/// MQTT broker to connect to — not shared: each test starts and disposes its own.
/// </summary>
public sealed class MosquittoContainer : IAsyncDisposable
{
    private readonly IContainer _container;

    private MosquittoContainer(IContainer container, int port)
    {
        _container = container;
        Port = port;
    }

    /// <summary>The broker's host (loopback).</summary>
    public const string Host = "127.0.0.1";

    /// <summary>Gets the mapped host port of the broker's plain listener (1883 in the container).</summary>
    public int Port { get; }

    /// <summary>Starts the broker. Skips or fails the test when Docker is missing.</summary>
    public static async Task<MosquittoContainer> StartAsync(CancellationToken ct)
    {
        DockerAvailability.Ensure(new ContainerFixtureOptions());
        var container = new ContainerBuilder(ContainerImages.Mosquitto)
            .WithPortBinding(1883, true)
            .WithCommand("sh", "-c", "printf 'listener 1883 0.0.0.0\\nallow_anonymous true\\n' > /mosquitto/config/mosquitto.conf && exec /usr/sbin/mosquitto -c /mosquitto/config/mosquitto.conf")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1883))
            .Build();
        await container.StartAsync(ct).ConfigureAwait(false);
        return new MosquittoContainer(container, container.GetMappedPublicPort(1883));
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
