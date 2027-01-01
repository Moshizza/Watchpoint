using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Values;
using Xunit;
using DeviceKey = Watchpoint.Integration.Abstractions.Model.DeviceKey;

namespace Watchpoint.Integrations.Hosting.Tests;

public sealed partial class RemoteLinkTests
{
    private const string Cursor = "cursor";
    private static readonly DeviceKey _door = new("srv", "door-1");

    [Fact]
    public async Task IHO_U_071_Events_buffered_while_the_node_is_dead_are_not_read_again_from_the_source_on_the_next_node()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);
        site.Store.Values[Cursor].ShouldBe([1]);

        await site.KillAsync();
        var reading = first.Probe.ReadAllAsync(2, 3);
        await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, Ct));
        site.Store.Values[Cursor].ShouldBe([1], "no node to store it");

        await using var second = await site.StartAsync();
        await site.HasAsync(3);
        reading.IsCompletedSuccessfully.ShouldBeTrue("the connector went on without a node");
        second.Probe.ReadFrom.ShouldBe(3);
        await WaitUntilAsync(() => site.Store.Values[Cursor] is [3]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IHO_U_072_A_cursor_the_dying_node_did_not_confirm_is_stored_by_the_next(bool stored)
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);

        site.Store.Hold(stored);
        var reading = first.Probe.ReadAsync(2);
        await site.Store.Held.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await site.KillAsync();
        await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, Ct));

        await using var second = await site.StartAsync();
        await site.HasAsync(2);
        await reading;
        second.Probe.ReadFrom.ShouldBe(2);
        await WaitUntilAsync(() => site.Store.Values[Cursor] is [2]);
    }

    [Fact]
    public async Task IHO_U_073_A_cursor_that_moved_elsewhere_meanwhile_is_kept()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);
        await site.KillAsync();
        await first.Probe.ReadAsync(2).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The connection ran on its backup host.
        await site.Store.SetAsync(Cursor, new byte[] { 9 }, Ct);

        await using var second = await site.StartAsync();
        second.Probe.ReadFrom.ShouldBe(9);
        site.Store.Values[Cursor].ShouldBe([9]);
    }

    [Fact]
    public async Task IHO_U_074_A_cursor_does_not_pass_events_the_full_buffer_dropped()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);
        await site.KillAsync();
        site.Buffer.Limits = new BufferLimits(1, TimeSpan.FromDays(7));
        await first.Probe.ReadAsync(2).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        site.Buffer.Dropped.ShouldBe(1);
        site.Buffer.Limits = BufferLimits.Default;
        await first.Probe.ReadAsync(3).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await using var second = await site.StartAsync();
        second.Probe.ReadFrom.ShouldBe(1, "event 2 is only in the source");
        await second.CaughtUp;
        site.Got().Distinct().Order().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task IHO_U_076_The_node_gets_the_cursor_only_after_the_events_before_it()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);
        await site.KillAsync();
        await first.Probe.ReadAllAsync(2, 3).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var confirms = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Confirms = confirms.Task;
        var starting = site.StartAsync();
        await WaitUntilAsync(() => site.Got().Contains(3) && site.Probe.ReadFrom >= 0);
        site.Probe.ReadFrom.ShouldBe(3, "this host still has the events up to there");

        // Were this host lost now, or the connection moved to another one, that one would read events 2 and 3 again: twice, not never.
        site.Store.Values[Cursor].ShouldBe([1]);

        confirms.SetResult();
        await using var second = await starting;
        await WaitUntilAsync(() => site.Store.Values[Cursor] is [3]);
        await second.Probe.ReadAsync(4);
        await site.HasAsync(4);
        site.Store.Values[Cursor].ShouldBe([4]);
    }

    [Fact]
    public async Task IHO_U_075_A_session_that_resumes_stores_what_was_written_meanwhile_and_the_connector_goes_on()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);

        await site.KillAsync();
        await first.Probe.ReadAsync(2).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (await first.Probe.Context!.Store.GetAsync(Cursor, Ct)).ShouldBe([2], "its own writes are read");
        site.Up = true;

        await WaitUntilAsync(() => site.Store.Values[Cursor] is [2]);
        await first.Probe.ReadAsync(3);
        site.Store.Values[Cursor].ShouldBe([3]);
        await site.HasAsync(3);
        first.Probe.StartCount.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_078_An_instance_that_is_replaced_writes_nothing_any_more()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);
        await site.KillAsync();
        await first.Probe.ReadAsync(2).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await using var second = await site.StartAsync();
        await second.Probe.ReadAsync(3);

        await Should.ThrowAsync<OperationCanceledException>(first.Probe.Context!.Store.SetAsync(Cursor, new byte[] { 2 }, Ct).AsTask());
        await site.KillAsync();
        await Should.ThrowAsync<OperationCanceledException>(first.Probe.Context!.Store.SetAsync(Cursor, new byte[] { 2 }, Ct).AsTask());
        await second.Probe.ReadAsync(4).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Should.ThrowAsync<OperationCanceledException>(first.Probe.Context!.Store.DeleteAsync(Cursor, Ct).AsTask());
        (await second.Probe.Context!.Store.GetAsync(Cursor, Ct)).ShouldBe([4]);
        site.Store.Values[Cursor].ShouldBe([3]);
    }

    [Fact]
    public async Task IHO_U_080_While_one_connection_stops_for_the_next_node_another_goes_on_and_loses_nothing()
    {
        await using var site = new TwoNodes(this);
        await using var first = await site.StartAsync();
        await first.Probe.ReadAsync(1);
        await using var other = await site.AddAsync();
        await other.Probe.ReadAsync(1);
        await site.KillAsync();

        // The next node starts the connections anew. The one that stops first is not done yet when an event of the other comes.
        Task? reading = null;
        long buffered = 0;
        site.Stopping = probe =>
        {
            if (reading is null)
            {
                var before = site.Buffer.Count;
                reading = (probe == first.Probe ? other : first).Probe.ReadAsync(2);
                buffered = site.Buffer.Count - before;
            }
        };
        await using var second = await site.StartAsync();

        (reading is not null).ShouldBeTrue("a connection was stopped");
        buffered.ShouldBe(1, "the event is kept, not dropped");
        await Should.NotThrowAsync(reading!, "and its cursor too, or the next instance reads it again");
    }

    /// <summary>
    /// A source that numbers its events, read as INT S4 says: report, flush, then store the cursor. A new instance reads everything after the
    /// cursor, as the catch-up of a connector does.
    /// </summary>
    private sealed class NumberedReader(TwoNodes site) : ProbeConnector
    {
        /// <summary>Gets the cursor this instance began with.</summary>
        public int ReadFrom { get; private set; } = -1;

        /// <summary>Reads what happened after the cursor, as a connector does once it is connected.</summary>
        public async Task CatchUpAsync()
        {
            for (var n = ReadFrom + 1; n <= site.Happened; n++)
            {
                await ReportAsync(n);
            }
        }

        public override async ValueTask<Kernel.Results.Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            await base.InitializeAsync(context, ct);
            ReadFrom = await context.Store.GetAsync(Cursor, ct) is [var at] ? at : 0;
            return Kernel.Results.Result.Success();
        }

        public Task ReadAsync(int n)
        {
            site.Happened = n;
            return ReportAsync(n);
        }

        public async Task ReadAllAsync(int from, int to)
        {
            site.Happened = to;
            for (var n = from; n <= to; n++)
            {
                await ReportAsync(n);
            }
        }

        private async Task ReportAsync(int n)
        {
            Context!.Sink.ReportEvent(_door, "door.forced", new Dictionary<string, WpValue> { ["n"] = WpValue.Int(n) });
            await Context.Sink.FlushAsync(CancellationToken.None);
            await Context.Store.SetAsync(Cursor, new[] { (byte)n }, CancellationToken.None);
        }
    }

    /// <summary>One remote host and the nodes it runs on one after the other: they share the database (the connection store), as nodes of a cluster do.</summary>
    private sealed class TwoNodes : IAsyncDisposable
    {
        private readonly RemoteLinkTests _tests;
        private readonly string _folder = Directory.CreateTempSubdirectory("wp-two-nodes-").FullName;
        private readonly Guid _connection = Guid.CreateVersion7();
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<NumberedReader> _probes = new();
        private readonly List<GrpcChannel> _channels = [];
        private readonly List<Link> _links = [];

        // Read while the next node starts.
        private readonly ConcurrentQueue<Integration.Testing.Fakes.TestConnectorContext> _contexts = new();

        private Task<int>? _running;
        private Grpc.Core.AsyncDuplexStreamingCall<HostToNode, NodeToHost>? _call;

        public TwoNodes(RemoteLinkTests tests)
        {
            _tests = tests;
            _certificate = tests._trust.Pair(Host);
            Buffer = new ObservationBuffer(Path.Join(_folder, "buffer.db"), BufferLimits.Default, TimeProvider.System);
            Session = new HostSession(
                new HostOptions { HostId = Host.ToString("D"), Endpoint = "https://node", SessionToken = string.Empty, Remote = true, ReconnectDelay = TimeSpan.FromMilliseconds(50) },
                TimeProvider.System, NullLoggerFactory.Instance, Buffer)
            {
                ConnectorFactory = _ =>
                {
                    var probe = new NumberedReader(this);
                    probe.OnStop = _ => Stopping?.Invoke(probe);
                    _probes.Enqueue(probe);
                    return probe;
                },
            };
        }

        public Guid Host { get; } = Guid.CreateVersion7();

        public ObservationBuffer Buffer { get; }

        public HostSession Session { get; }

        public SharedStore Store { get; } = new();

        /// <summary>Gets the newest instance of the connector.</summary>
        public NumberedReader Probe => _probes.Last();

        /// <summary>Gets or sets a value indicating whether the host reaches the node.</summary>
        public bool Up { get; set; }

        /// <summary>Gets or sets what happens while an instance is asked to stop.</summary>
        public Action<NumberedReader>? Stopping { get; set; }

        /// <summary>Gets or sets what the next node waits for before it confirms anything.</summary>
        public Task Confirms { get; set; } = Task.CompletedTask;

        /// <summary>Gets or sets the number of the last event of the source.</summary>
        public int Happened { get; set; }

        /// <summary>Starts the next node, and the connection on it.</summary>
        public async Task<Running> StartAsync()
        {
            var link = await _tests.LinkAsync();
            _links.Add(link);
            _channels.Add(Channel(link, _certificate));
            Up = true;
            _running ??= Session.RunAsync(token =>
            {
                if (!Up)
                {
                    throw new IOException("No node.");
                }

                var call = new HostLink.HostLinkClient(_channels[^1]).Session(cancellationToken: token);
                _call = call;
                return new HostLinkCall(call.ResponseStream, call.RequestStream, call);
            }, _stop.Token);
            await WaitUntilAsync(() => link.Hosts.Find(Host)?.State == HostState.Ready);
            return await RunAsync(link, _connection);
        }

        /// <summary>One more connection on the node that runs.</summary>
        public Task<Running> AddAsync() => RunAsync(_links[^1], Guid.CreateVersion7());

        private async Task<Running> RunAsync(Link link, Guid connection)
        {
            var proxy = (RemoteConnector)link.Hosts.CreateConnector(Host, Spec("/nonexistent", string.Empty) with { ConnectionId = connection });
            var node = HostHarness.Context();
            node.Connection = node.Connection with { Id = connection };
            _contexts.Enqueue(node);
            var context = new CountingContext(node) { StoreOverride = Store };
            context.CountingSink.Confirms = Confirms;
            (await proxy.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();
            await proxy.StartAsync(Ct);
            return new Running(proxy, Probe, Probe.CatchUpAsync());
        }

        /// <summary>The node is gone without a word.</summary>
        public async Task KillAsync()
        {
            Up = false;
            _call!.Dispose();
            await WaitUntilAsync(() => !Session.IsLinkUp);
        }

        /// <summary>Every event up to this one came to a node, once.</summary>
        public async Task HasAsync(int last)
        {
            await WaitUntilAsync(() => Buffer.Count == 0 && Got().Distinct().Count() == last);
            Got().ShouldBe(Enumerable.Range(1, last), ignoreOrder: true);
        }

        /// <summary>The events that came to a node.</summary>
        public IEnumerable<int> Got() => _contexts.SelectMany(c => c.Sink.Events).Select(e => (int)e.Payload!["n"].AsInt());

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_running is not null)
            {
                await _running;
            }

            await Session.DisposeAsync();
            _channels.ForEach(c => c.Dispose());
            foreach (var link in _links)
            {
                await link.DisposeAsync();
            }

            foreach (var context in _contexts)
            {
                context.Dispose();
            }

            Buffer.Dispose();
            _certificate.Dispose();
            _stop.Dispose();
            Directory.Delete(_folder, recursive: true);
        }
    }

    private sealed record Running(RemoteConnector Proxy, NumberedReader Probe, Task CaughtUp) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Proxy.DisposeAsync();
    }

    /// <summary>The connection store of the nodes, which can hold back its answer.</summary>
    private sealed class SharedStore : IConnectionStore, IConditionalStore
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool? _hold;

        public ConcurrentDictionary<string, byte[]> Values { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets a task that ends when a write is held back.</summary>
        public Task Held => _held.Task;

        /// <summary>The next write gets no answer.</summary>
        public void Hold(bool stored) => _hold = stored;

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct) => ValueTask.FromResult(Values.GetValueOrDefault(key));

        public async ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
        {
            var hold = _hold;
            _hold = null;
            if (hold is not false)
            {
                Values[key] = value.ToArray();
            }

            if (hold is not null)
            {
                _held.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            }
        }

        public ValueTask<bool> ReplaceAsync(string key, ReadOnlyMemory<byte>? value, IReadOnlyCollection<byte[]> known, CancellationToken ct)
        {
            var hash = StoreWrite.Hash(Values.GetValueOrDefault(key));
            if (!known.Any(k => k.AsSpan().SequenceEqual(hash)))
            {
                return ValueTask.FromResult(false);
            }

            Values[key] = value!.Value.ToArray();
            return ValueTask.FromResult(true);
        }

        public ValueTask DeleteAsync(string key, CancellationToken ct)
        {
            Values.TryRemove(key, out _);
            return ValueTask.CompletedTask;
        }
    }
}
