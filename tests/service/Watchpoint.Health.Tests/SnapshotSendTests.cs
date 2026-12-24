using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Xunit;

namespace Watchpoint.Health.Tests;

public sealed class SnapshotSendTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HLT_U_052_A_send_that_waits_holds_no_snapshot_back_and_the_latest_is_sent_after_it(bool fails)
    {
        // What the NATS client does for a connection lost just before the send: it returns a task that stays open.
        var waiting = new TaskCompletionSource();
        var second = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        var self = new HealthNode(Guid.CreateVersion7(), "a", []);
        using var channel = new NatsHealthSnapshotChannel(() => NatsOpts.Default, self.Id, NullLogger<NatsHealthSnapshotChannel>.Instance)
        {
            Transport = (_, data, _) =>
            {
                if (Interlocked.Increment(ref sends) == 1)
                {
                    return new ValueTask(waiting.Task);
                }

                second.TrySetResult(data);
                return ValueTask.CompletedTask;
            },
        };
        var own = new List<DateTimeOffset>();
        using var subscription = channel.Subscribe(s => own.Add(s.At));
        var times = Enumerable.Range(1, 3).Select(i => DateTimeOffset.UnixEpoch.AddSeconds(10 * i)).ToList();

        foreach (var at in times)
        {
            var published = channel.PublishAsync(new NodeHealthSnapshot(self, at, []), TestContext.Current.CancellationToken);
            published.IsCompletedSuccessfully.ShouldBeTrue();
            await published;
        }

        own.ShouldBe(times);
        sends.ShouldBe(1);

        if (fails)
        {
            waiting.SetException(new NatsException("lost"));
        }
        else
        {
            waiting.SetResult();
        }

        var latest = await second.Task.WaitAsync(TestContext.Current.CancellationToken);
        System.Text.Encoding.UTF8.GetString(latest).ShouldContain("1970-01-01T00:00:30");
        sends.ShouldBe(2);
    }
}
