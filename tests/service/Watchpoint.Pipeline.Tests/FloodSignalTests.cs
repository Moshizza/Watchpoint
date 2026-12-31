using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>When a flood of one connection begins and ends (spec PIP §8), with the default numbers and a clock of the test.</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class FloodSignalTests
{
    private static readonly TimeSpan _flush = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task PIP_U_140_A_flood_with_gaps_is_one_flood()
    {
        using var source = new Source();

        // 20 doors at twice the quota: the bucket is empty after the first batch; then every 50 ms 200 updates, of which 100
        // pass and 20 wait for 10 ms. The buffer is empty before each batch. When the clock had to go on for longer, the batch
        // is larger: at a fixed size the tokens of that time would let a later one pass whole.
        source.Send(source.Options.ConnectionBurst + 200);
        var began = source.Clock.GetTimestamp();
        await source.DrainAsync();
        while (source.Clock.GetElapsedTime(began) <= source.Options.FloodingAfter)
        {
            source.Signals.ShouldBeEmpty();
            source.Send(source.TwiceTheQuota()).ShouldBeGreaterThan(0, "the batch was not over the quota");
            await source.DrainAsync();
        }

        source.Send(source.TwiceTheQuota());
        await source.DrainAsync();
        source.Signals.ShouldBe([true]);
        source.Logs.WithEventId(1630).ShouldHaveSingleItem();
        source.Logs.WithEventId(1631).ShouldHaveSingleItem();
        source.Logs.WithEventId(1632).ShouldBeEmpty();

        // While nothing waits, the connection is not held back.
        source.Quota.WaitWhileFloodedAsync(TestContext.Current.CancellationToken).IsCompleted.ShouldBeTrue();
        source.Send(1).ShouldBe(0);

        // The end comes once, two seconds after the last observation that had to wait.
        source.Clock.Advance(TimeSpan.FromSeconds(1.9));
        source.Signals.ShouldBe([true]);
        await source.AdvanceUntilAsync(() => source.Signals.Count == 2, "the flood did not end");
        source.Signals.ShouldBe([true, false]);
        source.Logs.WithEventId(1630).ShouldHaveSingleItem();
        source.Logs.WithEventId(1632).ShouldHaveSingleItem().Properties["Coalesced"].ShouldBe((long)source.Coalesced);

        // Nothing runs on for a connection that sends no more, for example because it was removed or moved to another node.
        var timers = source.Clock.TimersCreated;
        source.Clock.Advance(TimeSpan.FromMinutes(1));
        source.Clock.TimersCreated.ShouldBe(timers);
    }

    [Fact]
    public async Task PIP_U_141_A_single_burst_is_no_flood()
    {
        using var source = new Source();
        for (var burst = 1; burst <= 2; burst++)
        {
            source.Send(source.Options.ConnectionBurst + 200);
            await source.DrainAsync();

            // Twelve seconds at the quota: everything passes, nothing is signalled, and the burst ends on its own.
            var began = source.Clock.GetTimestamp();
            while (source.Clock.GetElapsedTime(began) < TimeSpan.FromSeconds(12))
            {
                source.Clock.Advance(_flush);
                source.Send(50).ShouldBe(0);
            }

            await source.AdvanceUntilAsync(() => source.Logs.WithEventId(1632).Count() == burst, "the burst did not end");
            source.Logs.WithEventId(1630).Count().ShouldBe(burst);
        }

        source.Signals.ShouldBeEmpty();
        source.Logs.WithEventId(1631).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PIP_U_142_A_stop_ends_the_flood(bool whileSomethingWaits)
    {
        using var source = new Source();
        source.Send(source.Options.ConnectionBurst + 200);
        source.Clock.Advance(source.Options.FloodingAfter + _flush);
        await source.AdvanceUntilAsync(() => source.Drained, "the buffer did not drain");
        source.Send(source.Options.ConnectionBurst + 200);
        if (!whileSomethingWaits)
        {
            await source.DrainAsync();
        }

        source.Signals.ShouldBe([true]);
        source.Stop();
        await Eventually.UntilAsync(() => source.Signals.Count == 2, because: "the flood did not end", ct: TestContext.Current.CancellationToken);
        source.Signals.ShouldBe([true, false]);
        source.Logs.WithEventId(1632).ShouldHaveSingleItem();
    }

    /// <summary>One connection with 20 doors that sends position updates through its quota.</summary>
    private sealed class Source : IIngestFloodingListener, IIngestReceiver, IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly LogCollector _logs = new();
        private readonly ILoggerFactory _loggers;
        private readonly List<bool> _signals = [];
        private int _sent;
        private int _routed;
        private long _lastSent;

        public Source()
        {
            _loggers = LoggerFactory.Create(b => b.AddProvider(_logs));
            Quota = new ConnectionQuota(TestIds.Connection(1), Options, Clock, RouteAsync, [this], _loggers.CreateLogger<ConnectionQuota>(), _stop.Token);
        }

        public IngestOptions Options { get; } = new();

        public TestClock Clock { get; } = new();

        public ConnectionQuota Quota { get; }

        public LogCollector Logs => _logs;

        public int Coalesced { get; private set; }

        public IReadOnlyList<bool> Signals
        {
            get
            {
                lock (_signals)
                {
                    return [.. _signals];
                }
            }
        }

        public long? StartedTimestamp => null;

        public bool IsBroken => false;

        /// <summary>Everything is routed, and the quota has noticed it: before that the next observations wait too, however many tokens there are.</summary>
        public bool Drained => _sent - Coalesced == Volatile.Read(ref _routed) && !Quota.Draining;

        /// <summary>Twice as many updates as the quota has let through since the last batch.</summary>
        public int TwiceTheQuota() => (int)(2 * Options.ConnectionRate * Clock.GetElapsedTime(_lastSent).TotalSeconds);

        /// <summary>Sends updates of the 20 doors in turn; returns how many did not pass at once.</summary>
        public int Send(int updates)
        {
            var held = 0;
            _lastSent = Clock.GetTimestamp();
            for (var i = 0; i < updates; i++)
            {
                _sent++;
                if (Quota.TryPass(Update(i % 20), out var replaced))
                {
                    Interlocked.Increment(ref _routed);
                    continue;
                }

                held++;
                Coalesced += replaced is null ? 0 : 1;
            }

            return held;
        }

        /// <summary>The next 50 ms: what waits leaves the buffer.</summary>
        public async Task DrainAsync()
        {
            Clock.Advance(_flush);
            await AdvanceUntilAsync(() => Drained, "the buffer did not drain");
        }

        /// <summary>
        /// Waits for the task of the quota on its own thread; the clock goes on by a millisecond when it was moved before
        /// that task had set its timer.
        /// </summary>
        public async Task AdvanceUntilAsync(Func<bool> condition, string because)
        {
            var started = Stopwatch.GetTimestamp();
            while (!condition())
            {
                Stopwatch.GetElapsedTime(started).ShouldBeLessThan(TestTimeouts.Default, because);
                var step = Stopwatch.GetTimestamp();
                while (!condition() && Stopwatch.GetElapsedTime(step) < TimeSpan.FromMilliseconds(5))
                {
                    await Task.Yield();
                }

                if (!condition())
                {
                    Clock.Advance(TimeSpan.FromMilliseconds(1));
                }
            }
        }

        public void OnFloodingChanged(ConnectionId connection, bool flooding, int pending)
        {
            lock (_signals)
            {
                _signals.Add(flooding);
            }
        }

        public void Complete(IngestItem item, IngestOutcome outcome)
        {
        }

        public void Reject(IngestItem item, Watchpoint.Kernel.Results.Error error)
        {
        }

        public void Stop() => _stop.Cancel();

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
            _loggers.Dispose();
            _logs.Dispose();
        }

        private ValueTask RouteAsync(IngestItem item, CancellationToken ct)
        {
            Interlocked.Increment(ref _routed);
            return ValueTask.CompletedTask;
        }

        private IngestItem Update(int door) => new()
        {
            Id = Guid.Empty,
            Kind = ObservationKind.Property,
            Target = TestIds.Device(door + 1).Value,
            Property = IngestHarness.Position,
            Partition = 0,
            ReceivedTime = Clock.GetUtcNow(),
            Connection = TestIds.Connection(1),
            Call = this,
        };
    }
}
