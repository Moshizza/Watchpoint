using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Internal.Nats;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class StreamProvisionerTests : IDisposable
{
    private const long Gb = 1024L * 1024 * 1024;

    private readonly PipelineHarness _harness = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task PIP_U_016_Stream_provisioner_creates_the_streams_with_settings()
    {
        var provisioner = Provisioner(_harness.Options);
        provisioner.Ready.ShouldBeFalse();

        await provisioner.EnsureStreamsAsync(Ct);

        provisioner.Ready.ShouldBeTrue();
        _harness.Broker.Streams.Keys.Order().ShouldBe(["T1_WP_AUT", "T1_WP_CFG", "T1_WP_LOG", "T1_WP_SYS"]);
        var log = _harness.Broker.Streams["T1_WP_LOG"];
        log.Subjects.ShouldBe(["t1.wp.log.>"]);
        log.MaxAge.ShouldBe(TimeSpan.FromDays(7));
        log.MaxBytes.ShouldBe(20 * Gb);
        foreach (var (name, subject) in new[] { ("T1_WP_CFG", "t1.wp.cfg.>"), ("T1_WP_SYS", "t1.wp.sys.>") })
        {
            var global = _harness.Broker.Streams[name];
            global.Subjects.ShouldBe([subject]);
            global.MaxAge.ShouldBe(TimeSpan.FromDays(30));
            global.MaxBytes.ShouldBe(2 * Gb);
        }

        // The runs of automations go with the records that started them (HIS §12).
        var runs = _harness.Broker.Streams["T1_WP_AUT"];
        (runs.Subjects.Single(), runs.MaxAge, runs.MaxBytes).ShouldBe(("t1.wp.aut.>", log.MaxAge, 1 * Gb));

        foreach (var stream in _harness.Broker.Streams.Values)
        {
            stream.DuplicateWindow.ShouldBe(TimeSpan.FromMinutes(2));
            stream.MaxMessageSize.ShouldBe(1024 * 1024);
            stream.Replicas.ShouldBe(1);
            (stream.FileStorage, stream.LimitsRetention, stream.DiscardOld, stream.AllowDirect, stream.DenyDelete, stream.DenyPurge)
                .ShouldBe((true, true, true, true, true, true));
        }

        // The JetStream form of these settings.
        var config = NatsLogBroker.ToConfig(log);
        config.Name.ShouldBe("T1_WP_LOG");
        config.Subjects.ShouldBe(["t1.wp.log.>"]);
        config.Storage.ShouldBe(StreamConfigStorage.File);
        config.Retention.ShouldBe(StreamConfigRetention.Limits);
        config.Discard.ShouldBe(StreamConfigDiscard.Old);
        config.DuplicateWindow.ShouldBe(TimeSpan.FromMinutes(2));
        config.MaxMsgSize.ShouldBe(1024 * 1024);
        config.MaxAge.ShouldBe(TimeSpan.FromDays(7));
        config.MaxBytes.ShouldBe(20 * Gb);
        config.NumReplicas.ShouldBe(1);
        (config.AllowDirect, config.DenyDelete, config.DenyPurge).ShouldBe((true, true, true));

        // Idempotent: a second start changes nothing.
        _harness.Broker.ManagementCalls.Clear();
        await Provisioner(_harness.Options).EnsureStreamsAsync(Ct);
        _harness.Broker.ManagementCalls.ShouldBe(["get T1_WP_CFG", "get T1_WP_SYS", "get T1_WP_AUT", "get T1_WP_LOG"]);
        _harness.Logs.WithEventId(1601).Count().ShouldBe(2);
    }

    [Fact]
    public async Task PIP_U_017_Incompatible_stream_detected()
    {
        var desired = Provisioner(_harness.Options).DesiredStreams().Single(s => s.Name == "T1_WP_LOG");
        _harness.Broker.AddStream(desired with { Subjects = ["other.log.>"] });

        var ex = await Should.ThrowAsync<PipelineException>(() => Provisioner(_harness.Options).EnsureStreamsAsync(Ct));

        ex.Error.Code.Value.ShouldBe("pipeline.stream.incompatible");
        ex.Error.Kind.ShouldBe(Kernel.Results.ErrorKind.Internal);
        ex.Error.Args["stream"].ShouldBe("T1_WP_LOG");
        ex.Message.ShouldContain("other.log.>");
        _harness.Broker.ManagementCalls.ShouldNotContain("update T1_WP_LOG"); // the stream is left as it is, start-up stops
        _harness.Broker.ManagementCalls.ShouldNotContain("create T1_WP_LOG");
        _harness.Broker.Streams["T1_WP_LOG"].Subjects.ShouldBe(["other.log.>"]);

        // Settings JetStream cannot change are incompatible too.
        foreach (var immutable in new[] { desired with { FileStorage = false }, desired with { DenyDelete = false }, desired with { DenyPurge = false }, desired with { LimitsRetention = false } })
        {
            _harness.Broker.AddStream(immutable);
            var provisioner = Provisioner(_harness.Options);
            (await Should.ThrowAsync<PipelineException>(() => provisioner.EnsureStreamsAsync(Ct))).Error.Code.Value.ShouldBe("pipeline.stream.incompatible");
            provisioner.Ready.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task PIP_U_018_Retention_and_size_settings_applied()
    {
        var options = PipelineOptions.FromConfiguration(Configuration(
            ("Log:Retention", "P3D"), ("Log:MaxBytes", "5GB"), ("Log:SubjectPrefix", "t1.wp"), ("Log:StreamPrefix", "T1_")));
        options.Retention.ShouldBe(TimeSpan.FromDays(3));
        options.MaxBytes.ShouldBe(5 * Gb);

        // Created with the configured values.
        await Provisioner(options).EnsureStreamsAsync(Ct);
        _harness.Broker.Streams["T1_WP_LOG"].MaxAge.ShouldBe(TimeSpan.FromDays(3));
        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe(5 * Gb);

        // Changed settings are applied to the existing stream (drift), the other streams are left alone.
        _harness.Broker.ManagementCalls.Clear();
        var changed = PipelineOptions.FromConfiguration(Configuration(
            ("Log:Retention", "P10D"), ("Log:MaxBytes", "8589934592"), ("Log:SubjectPrefix", "t1.wp"), ("Log:StreamPrefix", "T1_")));
        await Provisioner(changed).EnsureStreamsAsync(Ct);
        _harness.Broker.Streams["T1_WP_LOG"].MaxAge.ShouldBe(TimeSpan.FromDays(10));
        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe(8 * Gb);
        _harness.Broker.ManagementCalls.ShouldBe(["get T1_WP_CFG", "get T1_WP_SYS", "get T1_WP_AUT", "get T1_WP_LOG", "update T1_WP_AUT", "update T1_WP_LOG"]);
        _harness.Logs.WithEventId(1603).Select(l => l.Properties["Stream"]).ShouldBe(["T1_WP_AUT", "T1_WP_LOG"], "the runs live as long as the log");

        // JetStream reserves the size of a stream: with less storage than configured the largest stream gives way.
        using var small = new PipelineHarness();
        small.Broker.StorageLimit = 10 * Gb;
        await new StreamProvisioner(small.Broker, small.Options, small.Time, small.Logger("test").As<StreamProvisioner>()).EnsureStreamsAsync(Ct);
        small.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe(5 * Gb);
        small.Broker.Streams["T1_WP_CFG"].MaxBytes.ShouldBe(2 * Gb);
        var reduced = small.Logs.WithEventId(1604).ShouldHaveSingleItem();
        reduced.Level.ShouldBe(LogLevel.Warning);
        reduced.Properties["Bytes"].ShouldBe(5 * Gb);

        // Out-of-range settings are refused when the configuration is read.
        foreach (var (key, value) in new[]
        {
            ("Log:Retention", "PT1H"), ("Log:Retention", "P31D"), ("Log:Retention", "three days"), ("Log:MaxBytes", "512MB"),
            ("Log:Replicas", "2"), ("Log:SubjectPrefix", "Bad Prefix"), ("Log:StreamPrefix", "lower"), ("Log:AppendTimeout", "PT5M"),
        })
        {
            Should.Throw<InvalidOperationException>(() => PipelineOptions.FromConfiguration(Configuration((key, value)))).Message.ShouldContain(key);
        }

        // D11: the largest retention accepted is P30D.
        PipelineOptions.FromConfiguration(Configuration(("Log:Retention", "P30D"))).Retention.ShouldBe(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task PIP_U_063_Stream_placement_refused_while_the_cluster_forms_is_retried()
    {
        // The second stream is refused three times on creation, then an update of a later start once.
        var refusals = 3;
        _harness.Broker.ManagementFault = name => name == "T1_WP_SYS" && refusals-- > 0 ? Refused() : null;
        var provisioner = Provisioner(_harness.Options);
        var started = _harness.Time.GetTimestamp();

        await _harness.PumpAsync(provisioner.EnsureStreamsAsync(Ct).ContinueWith(t => t.IsCompletedSuccessfully, Ct));

        provisioner.Ready.ShouldBeTrue();
        _harness.Broker.ManagementCalls.Count(c => c == "create T1_WP_SYS").ShouldBe(4);
        _harness.Time.GetElapsedTime(started).ShouldBeGreaterThan(TimeSpan.Zero);
        var waiting = _harness.Logs.WithEventId(1616).ShouldHaveSingleItem(); // at most one line per 5 s
        waiting.Level.ShouldBe(LogLevel.Warning);
        waiting.Properties["Stream"].ShouldBe("T1_WP_SYS");
        waiting.Properties["Replicas"].ShouldBe(1);

        var updates = 1;
        _harness.Broker.ManagementFault = _ => updates-- > 0 ? Refused() : null;
        var changed = new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", Retention = TimeSpan.FromDays(3) };
        _harness.Broker.ManagementCalls.Clear();
        await _harness.PumpAsync(Provisioner(changed).EnsureStreamsAsync(Ct).ContinueWith(t => t.IsCompletedSuccessfully, Ct));
        _harness.Broker.ManagementCalls.Count(c => c == "update T1_WP_AUT").ShouldBe(2);
        _harness.Broker.Streams["T1_WP_LOG"].MaxAge.ShouldBe(TimeSpan.FromDays(3));
    }

    [Fact]
    public async Task PIP_U_064_Cluster_with_too_few_peers_fails_after_the_placement_timeout()
    {
        _harness.Broker.ManagementFault = _ => Refused();
        var provisioner = Provisioner(_harness.Options);
        var started = _harness.Time.GetTimestamp();

        var run = provisioner.EnsureStreamsAsync(Ct);
        await _harness.PumpUntilAsync(() => run.IsCompleted, TimeSpan.FromSeconds(1));
        var ex = await Should.ThrowAsync<PipelineException>(() => run);

        _harness.Time.GetElapsedTime(started).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(5));
        ex.Error.Code.Value.ShouldBe("pipeline.stream.too_few_peers");
        ex.Error.Kind.ShouldBe(Kernel.Results.ErrorKind.Unavailable);
        ex.Error.Args["stream"].ShouldBe("T1_WP_CFG");
        ex.Error.Args["replicas"].ShouldBe(1);
        ex.Message.ShouldContain("10005");
        provisioner.Ready.ShouldBeFalse();
        _harness.Logs.WithEventId(1616).Count().ShouldBeGreaterThan(1);

        // A shutdown ends the wait at once, as a cancellation.
        using var stop = new CancellationTokenSource();
        var waiting = Provisioner(_harness.Options).EnsureStreamsAsync(stop.Token);
        waiting.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task PIP_U_065_Other_refusals_fail_at_once()
    {
        // What JetStream answers. Lack of storage is halved (as 10047) only when no peer may still be missing.
        NatsLogBroker.ManagementError(ApiError(10047, "insufficient storage resources available")).ShouldBeOfType<BrokerStorageException>();
        NatsLogBroker.ManagementError(ApiError(10005, "no suitable peers for placement, Insufficient Storage")).ShouldBeOfType<BrokerStorageException>();
        foreach (var temporary in new[]
        {
            "no suitable peers for placement, peer offline",
            "no suitable peers for placement, peer offline, insufficient storage",
            "no suitable peers for placement, insufficient storage, miscellaneous issue",
            "no suitable peers for placement",
            "a wording this version does not know",
        })
        {
            NatsLogBroker.ManagementError(ApiError(10005, temporary)).ShouldBeOfType<BrokerPlacementException>(temporary);
        }

        NatsLogBroker.ManagementError(ApiError(10074, "replicas > 1 not supported in non-clustered mode")).ShouldBeOfType<BrokerRejectedException>();

        _harness.Broker.ManagementFault = _ => new BrokerRejectedException("invalid configuration (10052)");
        var ex = await Should.ThrowAsync<PipelineException>(() => Provisioner(_harness.Options).EnsureStreamsAsync(Ct));

        ex.Error.Code.Value.ShouldBe("pipeline.stream.incompatible");
        _harness.Broker.ManagementCalls.ShouldNotContain(c => c.StartsWith("create T1_WP_CFG") || c.StartsWith("create T1_WP_ROOM"));
        _harness.Logs.WithEventId(1616).ShouldBeEmpty();
    }

    [Fact]
    public async Task PIP_U_161_A_server_that_cannot_write_its_store_is_unavailable_and_not_an_incompatible_stream()
    {
        // What the pinned server answers while it cannot write the folder of a stream: a generic code, and the reason only in its own log.
        Exception Fault() => NatsLogBroker.ManagementError(ApiError(10049, "error creating store for stream"));
        Fault().ShouldBeOfType<BrokerUnavailableException>();
        NatsLogBroker.ManagementError(ApiError(10049, "another reason")).ShouldBeOfType<BrokerRejectedException>("the code alone says nothing");

        // It passes: the start goes on, for every stream it makes (the turn, the room, the real ones).
        var failed = new HashSet<string>();
        _harness.Broker.ManagementFault = name => failed.Add(name) ? Fault() : null;
        var options = new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", RetryDelayMin = TimeSpan.FromMilliseconds(1), RetryDelayMax = TimeSpan.FromMilliseconds(1) };
        var provisioner = Provisioner(options);
        await RunAsync(provisioner.EnsureStreamsAsync(Ct));
        provisioner.Ready.ShouldBeTrue();
        failed.Count.ShouldBe(6);
        _harness.Logs.WithEventId(1602).ShouldNotBeEmpty();

        // It stays: the error says what the server said.
        options.StreamPrefix = "T2_";
        _harness.Broker.ManagementFault = _ => Fault();
        var ex = await Should.ThrowAsync<PipelineException>(() => RunAsync(Provisioner(options).EnsureStreamsAsync(Ct)));
        ex.Error.Code.Value.ShouldBe("pipeline.log.unavailable");
        ex.Error.DeveloperDetail.ShouldNotBeNull().ShouldContain("error creating store for stream");

        async Task RunAsync(Task run)
        {
            await _harness.PumpUntilAsync(() => run.IsCompleted, TimeSpan.FromMilliseconds(100));
            await run;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PIP_U_075_Streams_of_a_cluster_never_reserve_more_than_there_is(bool otherNodeCreatedTheFirst)
    {
        _harness.Broker.StorageLimit = 12 * Gb - (Gb / 2);
        _harness.Broker.ReservationDelay = TimeSpan.FromSeconds(1);
        var options = new PipelineOptions
        {
            SubjectPrefix = "t1.wp",
            StreamPrefix = "T1_",
            Replicas = 3,
            MaxBytes = 32 * Gb,
            GlobalMaxBytes = 32 * Gb,
        };
        var provisioner = Provisioner(options);
        if (otherNodeCreatedTheFirst)
        {
            await _harness.Broker.CreateStreamAsync(provisioner.DesiredStreams()[0] with { MaxBytes = 8 * Gb }, Ct);
        }

        await _harness.PumpAsync(provisioner.EnsureStreamsAsync(Ct).ContinueWith(t => t.IsCompletedSuccessfully, Ct));

        provisioner.Ready.ShouldBeTrue();
        _harness.Broker.Streams.Values.Sum(s => s.MaxBytes).ShouldBeLessThanOrEqualTo(_harness.Broker.StorageLimit);
        _harness.Broker.Streams["T1_WP_CFG"].MaxBytes.ShouldBe((otherNodeCreatedTheFirst ? 8 : 3) * Gb);
        _harness.Broker.Streams["T1_WP_SYS"].MaxBytes.ShouldBe((otherNodeCreatedTheFirst ? 1 : 3) * Gb);
        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe((otherNodeCreatedTheFirst ? 1 : 3) * Gb);

        // The next start finds the streams and does not wait.
        var started = _harness.Time.GetTimestamp();
        await Provisioner(options).EnsureStreamsAsync(Ct);
        _harness.Time.GetElapsedTime(started).ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(4, 1, 0.9375, 0.9375)]
    [InlineData(8, 1, 2, 2.5)]
    [InlineData(15, 1, 2, 10)]
    [InlineData(50, 1, 2, 20)]
    [InlineData(4, 3, 0.9375, 0.9375)]
    [InlineData(8, 3, 2, 2.5)]
    [InlineData(15, 3, 2, 10)]
    [InlineData(50, 3, 2, 20)]
    public async Task PIP_U_148_The_sizes_of_all_streams_are_planned_together(int limit, int replicas, double global, double log)
    {
        _harness.Broker.StorageLimit = limit * Gb;
        _harness.Broker.ReservationDelay = replicas > 1 ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
        var options = new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", Replicas = replicas };

        await _harness.PumpAsync(Provisioner(options).EnsureStreamsAsync(Ct).ContinueWith(t => t.IsCompletedSuccessfully, Ct));

        var sizes = _harness.Broker.Streams.ToDictionary(s => s.Key, s => s.Value.MaxBytes / (double)Gb);
        sizes.Keys.Order().ShouldBe(["T1_WP_AUT", "T1_WP_CFG", "T1_WP_LOG", "T1_WP_SYS"]); // nothing of the planning is left
        (sizes["T1_WP_CFG"], sizes["T1_WP_SYS"], sizes["T1_WP_AUT"], sizes["T1_WP_LOG"]).ShouldBe((global, global, Math.Min(1, global), log));
        sizes.Values.Sum().ShouldBeLessThanOrEqualTo(limit);
    }

    [Fact]
    public async Task PIP_U_149_With_too_little_room_for_all_no_stream_is_made()
    {
        _harness.Broker.StorageLimit = 200 * 1024 * 1024;
        var provisioner = Provisioner(_harness.Options);

        var ex = await Should.ThrowAsync<PipelineException>(() => provisioner.EnsureStreamsAsync(Ct));

        ex.Error.Code.Value.ShouldBe("pipeline.stream.no_room");
        (ex.Error.Args["needed"], ex.Error.Args["neededGb"], ex.Error.Args["streams"]).ShouldBe(((object?)(256L * 1024 * 1024), (object?)0.3, (object?)4));
        ex.Message.ShouldContain("max_file_store");
        _harness.Broker.Streams.ShouldBeEmpty();
        var health = await new PipelineLogHealthCheck(_harness.Broker, provisioner).CheckHealthAsync(new(), Ct);
        health.Description!.ShouldContain("cannot reserve 268435456 bytes");
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(8, null)]
    [InlineData(15, 10)]
    [InlineData(50, 20)]
    public async Task PIP_U_153_Streams_get_copies_on_servers_that_join_and_keep_their_size(int limitOfTheNew, int? log)
    {
        // One server made them with 15 GB. The new servers each take a copy of all.
        _harness.Broker.StorageLimit = 15 * Gb;
        await Provisioner(_harness.Options).EnsureStreamsAsync(Ct);
        var before = _harness.Broker.Streams.ToDictionary(s => s.Key, s => s.Value.MaxBytes);
        _harness.Broker.StorageLimit = limitOfTheNew * Gb;
        var start = _harness.PumpAsync(Provisioner(new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", Replicas = 3 }).EnsureStreamsAsync(Ct).ContinueWith(t => t.Exception?.InnerException, Ct));

        var failure = await start;

        if (log is null)
        {
            var error = failure.ShouldBeOfType<PipelineException>().Error;
            (error.Code.Value, error.Args["neededGb"], error.Args["streams"]).ShouldBe(("pipeline.stream.no_room", 15.0, 4));
            _harness.Broker.Streams.ShouldAllBe(s => s.Value.MaxBytes == before[s.Key] && s.Value.Replicas == 1);
            return;
        }

        failure.ShouldBeNull();
        _harness.Broker.Streams.Values.ShouldAllBe(s => s.Replicas == 3);
        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe(log.Value * Gb);
    }

    [Fact]
    public async Task PIP_U_150_A_missing_stream_is_planned_beside_those_that_are_there()
    {
        // An update brought a new stream, and the limit was raised: the new one comes before the others grow.
        _harness.Broker.StorageLimit = 6 * Gb;
        foreach (var stream in Provisioner(_harness.Options).DesiredStreams().Where(s => s.Name != "T1_WP_AUT"))
        {
            _harness.Broker.AddStream(stream with { MaxBytes = Gb });
        }

        await Provisioner(_harness.Options).EnsureStreamsAsync(Ct);

        _harness.Broker.Streams["T1_WP_AUT"].MaxBytes.ShouldBe(Gb);
        _harness.Broker.Streams.Values.ShouldAllBe(s => s.MaxBytes >= Gb);
        _harness.Broker.Streams.Values.Sum(s => s.MaxBytes).ShouldBeLessThanOrEqualTo(6 * Gb);
    }

    [Theory]
    [InlineData(8, 2.5)]
    [InlineData(15, 10)] // Nothing is left: the second node cannot even make its empty stream.
    public async Task PIP_U_151_Two_nodes_that_start_at_once_make_one_plan(int limit, double log)
    {
        _harness.Broker.StorageLimit = limit * Gb;
        _harness.Broker.ReservationDelay = TimeSpan.FromSeconds(1);
        var options = new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", Replicas = 3 };

        await _harness.PumpAsync(Task.WhenAll(Provisioner(options).EnsureStreamsAsync(Ct), Provisioner(options).EnsureStreamsAsync(Ct)).ContinueWith(t => t.IsCompletedSuccessfully, Ct));

        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe((long)(log * Gb));
        _harness.Broker.ManagementCalls.Count(c => c == "create T1_WP_LOG").ShouldBe(1);
        _harness.Broker.Streams.Count.ShouldBe(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PIP_U_154_A_node_that_starts_while_another_one_used_all_the_room_finds_the_streams(bool stillAtIt)
    {
        _harness.Broker.StorageLimit = 15 * Gb;
        var desired = Provisioner(_harness.Options).DesiredStreams();
        var refusals = 0;
        _harness.Broker.ManagementFault = name =>
        {
            if (name != "T1_WP_SETUP")
            {
                return null;
            }

            // The other node holds the room for all, then it makes them: nothing is left, not even for the empty stream.
            refusals++;
            if (stillAtIt && refusals == 1)
            {
                _harness.Broker.AddStream(desired[0] with { Name = name, Subjects = ["t1.wp.setup.other"], MaxBytes = -1 });
            }
            else
            {
                foreach (var stream in desired)
                {
                    _harness.Broker.AddStream(stream with { MaxBytes = Math.Min(stream.MaxBytes, 10 * Gb) });
                }
            }

            return new BrokerStorageException("insufficient storage resources available (10047)");
        };

        (await _harness.PumpAsync(Provisioner(_harness.Options).EnsureStreamsAsync(Ct).ContinueWith(t => t.Exception?.InnerException, Ct))).ShouldBeNull();

        _harness.Broker.ManagementCalls.ShouldNotContain("create T1_WP_LOG");
    }

    [Fact]
    public async Task PIP_U_155_Two_nodes_that_take_over_from_one_that_stopped_make_one_plan()
    {
        // Both have waited long enough at the same moment; the deletion of the second one arrives when the first has its own stream there.
        _harness.Broker.StorageLimit = 8 * Gb;
        _harness.Broker.ReservationDelay = TimeSpan.FromSeconds(1);
        _harness.Broker.DeletionDelay = before => before switch
        {
            0 => TimeSpan.FromMilliseconds(100),
            1 => TimeSpan.FromMilliseconds(500),
            _ => TimeSpan.Zero,
        };
        var options = new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", Replicas = 3 };
        _harness.Broker.AddStream(Provisioner(options).DesiredStreams()[0] with { Name = "T1_WP_SETUP", Subjects = ["t1.wp.setup.gone"], MaxBytes = -1 });

        await _harness.PumpAsync(Task.WhenAll(Provisioner(options).EnsureStreamsAsync(Ct), Provisioner(options).EnsureStreamsAsync(Ct)).ContinueWith(t => t.IsCompletedSuccessfully, Ct), TimeSpan.FromMilliseconds(50));

        _harness.Broker.ManagementCalls.Count(c => c == "create T1_WP_LOG").ShouldBe(1);
        _harness.Broker.Streams.Keys.Order().ShouldBe(["T1_WP_AUT", "T1_WP_CFG", "T1_WP_LOG", "T1_WP_SYS"]);
        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe(5 * Gb / 2);
    }

    [Fact]
    public async Task PIP_U_152_What_a_node_left_that_stopped_while_it_planned_is_taken_away()
    {
        _harness.Broker.StorageLimit = 8 * Gb;
        var any = Provisioner(_harness.Options).DesiredStreams()[0];
        _harness.Broker.AddStream(any with { Name = "T1_WP_SETUP", Subjects = ["t1.wp.setup.gone"], MaxBytes = -1 });
        _harness.Broker.AddStream(any with { Name = "T1_WP_ROOM", Subjects = ["t1.wp.room"], MaxBytes = 8 * Gb });
        var started = _harness.Time.GetTimestamp();

        await _harness.PumpAsync(Provisioner(_harness.Options).EnsureStreamsAsync(Ct).ContinueWith(t => t.IsCompletedSuccessfully, Ct));

        _harness.Broker.Streams.Keys.Order().ShouldBe(["T1_WP_AUT", "T1_WP_CFG", "T1_WP_LOG", "T1_WP_SYS"]);
        _harness.Broker.Streams["T1_WP_LOG"].MaxBytes.ShouldBe(5 * Gb / 2);
        _harness.Time.GetElapsedTime(started).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(30), "another node could still be at it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Its room holds all the storage: the server says that first, and not that the name is in use.
    public async Task PIP_U_162_The_turn_of_another_node_that_cannot_be_read_yet_is_waited_for(bool full)
    {
        _harness.Broker.StorageLimit = 15 * Gb;
        var options = new PipelineOptions { SubjectPrefix = "t1.wp", StreamPrefix = "T1_", Replicas = 3 };
        var desired = Provisioner(options).DesiredStreams();
        _harness.Broker.AddStream(desired[0] with { Name = "T1_WP_SETUP", Subjects = ["t1.wp.setup.other"], MaxBytes = -1 });
        if (full)
        {
            _harness.Broker.AddStream(desired[0] with { Name = "T1_WP_ROOM", Subjects = ["t1.wp.room"], MaxBytes = 15 * Gb });
            _harness.Broker.ManagementFault = name => name == "T1_WP_SETUP" && _harness.Broker.Streams.ContainsKey("T1_WP_ROOM") ? new BrokerStorageException("insufficient storage resources available (10047)") : null;
        }

        var started = _harness.Time.GetTimestamp();
        _harness.Broker.NotShownYet = name => name == "T1_WP_SETUP" && _harness.Time.GetElapsedTime(started) < TimeSpan.FromSeconds(1.5);
        var start = Provisioner(options).EnsureStreamsAsync(Ct).ContinueWith(t => t.Exception?.InnerException, Ct);
        await _harness.PumpUntilAsync(() => _harness.Time.GetElapsedTime(started) > TimeSpan.FromSeconds(5) || start.IsCompleted, TimeSpan.FromMilliseconds(100));

        start.IsCompleted.ShouldBeFalse(start.IsCompleted ? (await start)?.Message : null);
        _harness.Broker.Streams.ContainsKey("T1_WP_ROOM").ShouldBe(full, "it belongs to the node that plans");

        // The other node makes the streams and leaves.
        foreach (var stream in desired)
        {
            _harness.Broker.AddStream(stream with { MaxBytes = Math.Min(stream.MaxBytes, Gb) });
        }

        await _harness.Broker.DeleteStreamAsync("T1_WP_ROOM", Ct);
        await _harness.Broker.DeleteStreamAsync("T1_WP_SETUP", Ct);
        (await _harness.PumpAsync(start)).ShouldBeNull();
        _harness.Broker.ManagementCalls.ShouldNotContain("create T1_WP_LOG");
        if (!full)
        {
            // The wait for the name is told when it begins, with the words and the code of the server, and when it is over.
            _harness.Logs.WithEventId(1602).First().RenderedMessage.ShouldContain("stream name already in use with a different configuration (10058)");
            _harness.Logs.WithEventId(1687).Count().ShouldBe(1);
        }
    }

    [Theory]
    [InlineData("T1_WP_SETUP")]
    [InlineData("T1_WP_LOG")]
    public async Task PIP_U_163_A_name_in_use_that_can_never_be_read_is_an_unavailable_log(string hidden)
    {
        _harness.Broker.AddStream(Provisioner(_harness.Options).DesiredStreams()[0] with { Name = hidden, Subjects = ["t1.wp.other"] });
        _harness.Broker.NotShownYet = name => name == hidden;
        var started = _harness.Time.GetTimestamp();

        var ex = (await _harness.PumpAsync(Provisioner(_harness.Options).EnsureStreamsAsync(Ct).ContinueWith(t => t.Exception?.InnerException, Ct))).ShouldBeOfType<PipelineException>();

        ex.Error.Code.Value.ShouldBe("pipeline.log.unavailable");
        ex.Error.DeveloperDetail.ShouldNotBeNull().ShouldContain("10058");
        _harness.Time.GetElapsedTime(started).ShouldBeGreaterThanOrEqualTo(_harness.Options.AppendTimeout);
    }

    [Fact]
    public async Task PIP_U_165_A_stop_ends_the_wait_for_a_name_at_once()
    {
        _harness.Broker.AddStream(Provisioner(_harness.Options).DesiredStreams()[0] with { Name = "T1_WP_SETUP", Subjects = ["t1.wp.other"] });
        _harness.Broker.NotShownYet = name => name == "T1_WP_SETUP";
        using var stop = new CancellationTokenSource();
        var start = Provisioner(_harness.Options).EnsureStreamsAsync(stop.Token);
        await _harness.PumpUntilAsync(() => _harness.Logs.WithEventId(1602).Any(), TimeSpan.FromMilliseconds(100));
        start.IsCompleted.ShouldBeFalse();

        // The clock stands still from here on.
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => start.WaitAsync(TestTimeouts.Default, Ct));
    }

    [Fact]
    public async Task PIP_U_164_What_is_incompatible_is_what_was_read()
    {
        // A node that did not wait for its turn makes a stream with other subjects: known when it can be read.
        _harness.Broker.AddStream(Provisioner(_harness.Options).DesiredStreams()[0] with { Name = "T1_WP_LOG", Subjects = ["t1.wp.other"] });
        _harness.Broker.NotShownYet = name => name == "T1_WP_LOG" && _harness.Broker.ManagementCalls.Count(c => c == "create T1_WP_LOG") < 2;

        var ex = (await _harness.PumpAsync(Provisioner(_harness.Options).EnsureStreamsAsync(Ct).ContinueWith(t => t.Exception?.InnerException, Ct))).ShouldBeOfType<PipelineException>();

        ex.Error.Code.Value.ShouldBe("pipeline.stream.incompatible");
        ex.Message.ShouldContain("subjects are [t1.wp.other]");

        // One this version does not know is refused at once, with its code: so that it is recognised in a log.
        NatsLogBroker.ManagementError(ApiError(19999, "a new reason")).ShouldBeOfType<BrokerRejectedException>().Message.ShouldBe("a new reason (19999)");

        // What the server says about itself is no conflict of settings.
        NatsLogBroker.ManagementError(ApiError(10058, "stream name already in use with a different configuration")).ShouldBeOfType<BrokerNameInUseException>();
        foreach (var code in new[] { 10008, 10009, 10039, 10076, 10118, 10194 })
        {
            NatsLogBroker.ManagementError(ApiError(code, "not now")).ShouldBeOfType<BrokerUnavailableException>(code.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static BrokerPlacementException Refused() => new("no suitable peers for placement (10005)");

    private static NatsJSApiException ApiError(int code, string description) =>
        new(new ApiError { Code = 400, ErrCode = code, Description = description });

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Theory]
    [InlineData(null, 1, 0, 1)]
    [InlineData(null, 2, 0, 1)]
    [InlineData(null, 3, 1, 3)]
    [InlineData(null, 5, 1, 3)]
    [InlineData(null, 1, 3, 3)]
    [InlineData(null, 1, 5, 5)]
    [InlineData(5, 3, 1, 3)]
    [InlineData(5, 4, 3, 3)]
    [InlineData(5, 5, 3, 5)]
    [InlineData(3, 2, 3, 3)]
    [InlineData(1, 3, 1, 1)]
    [InlineData(1, 3, 3, 1)]
    public async Task PIP_U_130_The_copies_follow_the_servers_up_to_the_setting_and_only_the_setting_lowers_them(int? setting, int servers, int existing, int expected)
    {
        var options = _harness.Options;
        (options.Replicas, options.ReplicasSet) = (Math.Max(existing, 1), true);
        if (existing > 0)
        {
            await EnsureAsync(Provisioner(options));
        }

        (options.Replicas, options.ReplicasSet) = (setting ?? 1, setting is not null);
        await EnsureAsync(Provisioner(options, new Servers(servers)));
        _harness.Broker.Streams.Values.ShouldAllBe(s => s.Replicas == expected);

        // Where somebody else sees to the servers, the setting is the number.
        await EnsureAsync(Provisioner(options, new Servers(null)));
        _harness.Broker.Streams.Values.ShouldAllBe(s => s.Replicas == (setting ?? 1));
    }

    /// <summary>In a cluster it waits between two new streams.</summary>
    private async Task EnsureAsync(StreamProvisioner provisioner)
    {
        var done = provisioner.EnsureStreamsAsync(Ct);
        await Eventually.UntilAsync(
            () =>
            {
                _harness.Time.Advance(TimeSpan.FromSeconds(1));
                return done.IsCompleted;
            },
            ct: Ct);
        await done;
    }

    private sealed class Servers(int? count) : IEventLogServers
    {
        public ValueTask<int?> CountAsync(CancellationToken ct) => ValueTask.FromResult(count);
    }

    private StreamProvisioner Provisioner(PipelineOptions options, IEventLogServers? servers = null) =>
        new(_harness.Broker, options, _harness.Time, _harness.Logger("test").As<StreamProvisioner>(), servers);
}

internal static class LoggerExtensions
{
    /// <summary>Adapts a logger to the typed logger a class asks for.</summary>
    public static ILogger<T> As<T>(this ILogger logger) => new TypedLogger<T>(logger);

    private sealed class TypedLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
