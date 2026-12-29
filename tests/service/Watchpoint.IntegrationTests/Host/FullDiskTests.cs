using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Host.Nats;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>The bundled server on a disk that is really full (spec HST §7.5, #868).</summary>
[Trait("layer", "I")]
[Trait("spec", "HST")]
[Collection(SerialTiming.Name)]
public sealed class FullDiskTests
{
    private const int DiskMb = 200;
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HST_I_014_After_a_full_disk_the_event_log_writes_again_by_itself()
    {
        var data = HostProcess.NewDataDirectory("i014");
        try
        {
            using var disk = SmallDisk.Create(Path.Combine(data, "nats"), DiskMb);
            await using var node = await FullDiskNode.StartAsync(data, new NodeSettings { Node = { Id = Guid.CreateVersion7() }, Nats = { Port = TestPorts.Free() } }, Ct);
            await node.Js.CreateStreamAsync(new StreamConfig("LOG", ["log.>"]) { MaxBytes = 1L << 30 }, Ct);
            var margin = new FileInfo(Path.Combine(data, "nats", EventLogDisk.MarginFile));
            margin.Length.ShouldBe(DiskMb / 20 * 1024L * 1024);

            // Full: the margin is given back, and the log writes again although nobody made room.
            var before = await node.FillAsync(Ct);
            (await node.TryAsync("log.small", 10, Ct)).ShouldBeFalse("a server that is not restarted stays silent");
            await node.LookAsync(Ct);
            margin.Refresh();
            margin.Exists.ShouldBeFalse();
            await node.WaitWritesAsync(_limit, Ct);
            (await node.LastAsync(Ct)).ShouldBe(before + 1, "nothing is gone, and the next record follows");

            // Full again, without a margin: it waits for room and does not restart the server in vain.
            before = await node.FillAsync(Ct);
            await node.LookAsync(Ct);
            await node.LookAsync(Ct);
            node.Logs.WithEventId(1180).ShouldHaveSingleItem();
            node.Guard.Problem!.Full.ShouldBeTrue();

            // Room again.
            disk.Resize(DiskMb * 3);
            node.Time.Advance(TimeSpan.FromMinutes(2));
            await node.LookAsync(Ct);
            await node.WaitWritesAsync(_limit, Ct);
            (await node.LastAsync(Ct)).ShouldBe(before + 1);
            await node.LookAsync(Ct);
            node.Guard.Problem.ShouldBeNull();
            margin.Refresh();
            margin.Exists.ShouldBeTrue("there is room for it");
            node.Logs.WithEventId(1180).Count().ShouldBe(2);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task HST_I_015_Three_nodes_whose_disks_are_full_write_again_one_server_after_the_other()
    {
        var root = HostProcess.NewDataDirectory("i015");
        var disks = new List<SmallDisk>();
        var nodes = new List<FullDiskNode>();
        try
        {
            int[] ports = [.. Enumerable.Range(0, 3).Select(_ => TestPorts.Free())];
            var site = Guid.CreateVersion7();
            var starts = new List<Task<FullDiskNode>>();
            for (var i = 0; i < 3; i++)
            {
                var data = Path.Combine(root, "n" + i);
                disks.Add(SmallDisk.Create(Path.Combine(data, "nats"), DiskMb));
                starts.Add(FullDiskNode.StartAsync(data, new NodeSettings
                {
                    Node = { Id = Guid.CreateVersion7() },
                    Site = { Id = site },
                    Nats = { Port = TestPorts.Free(), ClusterPort = ports[i], ServerName = "n" + i, Routes = [.. ports.Where(p => p != ports[i]).Select(p => $"nats-route://127.0.0.1:{p}")] },
                }, Ct));
            }

            nodes.AddRange(await Task.WhenAll(starts).WaitAsync(_limit, Ct));
            await Eventually.UntilAsync(async () =>
            {
                try
                {
                    await nodes[0].Js.CreateStreamAsync(new StreamConfig("LOG", ["log.>"]) { MaxBytes = 1L << 30, NumReplicas = 3 }, Ct);
                    return true;
                }
                catch (Exception ex) when (ex is NatsException)
                {
                    return false;
                }
            }, timeout: _limit, because: "the cluster has a leader", ct: Ct);

            // Each copy fills its own disk: with two of three full nobody writes any more.
            await nodes[0].FillAsync(Ct);
            var acknowledged = nodes[0].Acknowledged;

            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 60 && !await nodes[0].TryAsync("log.small", 10, Ct); i++)
            {
                now += TimeSpan.FromSeconds(10);
                foreach (var node in nodes)
                {
                    node.Time.SetUtcNow(now);
                    await node.LookAsync(Ct);
                }
            }

            (await nodes[0].TryAsync("log.small", 10, Ct)).ShouldBeTrue(string.Join("; ", nodes.SelectMany(n => n.Logs.Entries).Where(e => e.EventId is >= 1175 and <= 1182).Select(e => e.RenderedMessage)));

            nodes[0].Acknowledged.ShouldBeGreaterThan(acknowledged);
            nodes.Count(n => n.Logs.WithEventId(1180).Any()).ShouldBeGreaterThanOrEqualTo(2);

            // All copies come up to date again.
            for (var i = 0; i < 3; i++)
            {
                disks[i].Resize(DiskMb * 3);
            }

            await Eventually.UntilAsync(async () =>
            {
                now += TimeSpan.FromSeconds(10);
                foreach (var node in nodes)
                {
                    node.Time.SetUtcNow(now);
                    await node.LookAsync(Ct);
                }

                var info = (await nodes[0].Js.GetStreamAsync("LOG", cancellationToken: Ct)).Info;
                return nodes.All(n => n.Guard.Problem is null) && info.Cluster?.Replicas?.Count(r => r is { Current: true, Offline: false }) == 2;
            }, timeout: _limit, because: "every server has all records", ct: Ct);

            // Every record that was acknowledged is there. A last one without an answer may be too: one copy had it, not two.
            var state = (await nodes[0].Js.GetStreamAsync("LOG", cancellationToken: Ct)).Info.State;
            (state.FirstSeq, (ulong)state.Messages).ShouldBe((1UL, state.LastSeq));
            state.LastSeq.ShouldBeGreaterThanOrEqualTo(nodes[0].Acknowledged, "nothing is gone");
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }

            disks.ForEach(d => d.Dispose());
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>The bundled server with its guard; the test looks and moves the time of the guard.</summary>
internal sealed class FullDiskNode : IAsyncDisposable
{
    private readonly ILoggerFactory _loggers;
    private readonly Supervisor _supervisor;
    private readonly NatsConnection _connection;

    private FullDiskNode(string data, NodeSettings settings, LogCollector logs)
    {
        Logs = logs;
        _loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(logs));
        var paths = new NodePaths(data, Path.Combine(data, "logs"), Path.Combine(data, "integrations"), Path.Combine(data, "bin"));
        Factory = new NatsProcessSpecFactory(settings, paths);
        _supervisor = new Supervisor(new SupervisorOptions { RunDirectory = Path.Combine(data, "run") }, _loggers);
        Guard = new EventLogDiskGuard(new EventLogDisk(Factory, settings, _supervisor, Time), Time, _loggers.CreateLogger<EventLogDiskGuard>());
        var endpoint = Factory.Endpoint();
        _connection = new NatsConnection(NatsOpts.Default with
        {
            Url = endpoint.Url,
            AuthOpts = NatsClientCheck.AuthOf(endpoint),
            IgnoreAuthErrorAbort = true, // All members are on this machine, each with a password of its own: the client tries them too.
            ReconnectWaitMin = TimeSpan.FromMilliseconds(100),
            ReconnectWaitMax = TimeSpan.FromMilliseconds(500),
        });
        Js = new NatsJSContext(_connection, new NatsJSOpts(_connection.Opts, requestTimeout: TimeSpan.FromSeconds(5)));
    }

    public LogCollector Logs { get; }

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    public NatsProcessSpecFactory Factory { get; }

    public EventLogDiskGuard Guard { get; }

    public NatsJSContext Js { get; }

    /// <summary>Gets the number of the last record the log acknowledged.</summary>
    public ulong Acknowledged { get; private set; }

    public static async Task<FullDiskNode> StartAsync(string data, NodeSettings settings, CancellationToken ct)
    {
        await NatsServerBinary.InstallAsync(Path.Combine(data, "bin"), ct);
        var node = new FullDiskNode(data, settings, new LogCollector());
        node.Guard.Prepare();
        var handle = await node._supervisor.StartAsync(node.Factory.Create(), ct);
        handle.State.ShouldBe(SupervisedProcessState.Running, handle.LastExitReason);
        await NatsClientCheck.WaitUntilUsableAsync(node.Factory.Endpoint(), TimeSpan.FromSeconds(30), TimeProvider.System, ct);
        return node;
    }

    public Task LookAsync(CancellationToken ct) => Guard.LookAsync(ct);

    public async Task<bool> TryAsync(string subject, int size, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var answer = await Js.PublishAsync(subject, new byte[size], cancellationToken: limit.Token);
            Acknowledged = answer.Error is null ? answer.Seq : Acknowledged;
            return answer.Error is null;
        }
        catch (Exception ex) when (ex is NatsException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Writes until the log takes nothing more.</summary>
    /// <returns>The number of the last record.</returns>
    public async Task<ulong> FillAsync(CancellationToken ct)
    {
        while (await TryAsync("log.fill", 900_000, ct))
        {
        }

        return await LastAsync(ct);
    }

    public async Task<ulong> LastAsync(CancellationToken ct) => (await Js.GetStreamAsync("LOG", cancellationToken: ct)).Info.State.LastSeq;

    public Task WaitWritesAsync(TimeSpan limit, CancellationToken ct) => Eventually.UntilAsync(() => TryAsync("log.small", 10, ct), timeout: limit, because: "the log writes again", ct: ct);

    public async ValueTask DisposeAsync()
    {
        Guard.Dispose();
        await _connection.DisposeAsync();
        await _supervisor.StopAllAsync(CancellationToken.None);
        await _supervisor.DisposeAsync();
        _loggers.Dispose();
    }
}
