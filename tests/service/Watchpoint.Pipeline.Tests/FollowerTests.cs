using Shouldly;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>A follower of a stream: a position of its own, nothing stored in the broker (spec PIP §5.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class FollowerTests : IDisposable
{
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(500);
    private readonly PipelineHarness _harness = new();
    private int _revision;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task PIP_U_071_Every_follower_gets_every_record_once_from_its_position_on()
    {
        await AppendAsync(5);
        await using var all = Follow(1, maxBatch: 2);
        await using var late = Follow(4);
        await using var fresh = Follow(null);

        (await NextAsync(all)).ShouldBe("-> 0");
        (await NextAsync(late)).ShouldBe("-> 3");
        (await NextAsync(fresh)).ShouldBe("-> 5");

        // The broker breaks off in the middle: nothing twice, nothing missing.
        _harness.Broker.BreakNextReadAfter = 1;
        (await NextAsync(all)).ShouldBe("1 2 -> 2");
        (await NextAsync(all)).ShouldBe("3 4 -> 4");
        (await NextAsync(all)).ShouldBe("5 -> 5");
        (await NextAsync(late)).ShouldBe("4 5 -> 5");

        await AppendAsync(1);
        foreach (var follower in new[] { all, late, fresh })
        {
            (await NextAsync(follower)).ShouldBe("6 -> 6");
        }

        _harness.Broker.Opens.ShouldBe(0, "no durable consumer");
    }

    [Fact]
    public async Task PIP_U_071_Records_of_other_kinds_move_the_position()
    {
        await AppendAsync(3);
        await using var other = Follow(1, kind: "sysevent");
        (await NextAsync(other)).ShouldBe("-> 0");
        (await NextAsync(other)).ShouldBe("-> 3");
    }

    [Fact]
    public async Task PIP_U_072_A_follower_behind_the_retention_goes_on_with_the_oldest_record_and_says_so()
    {
        await AppendAsync(5);
        _harness.Broker.Purge(_harness.Naming.StreamName(LogStream.Cfg), 3);
        await using var behind = Follow(2);
        await NextAsync(behind);
        (await NextAsync(behind)).ShouldBe("4 5 -> 5");
        _harness.Logs.WithEventId(1618).Count().ShouldBe(1);

        await using var inside = Follow(4);
        await NextAsync(inside);
        (await NextAsync(inside)).ShouldBe("4 5 -> 5");
        _harness.Logs.WithEventId(1618).Count().ShouldBe(1);

        // Below 1: the oldest there is, nothing is missing.
        await using var oldest = Follow(0);
        await NextAsync(oldest);
        (await NextAsync(oldest)).ShouldBe("4 5 -> 5");
        _harness.Logs.WithEventId(1618).Count().ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_072_A_log_that_does_not_answer_ends_the_follower_with_an_error()
    {
        await using var follower = Follow(1);
        await NextAsync(follower);
        _harness.Broker.StateUnavailable = true;
        await Should.ThrowAsync<PipelineException>(() => NextAsync(follower));
    }

    private async Task AppendAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await _harness.Writer.AppendGlobalAsync(LogStream.Cfg, _harness.GlobalEnvelope(++_revision), Ct);
        }
    }

    private IAsyncEnumerator<LogFollowerBatch> Follow(long? from, int maxBatch = 100, string? kind = null) =>
        _harness.Consumers.FollowAsync(LogStream.Cfg, kind is null ? [] : [kind], from, maxBatch, _poll, Ct).GetAsyncEnumerator(Ct);

    /// <summary>The next batch as "sequences -> position"; the fake clock runs while the follower waits.</summary>
    private async Task<string> NextAsync(IAsyncEnumerator<LogFollowerBatch> follower)
    {
        var next = follower.MoveNextAsync().AsTask();
        while (!next.IsCompleted)
        {
            _harness.Time.Advance(_poll);
            await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, Ct));
        }

        (await next).ShouldBeTrue();
        return $"{string.Join(' ', follower.Current.Records.Select(r => r.Sequence))} -> {follower.Current.Position}".TrimStart();
    }
}
