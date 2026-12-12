using System.Globalization;
using System.Text.Json.Nodes;
using Watchpoint.Integrations.Testing;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>
/// A test package whose connector reports numbered events on demand, so a test can count exactly what crossed a link
/// (IHO-I-011…013). It watches the folder given in its <c>folder</c> setting: for each file <c>go-&lt;k&gt;</c> (k = 1, 2, …)
/// holding a count n, it reports n <c>doorPosition.forced</c> events on <c>door-1</c>, numbered on from the last
/// (event i has the source time <c>UnixEpoch + i s</c>), flushes, writes <c>done-&lt;k&gt;</c> holding the last number and
/// deletes <c>go-&lt;k&gt;</c>. Batches and numbers are kept in memory: a restarted connector waits for <c>go-1</c> again and
/// numbers from 1. Files work across processes, so a test drives
/// a connector running in a remote host program the same way.
/// </summary>
internal static class TickerPackage
{
    public const string Id = "vendor.ticker";
    public const string ServerType = "vendor.ticker.server";

    public static TestPackage Package()
    {
        var package = new TestPackage(Id);
        var source = $$"""
            using System;
            using System.Globalization;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Watchpoint.Integration.Abstractions;
            using Watchpoint.Integration.Abstractions.Context;
            using Watchpoint.Integration.Abstractions.Model;
            using Watchpoint.Kernel.Results;
            using Watchpoint.Kernel.Values;

            namespace {{package.AssemblyName}};

            [Connector("{{ServerType}}")]
            public sealed class TestConnector : IConnector
            {
                private static readonly DeviceKey Door = new("root", "door-1");
                private IConnectorContext _ctx = null!;
                private CancellationTokenSource? _cts;
                private Task? _loop;
                private long _number;

                public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
                {
                    _ctx = context;
                    return ValueTask.FromResult(Result.Success());
                }

                public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());

                public ValueTask StartAsync(CancellationToken ct)
                {
                    _cts = CancellationTokenSource.CreateLinkedTokenSource(_ctx.Stopping);
                    _loop = Task.Run(() => RunAsync(_cts.Token));
                    _ctx.Health.Report(ConnectionStatus.Connected);
                    return ValueTask.CompletedTask;
                }

                private async Task RunAsync(CancellationToken ct)
                {
                    try
                    {
                        var folder = _ctx.Settings.GetProperty("folder").GetString()!;
                        while (!_ctx.Devices.TryGet(Door, out _))
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(50), _ctx.Time, ct);
                        }

                        for (var k = 1; ; k++)
                        {
                            var go = Path.Combine(folder, "go-" + k.ToString(CultureInfo.InvariantCulture));
                            while (!File.Exists(go))
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(100), _ctx.Time, ct);
                            }

                            var count = long.Parse(File.ReadAllText(go).Trim(), CultureInfo.InvariantCulture);
                            for (long i = 0; i < count; i++)
                            {
                                _number++;
                                _ctx.Sink.ReportEvent(Door, "doorPosition.forced", null, DateTimeOffset.UnixEpoch.AddSeconds(_number));
                                if (_number % 500 == 0)
                                {
                                    await _ctx.Sink.FlushAsync(ct);
                                }
                            }

                            await _ctx.Sink.FlushAsync(ct);
                            var done = Path.Combine(folder, "done-" + k.ToString(CultureInfo.InvariantCulture));
                            File.WriteAllText(done + ".tmp", _number.ToString(CultureInfo.InvariantCulture));
                            File.Move(done + ".tmp", done, true);
                            File.Delete(go);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                public async ValueTask StopAsync(CancellationToken ct)
                {
                    _cts?.Cancel();
                    if (_loop is not null)
                    {
                        try
                        {
                            await _loop.WaitAsync(ct);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                }

                public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(new InventorySnapshot(
                    new[] { new InventoryServerItem("root", null, "generic.server", "1.0", "Ticker", new System.Collections.Generic.Dictionary<string, WpValue>()) },
                    new[] { new InventoryDeviceItem("door-1", "root", null, "ac.door", "1.0", "Door 1", new System.Collections.Generic.Dictionary<string, WpValue>(), Array.Empty<string>(), Array.Empty<InventoryLinkItem>()) },
                    true));

                public ValueTask DisposeAsync() => default;
            }
            """;
        var image = TestAssemblies.Compile(package.AssemblyName, source);
        return package.WithConnectorAssembly(image, package.ConnectorClass, new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["folder"] = new JsonObject { ["type"] = "string" } },
            ["required"] = new JsonArray("folder"),
        });
    }

    /// <summary>Asks the connector for its <paramref name="k"/>-th batch of <paramref name="count"/> events.</summary>
    public static void Go(string folder, int k, long count)
    {
        var go = Path.Combine(folder, "go-" + k.ToString(CultureInfo.InvariantCulture));
        File.WriteAllText(go + ".tmp", count.ToString(CultureInfo.InvariantCulture));
        File.Move(go + ".tmp", go, overwrite: true);
    }

    /// <summary>
    /// Whether the connector has completely finished batch <paramref name="k"/>: <c>done-&lt;k&gt;</c> written and
    /// <c>go-&lt;k&gt;</c> deleted. A host killed before that leaves <c>go-&lt;k&gt;</c> behind for the next connector.
    /// </summary>
    public static bool Finished(string folder, int k)
    {
        var name = k.ToString(CultureInfo.InvariantCulture);
        return File.Exists(Path.Combine(folder, "done-" + name)) && !File.Exists(Path.Combine(folder, "go-" + name));
    }

    /// <summary>The last event number of batch <paramref name="k"/> once the connector flushed it, else <see langword="null"/>.</summary>
    public static long? Done(string folder, int k)
    {
        var done = Path.Combine(folder, "done-" + k.ToString(CultureInfo.InvariantCulture));
        return File.Exists(done) ? long.Parse(File.ReadAllText(done).Trim(), CultureInfo.InvariantCulture) : null;
    }
}
