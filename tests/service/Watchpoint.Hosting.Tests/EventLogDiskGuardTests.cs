using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Host.Nats;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "HST")]
public sealed class EventLogDiskGuardTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private const string Full = "JetStream stream '$G > WP_LOG' write error: write /data/8.blk: no space left on device";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly LogCollector _logs = new();
    private readonly Disk _disk = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task HST_U_063_A_full_disk_the_margin_is_given_back_and_the_server_restarted_once()
    {
        var guard = Guard();
        guard.Prepare();
        _disk.Done.ShouldBe(["make"]);

        (_disk.Free, _disk.Error) = (0, Full);
        _disk.OnRestart = () => _disk.Error = null;
        await LookAsync(guard);

        _disk.Done.ShouldBe(["make", "give back", "restart"], "the room of the margin is enough for the restart");
        guard.Problem!.Full.ShouldBeTrue();
        await LookAsync(guard);
        guard.Problem.ShouldBeNull();
        guard.MarginMissing.ShouldBeTrue("nobody made room yet");
        _logs.WithEventId(1177).ShouldHaveSingleItem();
        _logs.WithEventId(1181).ShouldHaveSingleItem();

        // Room again, but not for more than the margin; then enough.
        _disk.Free = 1400 * Mb;
        await LookAsync(guard);
        _disk.HasMargin.ShouldBeFalse();
        _disk.Free = 1600 * Mb;
        await LookAsync(guard);
        _disk.HasMargin.ShouldBeTrue();
        _disk.Done.Count(d => d == "restart").ShouldBe(1);
    }

    [Fact]
    public async Task HST_U_064_A_restart_that_does_not_help_is_repeated_after_longer_and_longer_pauses()
    {
        var guard = Guard();
        (_disk.Free, _disk.Error) = (0, Full);
        await LookAsync(guard, 60);
        _disk.Done.ShouldBeEmpty("without room it would not write and might not come back");
        _logs.WithEventId(1179).ShouldHaveSingleItem("said once");

        _disk.Free = 300 * Mb;
        var restarts = new List<double>();
        var began = _time.GetUtcNow();
        _disk.OnRestart = () => restarts.Add((_time.GetUtcNow() - began).TotalMinutes);
        await LookAsync(guard, 6 * 100);

        restarts.Skip(1).Zip(restarts, (b, a) => Math.Round(b - a)).ShouldBe([1, 2, 4, 8, 16, 30, 30]);
    }

    [Theory]
    [InlineData("write /data/8.blk: input/output error")]
    [InlineData("write /data/8.blk: read-only file system")]
    public async Task HST_U_065_A_broken_disk_is_said_and_nothing_is_done(string words)
    {
        var guard = Guard();
        guard.Prepare();
        _disk.Error = "JetStream stream '$G > WP_LOG' write error: " + words;

        await LookAsync(guard, 100);

        _disk.Done.ShouldBe(["make"]);
        guard.Problem!.ShouldBe(new EventLogDiskProblem(false, _disk.Error, guard.Problem!.Since));
        _logs.WithEventId(1177).ShouldHaveSingleItem().RenderedMessage.ShouldContain(words);
    }

    [Fact]
    public async Task HST_U_070_A_member_of_a_cluster_names_only_the_consequence()
    {
        // Full: the free space says so.
        var guard = Guard();
        guard.Prepare();
        (_disk.Free, _disk.Error) = (0, "JetStream stream '$G > WP_LOG' is not current: stream write error: expected sequence does not match store");
        await LookAsync(guard);
        _disk.Done.ShouldBe(["make", "give back", "restart"]);
        guard.Problem!.Full.ShouldBeTrue();

        // Room enough: somebody made it just now, or the disk is broken. Three times, not in a circle.
        _disk.Done.Clear();
        _disk.Free = 100_000 * Mb;
        guard = Guard();
        await LookAsync(guard, 500);
        _disk.Done.ShouldBe(["restart", "restart", "restart"]);
        guard.Problem!.Full.ShouldBeFalse();
    }

    [Fact]
    public async Task HST_U_066_No_restart_when_it_is_not_the_turn_or_the_server_is_gone()
    {
        var guard = Guard();
        (_disk.Free, _disk.Error, _disk.Turn) = (900 * Mb, Full, false);
        await LookAsync(guard, 30);
        _disk.Done.ShouldBeEmpty();

        (_disk.Turn, _disk.Answers) = (true, false);
        await LookAsync(guard, 30);
        _disk.Done.ShouldBeEmpty("the supervisor starts a server that is gone");

        _disk.Answers = true;
        await LookAsync(guard);
        _disk.Done.ShouldBe(["restart"]);
    }

    [Fact]
    public async Task HST_U_067_At_a_start_on_a_full_disk_the_margin_makes_room_for_the_server()
    {
        _disk.HasMargin = true;
        _disk.Free = 10 * Mb;
        Guard().Prepare();
        _disk.Done.ShouldBe(["give back"]);

        // No room for a margin, or a disk that does not take it: the node starts all the same.
        var guard = Guard();
        guard.Prepare();
        (_disk.Free, _disk.MakeFails) = (5000 * Mb, true);
        guard.Prepare();
        _logs.WithEventId(1176).ShouldHaveSingleItem();
        await LookAsync(guard);
        guard.MarginMissing.ShouldBeTrue();
    }

    [Fact]
    public void HST_U_071_The_margin_never_keeps_the_node_from_starting()
    {
        var folder = Directory.CreateTempSubdirectory("wp-margin").FullName;
        try
        {
            var settings = new NodeSettings { Nats = { StorePath = folder, DiskMarginMb = 2 } };
            var paths = new NodePaths(folder, folder, folder, folder);
            EventLogDisk On(Func<string, long> total, Func<string, long> free) =>
                new(new NatsProcessSpecFactory(settings, paths, free), settings, null!, _time, total);

            // A share has no drive letter: nobody can say how big it is.
            static long Share(string path) => throw new ArgumentException("Drive name must be a root directory or a drive letter.");
            var share = new EventLogDiskGuard(On(Share, Share), _time, Logger());
            share.Prepare();
            share.Prepare();
            share.MarginMissing.ShouldBeTrue();
            _logs.WithEventId(1176).ShouldHaveSingleItem();

            // A power cut while the margin was made, and no room for a new one: its half goes away all the same.
            var part = Path.Combine(folder, EventLogDisk.MarginFile + ".part");
            File.WriteAllText(part, "half");
            var free = 3 * Mb;
            var guard = new EventLogDiskGuard(On(_ => 1000 * Mb, _ => free), _time, Logger());
            guard.Prepare();
            Directory.GetFiles(folder).ShouldBeEmpty();
            free = 100 * Mb;
            guard.Prepare();
            new FileInfo(Path.Combine(folder, EventLogDisk.MarginFile)).Length.ShouldBe(2 * Mb);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("write C:\\data\\8.blk: There is not enough space on the disk.", true)]
    [InlineData("write /data/8.blk: no space left on device", true)]
    [InlineData("write /data/8.blk: disk quota exceeded", true)]
    [InlineData("write /data/8.blk: input/output error", false)]
    public void HST_U_068_The_words_of_the_server(string words, bool full)
    {
        EventLogDisk.IsFull(words).ShouldBe(full);
        var error = "JetStream stream '$G > WP_LOG' write error: " + words;
        var said = System.Text.Json.JsonSerializer.Serialize(new { data = new { status = "error", errors = new object[] { new { type = "JETSTREAM", error = "JetStream is not current" }, new { type = "STREAM", error } } } });

        EventLogDisk.Read(Encoding.UTF8.GetBytes(said)).ShouldBe(new EventLogWriting(true, error));
        EventLogDisk.Read("""{"data":{"status":"unavailable","error":"JetStream is not current"}}"""u8.ToArray()).ShouldBe(new EventLogWriting(true, null));

        // After a full disk a server can switch its store off and go on without: a restart helps then too.
        var off = EventLogDisk.Read("""{"data":{"status":"error","errors":[{"type":"JETSTREAM","error":"JetStream not enabled (10076)"}]}}"""u8.ToArray());
        off.ShouldBe(new EventLogWriting(true, "JetStream not enabled (10076)"));
        EventLogDisk.IsConsequence(off.WriteError!).ShouldBeTrue();
        EventLogDisk.Read("{}"u8.ToArray()).Answered.ShouldBeFalse();
    }

    [Fact]
    public void HST_U_069_Never_two_servers_of_a_cluster_at_one_time()
    {
        string[] servers = ["a", "b", "c"];
        var turns = Enumerable.Range(0, 180).Select(s => servers.Where(own => EventLogDisk.IsTurn(servers, own, DateTimeOffset.UnixEpoch.AddSeconds(s))).ToList()).ToList();

        turns.ShouldAllBe(t => t.Count <= 1);
        turns.SelectMany(t => t).Distinct().Order().ShouldBe(servers);

        // A restart takes seconds and the clocks differ by seconds: half a minute is between two of them.
        turns.Skip(25).Take(35).ShouldAllBe(t => t.Count == 0);
    }

    private EventLogDiskGuard Guard() => new(_disk, _time, Logger());

    private ILogger<EventLogDiskGuard> Logger() => LoggerFactory.Create(b => b.AddProvider(_logs)).CreateLogger<EventLogDiskGuard>();

    private async Task LookAsync(EventLogDiskGuard guard, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            await guard.LookAsync(Ct);
            _time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class Disk : IEventLogDisk
    {
        public List<string> Done { get; } = [];

        public long Free { get; set; } = 100_000 * Mb;

        public string? Error { get; set; }

        public bool Answers { get; set; } = true;

        public bool Turn { get; set; } = true;

        public bool MakeFails { get; set; }

        public Action? OnRestart { get; set; }

        public long FreeBytes => Free;

        public long MarginBytes => 512 * Mb;

        public bool HasMargin { get; set; }

        public Exception? NotMeasured => null;

        public void Tidy()
        {
        }

        public void MakeMargin()
        {
            if (MakeFails)
            {
                throw new IOException("full");
            }

            Done.Add("make");
            HasMargin = true;
        }

        public void GiveMarginBack()
        {
            Done.Add("give back");
            HasMargin = false;
            Free += MarginBytes;
        }

        public Task<EventLogWriting> AskAsync(CancellationToken ct) => Task.FromResult(new EventLogWriting(Answers, Error));

        public Task<bool> IsTurnAsync(CancellationToken ct) => Task.FromResult(Turn);

        public Task RestartAsync(CancellationToken ct)
        {
            Done.Add("restart");
            OnRestart?.Invoke();
            return Task.CompletedTask;
        }
    }
}
