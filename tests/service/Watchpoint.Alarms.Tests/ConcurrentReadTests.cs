using System.Collections.Concurrent;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>
/// Classes whose tests keep several threads busy: they never run next to other tests, which would starve the timed ones (ALM-U-110).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BusyThreads
{
    public const string Name = "busy-threads";
}

/// <summary>Readers on other threads while the partition worker changes the alarms (spec ALM §7.2, §8, ALM-U-139, ALM-U-140).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
[Collection(BusyThreads.Name)]
public sealed class ConcurrentReadTests : AlarmRig
{
    private const int Partition = 7;
    private const int Open = 100;
    private const int Rounds = 150;
    private const int Burst = 100;

    [Fact]
    public async Task ALM_U_139_Readers_get_a_consistent_result_during_raises_changes_and_closes()
    {
        var rule = Load();
        RaiseMany(rule, [.. Enumerable.Range(0, Open).Select(_ => DeviceId.New())]);
        var open = _query.GetActive(AlarmFilter.All, new Scope()).Select(a => a.Id).ToList();
        open.Count.ShouldBe(Open);

        // Every reader checks that the alarms which stay open are always there, once, whatever the worker does to the others.
        var errors = new ConcurrentQueue<Exception>();
        var reads = new int[3];
        using var done = new CancellationTokenSource();
        Task[] readers =
        [
            Reader(0, () =>
            {
                var ids = _query.GetActive(AlarmFilter.All, new Scope()).Select(a => a.Id).ToList();
                ids.Distinct().Count().ShouldBe(ids.Count);
                open.Except(ids).ShouldBeEmpty();
            }),
            Reader(1, () =>
            {
                var counters = _query.GetCounters(AlarmFilter.All, new Scope());
                counters.Active.ShouldBeInRange(Open, Open + Burst);
                counters.ByBand.Values.Sum().ShouldBe(counters.Active);
            }),
            Reader(2, () =>
            {
                foreach (var id in open)
                {
                    _runtime.Find(id).ShouldNotBeNull();
                    _query.Get(id).IsSuccess.ShouldBeTrue();
                }
            }),
        ];

        await Task.Run(() =>
        {
            // Until every reader has read during the changes (or failed), at least the given number of rounds.
            for (var round = 0; errors.IsEmpty && (round < Rounds || Enumerable.Range(0, reads.Length).Any(i => Volatile.Read(ref reads[i]) < 20)); round++)
            {
                var devices = Enumerable.Range(0, Burst).Select(_ => DeviceId.New()).ToList();
                RaiseMany(rule, devices);
                var lifecycle = _runtime.Partition(Partition);
                foreach (var alarm in lifecycle.All.Where(a => a.IsOpen && a.Source.Device is { } d && devices.Contains(d)).ToList())
                {
                    lifecycle.Acknowledge(alarm.Id, _op, _t0).IsSuccess.ShouldBeTrue();
                    lifecycle.Resolve(rule.Id, alarm.Source, _t0);
                    lifecycle.Close(alarm.Id, _op, "done", _t0);
                }

                lifecycle.PurgeClosed(_t0.AddSeconds(1));
            }
        }, TestContext.Current.CancellationToken);
        await done.CancelAsync();
        await Task.WhenAll(readers);

        errors.ShouldBeEmpty();
        _query.GetActive(AlarmFilter.All, new Scope()).Select(a => a.Id).ShouldBe(open, ignoreOrder: true);

        Task Reader(int index, Action read) => Task.Factory.StartNew(() =>
        {
            while (!done.IsCancellationRequested)
            {
                try
                {
                    read();
                    Interlocked.Increment(ref reads[index]);
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                    return;
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public void ALM_U_140_A_read_that_started_sees_the_partition_as_it_was()
    {
        var rule = Load();
        RaiseMany(rule, [Ids.D1, Ids.D2]);
        var lifecycle = _runtime.Partition(Partition);
        var before = lifecycle.All.ToList();

        using var reader = lifecycle.All.GetEnumerator();
        reader.MoveNext().ShouldBeTrue();
        var seen = new List<Alarm> { reader.Current };
        RaiseMany(rule, [Ids.D3]);
        lifecycle.Acknowledge(before[1].Id, _op, _t0).IsSuccess.ShouldBeTrue();
        while (reader.MoveNext())
        {
            seen.Add(reader.Current);
        }

        seen.ShouldBe(before);
        lifecycle.All.Count().ShouldBe(3);
        lifecycle.Find(before[1].Id)!.State.ShouldBe(AlarmState.Acknowledged);
    }

    private void RaiseMany(AlarmRule rule, IReadOnlyList<DeviceId> devices) =>
        _runtime.Handle(new FakeEmitter(Partition, _t0, []), [.. devices.Select(d => new AlarmRequest.Raise(rule.Id, d, _t0, false, 400, "event"))]);
}
