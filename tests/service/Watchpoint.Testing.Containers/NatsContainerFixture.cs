using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet.Models;
using Testcontainers.Nats;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// NATS server with JetStream shared by a test assembly (register with
/// <c>[assembly: AssemblyFixture(typeof(NatsContainerFixture))]</c>). Started lazily by <see cref="StartAsync"/>;
/// test classes isolate themselves with a <see cref="NatsScope"/>.
/// </summary>
public sealed class NatsContainerFixture : IAsyncLifetime
{
    private const string StoreFolder = "/tmp/nats";

    /// <summary>
    /// The store is in memory, not on the disk of the machine: the server makes and deletes streams one after the other, so with a slow disk
    /// every test waits for all others (60 writes a second: 13 s for the answer to a stream in memory, 0.01 s like this; a client gives up
    /// after 5 s). The size is only what the server believes it has: it takes its limit from it.
    /// </summary>
    private const string StoreSize = "size=1t";

    private readonly ContainerFixtureOptions _options;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private NatsContainer? _container;
    private string? _url;

    /// <summary>Initializes a new instance of the <see cref="NatsContainerFixture"/> class with default options.</summary>
    public NatsContainerFixture()
        : this(new ContainerFixtureOptions())
    {
    }

    private NatsContainerFixture(ContainerFixtureOptions options)
    {
        _options = options;
    }

    /// <summary>Creates a fixture with explicit options (the assembly fixture uses the defaults).</summary>
    /// <param name="options">The options.</param>
    /// <returns>The fixture; the caller disposes it.</returns>
    public static NatsContainerFixture WithOptions(ContainerFixtureOptions options) =>
        new(options ?? throw new ArgumentNullException(nameof(options)));

    /// <summary>Gets the server URL (<c>nats://host:port</c>).</summary>
    /// <exception cref="InvalidOperationException">The container is not started.</exception>
    public string Url => _url ?? throw new InvalidOperationException("Container not started: call StartAsync first.");

    /// <summary>Lets a test that fails show the log of the server and whether its port answered when the test ended (§5.5).</summary>
    /// <returns>To be disposed at the end of the test: it asks the server then.</returns>
    public IAsyncDisposable ShowServer()
    {
        var server = new Server(_container ?? throw new InvalidOperationException("Container not started: call StartAsync first."), new Uri(Url));
        NodeLogs.Add(server);
        return server;
    }

    /// <inheritdoc />
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>Starts the container once. Skips or fails the test when Docker is missing.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task completing when the server is ready.</returns>
    public async Task StartAsync(CancellationToken ct)
    {
        if (_url is not null)
        {
            return;
        }

        DockerAvailability.Ensure(_options);
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_url is not null)
            {
                return;
            }

            var container = new NatsBuilder(ContainerImages.Nats)
                .WithCommand("-js")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new HostConfig()).Tmpfs = new Dictionary<string, string>(StringComparer.Ordinal) { [StoreFolder] = StoreSize })
                .Build();
            _container = container;
            await container.StartAsync(ct).ConfigureAwait(false);
            _url = container.GetConnectionString();
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>Creates a unique subject and stream prefix for a test class.</summary>
    /// <param name="testClassName">The test class name, used in the prefix hash.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="InvalidOperationException">The container is not started.</exception>
    public NatsScope CreateScope(string testClassName)
    {
        ArgumentException.ThrowIfNullOrEmpty(testClassName);
        _ = Url;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(testClassName + "/" + Guid.NewGuid().ToString("N")));
        var token = "t" + Convert.ToHexStringLower(hash)[..8];
        return new NatsScope(token + ".wp", token.ToUpperInvariant() + "_");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

        _startGate.Dispose();
    }

    private sealed class Server(NatsContainer container, Uri url) : INodeLog, IAsyncDisposable
    {
        private string[] _lines = [];
        private string _port = "not asked";

        public string LogName => $"the NATS server {url} (its port: {_port})";

        public IReadOnlyList<string> LastLines(int count) => [.. _lines.TakeLast(count)];

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(url.Host, url.Port).ConfigureAwait(false);
                _port = "answers";
            }
            catch (SocketException ex)
            {
                _port = ex.SocketErrorCode.ToString();
            }

            try
            {
                var (output, error) = await container.GetLogsAsync().ConfigureAwait(false);

                // Testcontainers starts the server with a line for every message, those of all tests: they would fill the lines.
                _lines = [.. $"{output}{error}".Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !line.Contains(" [TRC] ", StringComparison.Ordinal))];
            }
#pragma warning disable CA1031 // The failure of the test must not be hidden by one of its explanation.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _lines = [$"The log could not be read: {ex.Message}"];
            }
        }
    }
}
