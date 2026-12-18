extern alias scripthost;

using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Scripting.Internal.Host;
using H = scripthost::Watchpoint.Scripting.HostProtocol;
using SH = scripthost::Watchpoint.ScriptHost;
using N = Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>
/// Launches the real script host (link client, isolate pool, V8) in-process, connected to the manager by in-memory streams.
/// The two sides compile the protocol into their own types, so messages cross as bytes, as on the wire.
/// </summary>
internal sealed class InProcessHost : IHostProcessLauncher
{
    private readonly List<Process> _processes = [];

    public ScriptHostManager? Manager { get; set; }

    /// <summary>Gets or sets a replacement for the token the host presents (refusal tests).</summary>
    public string? TokenOverride { get; set; }

    /// <summary>Gets or sets whether launched "processes" do nothing (the test opens the session itself).</summary>
    public bool Passive { get; set; }

    /// <summary>Gets the token given to the last launch.</summary>
    public string? LastToken { get; private set; }

    public int Launches
    {
        get
        {
            lock (_processes)
            {
                return _processes.Count;
            }
        }
    }

    public Process Current
    {
        get
        {
            lock (_processes)
            {
                return _processes[^1];
            }
        }
    }

    public ISupervisedHostProcess Launch(HostProcessStart start)
    {
        var manager = Manager ?? throw new InvalidOperationException("Manager not set.");
        LastToken = start.Environment[ScriptHostManager.TokenVariable];
        var token = TokenOverride ?? LastToken;
        if (Passive)
        {
            var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var passive = new Process(never.Task, Task.CompletedTask, () => never.TrySetResult(-1));
            lock (_processes)
            {
                _processes.Add(passive);
            }

            return passive;
        }

        var hostToNode = Channel.CreateUnbounded<byte[]>();
        var nodeToHost = Channel.CreateUnbounded<byte[]>();
        var stop = new CancellationTokenSource();
        var close = () =>
        {
            hostToNode.Writer.TryComplete();
            nodeToHost.Writer.TryComplete();
        };
        var node = Task.Run(async () =>
        {
            try
            {
                await manager.AcceptAsync(new WireReader<N.HostMessage>(hostToNode, N.HostMessage.Parser), new WireWriter<N.NodeMessage>(nodeToHost), stop.Token);
            }
            finally
            {
                // The node ended the session (or refused it): the host sees its link end.
                close();
            }
        });
        var exited = Task.Run(async () =>
        {
            var client = new SH.HostLinkClient(new SH.HostOptions { Endpoint = "memory", SessionToken = token }, TimeProvider.System, NullLogger.Instance);
            try
            {
                return await client.RunAsync(
                    _ => new SH.LinkCall(new WireReader<H.NodeMessage>(nodeToHost, H.NodeMessage.Parser), new WireWriter<H.HostMessage>(hostToNode), new Closer(close)),
                    stop.Token);
            }
            finally
            {
                close();
                client.Dispose();
            }
        });
        var process = new Process(exited, node, () =>
        {
            stop.Cancel();
            close();
        });
        lock (_processes)
        {
            _processes.Add(process);
        }

        return process;
    }

    /// <summary>A host "process": its exit is the end of the link client.</summary>
    internal sealed class Process(Task<int> exited, Task node, Action kill) : ISupervisedHostProcess
    {
        public Task<int> Exited { get; } = exited;

        public Task Node { get; } = node;

        public IReadOnlyList<string> StderrTail => [];

        public string? ExitReason => null;

        public void Kill() => kill();

        public void Dispose()
        {
            // Nothing beyond Kill.
        }
    }

    private sealed class Closer(Action close) : IDisposable
    {
        public void Dispose() => close();
    }
}

/// <summary>The reading end of an in-memory stream: parses messages written as bytes by the other side.</summary>
internal sealed class WireReader<T>(Channel<byte[]> channel, MessageParser<T> parser) : IAsyncStreamReader<T>
    where T : IMessage<T>
{
    public T Current { get; private set; } = default!;

    public async Task<bool> MoveNext(CancellationToken cancellationToken)
    {
        if (!await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) || !channel.Reader.TryRead(out var bytes))
        {
            return false;
        }

        Current = parser.ParseFrom(bytes);
        return true;
    }
}

/// <summary>The writing end of an in-memory stream.</summary>
internal sealed class WireWriter<T>(Channel<byte[]> channel) : IClientStreamWriter<T>, IServerStreamWriter<T>
    where T : IMessage<T>
{
    public WriteOptions? WriteOptions { get; set; }

    public Task WriteAsync(T message)
    {
        if (!channel.Writer.TryWrite(message.ToByteArray()))
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The link is closed."));
        }

        return Task.CompletedTask;
    }

    public Task WriteAsync(T message, CancellationToken cancellationToken) => WriteAsync(message);

    public Task CompleteAsync()
    {
        channel.Writer.TryComplete();
        return Task.CompletedTask;
    }
}
