using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Federation.Internal.Central;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.Testing.Time;

namespace Watchpoint.Federation.Tests;

/// <summary>A child and its central together: what happens at the one is there at the other, also after a cut (spec FED §5).</summary>
public sealed partial class FeedTests
{
    [Fact]
    public async Task FED_U_027_After_a_cut_the_central_has_every_event_once_with_its_time_and_the_alarms_that_are_open()
    {
        await ChooseAsync(_all);
        _registry.CreateDevice(ChildSamples.Device(1));
        _states.Set(_samples.State(1));
        List<(string Kind, DateTimeOffset At)> happened = [];
        void Happens(string kind)
        {
            _samples.Now = TestClock.DefaultStart + TimeSpan.FromMinutes(happened.Count);
            happened.Add((kind, _samples.Now));
            _log.Add(_samples.Event(kind));
        }

        Happens("a.1");
        var before = _samples.Open();
        _log.Add(_samples.Raised(500, before.Id.Value));
        await using (await JoinAsync())
        {
            await SoonAsync(() => Kinds().ShouldBe(["a.1"]));
            await SoonAsync(() => Open().ShouldBe([before.Id.Value]));
            await SoonAsync(() => Rows().ShouldBe((1, 1)));
        }

        // Cut. Six hundred events, an alarm that comes and goes, one that stays, and the one of before is closed.
        _samples.Data.Close(before);
        _log.Add(_samples.Raised(500, before.Id.Value, "closed"));
        var over = Guid.CreateVersion7();
        _log.Add(_samples.Raised(900, over));
        for (var i = 2; i <= 600; i++)
        {
            Happens($"a.{i}");
        }

        _log.Add(_samples.Raised(900, over, "closed"));
        var stays = _samples.Open();
        _log.Add(_samples.Raised(500, stays.Id.Value));
        List<IReadOnlyList<Guid>> seen = [];
        await using (await JoinAsync())
        {
            await SoonAsync(() =>
            {
                seen.Add(Open());
                Kinds().Count.ShouldBe(600);
            });
            await SoonAsync(() => Open().ShouldBe([stays.Id.Value]));
        }

        seen.ShouldAllBe(s => !s.Contains(over), "nobody is called for an alarm that is over");
        await using var db = _central.Database();
        db.Events.Select(e => new { e.Kind, e.At }).AsEnumerable().OrderBy(e => e.At).Select(e => (e.Kind, e.At)).ShouldBe(happened);
        db.Cursors.Single(c => c.Log == "log").Behind.ShouldBe(0);
    }

    private List<string> Kinds()
    {
        using var db = _central.Database();
        return [.. db.Events.Select(e => new { e.Kind, e.At }).AsEnumerable().OrderBy(e => e.At).Select(e => e.Kind)];
    }

    private List<Guid> Open()
    {
        using var db = _central.Database();
        return [.. db.Alarms.Where(a => a.Open && !a.Held).Select(a => a.Id)];
    }

    private (int Devices, int States) Rows()
    {
        using var db = _central.Database();
        return (db.Devices.Count(), db.States.Count());
    }

    /// <summary>A session between the two sites.</summary>
    private async Task<Joined> JoinAsync()
    {
        var ends = new CancellationTokenSource();
        var hello = new Hello { Positions = { await _central.First.Received.PositionsAsync(_link, Ct) } };
        var child = new LinkSession(_child.Links.Find(_link)!, 1, hello, ends);
        var central = new LinkSession(_central.Links.Find(_link)!, (await _central.States.BeginAsync(_link, Ct))!.Value, new Hello(), ends) { Sites = new HashSet<Guid> { _child.Id.Value } };
        return new Joined(ends, child, new ChildLink(child, Services(), NullLogger.Instance), central, new CentralLink(central, _central.First.Received, _clock, NullLogger.Instance));
    }

    private sealed class Joined : IAsyncDisposable
    {
        private readonly CancellationTokenSource _ends;
        private readonly Task _running;

        public Joined(CancellationTokenSource ends, LinkSession child, ChildLink sends, LinkSession central, CentralLink stores)
        {
            _ends = ends;
            _running = Task.WhenAll(sends.RunAsync(ends.Token), child.WriteAsync((m, _) => stores.ReceiveAsync(Envelope.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(m)), ends.Token), ends.Token),
                central.WriteAsync((m, _) => sends.ReceiveAsync(m, ends.Token), ends.Token));
        }

        public async ValueTask DisposeAsync()
        {
            await _ends.CancelAsync();
            await _running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _ends.Dispose();
        }
    }
}
