using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Files;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// A bucket that another node is making (spec CLU §4, §10): its name is in use before it can be read. The answers of JetStream are given by the test, on a
/// server without JetStream: a real cluster shows this for a moment only.
/// </summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
public sealed class NameInUseTests : IAsyncLifetime
{
    private const string InUse = """{"error":{"code":400,"err_code":10058,"description":"stream name already in use with a different configuration"}}""";
    private const string NotFound = """{"error":{"code":404,"err_code":10059,"description":"stream not found"}}""";
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly CancellationTokenSource _stop = new();
    private Process? _server;
    private NatsConnection? _jetStream;
    private Task _answering = Task.CompletedTask;
    private string _url = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var port = TestPorts.Free().ToString(CultureInfo.InvariantCulture);
        _url = $"nats://127.0.0.1:{port}";
        _server = Process.Start(new ProcessStartInfo(await NatsServerBinary.GetAsync(Ct), ["-a", "127.0.0.1", "-p", port]) { RedirectStandardError = true })!;
        _server.ErrorDataReceived += (_, _) => { };
        _server.BeginErrorReadLine();
        await Eventually.UntilAsync(async () =>
        {
            try
            {
                await using var connection = new NatsConnection(NatsOpts.Default with { Url = _url });
                await connection.ConnectAsync();
                return true;
            }
            catch (NatsException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(20), "the server listens", ct: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _answering.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_jetStream is not null)
        {
            await _jetStream.DisposeAsync();
        }

        if (_server is not null)
        {
            _server.Kill();
            await _server.WaitForExitAsync(CancellationToken.None);
            _server.Dispose();
        }

        _stop.Dispose();
    }

    [Fact]
    public async Task CLU_I_042_A_bucket_that_another_node_is_making_is_not_updated_but_opened_by_the_next_try()
    {
        await AnswerAsync(verb => verb == "CREATE" ? InUse : NotFound);
        await using var connection = new NatsConnection(NatsOpts.Default with { Url = _url });

        await Should.ThrowAsync<KvUnavailableException>(() => JetStreamClusterKv.OpenAsync(connection, "leases", replicas: 1, Ct));

        _asked.ShouldBe(["CREATE", "INFO"]);
    }

    [Fact]
    public async Task CLU_I_043_The_bucket_of_the_files_that_another_node_made_meanwhile_is_taken_as_it_is()
    {
        const long Theirs = 3 * ObjectStoreTransport.SmallestBucket;
        var there = false;
        await AnswerAsync(verb =>
        {
            if (verb == "CREATE")
            {
                there = true;
                return InUse;
            }

            return there
                ? $$$"""{"config":{"name":"OBJ_t_files","subjects":["$O.t_files.C.>","$O.t_files.M.>"],"max_bytes":{{{Theirs}}},"num_replicas":1,"retention":"limits","storage":"file","discard":"new"},"created":"2026-12-31T00:00:00Z","state":{"messages":0,"bytes":0,"first_seq":0,"last_seq":0,"consumer_count":0}}"""
                : NotFound;
        });
        await using var transport = Transport();

        (await transport.ListAsync(Ct))!.Capacity.ShouldBe(Theirs);
        _asked.Count(v => v == "CREATE").ShouldBe(1);
    }

    [Fact]
    public async Task CLU_I_044_The_bucket_of_the_files_that_cannot_be_read_yet_is_left_to_the_next_try()
    {
        await AnswerAsync(verb => verb == "CREATE" ? InUse : NotFound);
        await using var transport = Transport();

        (await Should.ThrowAsync<NatsJSApiException>(() => transport.ListAsync(Ct).AsTask())).Error.ErrCode.ShouldBe(10058);
        _asked.ShouldBe(["INFO", "CREATE", "INFO"]);
    }

    private ObjectStoreTransport Transport() => new(() => NatsOpts.Default with { Url = _url },
        new ClusterSettings { BucketPrefix = "t_", FileTransportBytes = ObjectStoreTransport.SmallestBucket }, new Alone(), TimeProvider.System, NullLogger.Instance);

    /// <summary>Answers the questions about streams in place of JetStream, and notes what was asked.</summary>
    private async Task AnswerAsync(Func<string, string> answer)
    {
        _jetStream = new NatsConnection(NatsOpts.Default with { Url = _url });
        var questions = await _jetStream.SubscribeCoreAsync<byte[]>("$JS.API.STREAM.*.>", cancellationToken: Ct);
        await _jetStream.PingAsync(Ct);
        _answering = Task.Run(async () =>
        {
            await using (questions)
            {
                await foreach (var question in questions.Msgs.ReadAllAsync(_stop.Token))
                {
                    var verb = question.Subject.Split('.')[3];
                    _asked.Enqueue(verb);
                    await question.ReplyAsync(answer(verb), cancellationToken: _stop.Token);
                }
            }
        }, CancellationToken.None);
    }

    private sealed class Alone : IClusterMembership
    {
        public event Action<MembershipChange>? Changed
        {
            add { }
            remove { }
        }

        public event Action<bool>? QuorumChanged
        {
            add { }
            remove { }
        }

        public NodeId Self { get; } = NodeId.New();

        public IReadOnlyList<NodeInfo> Members => [];

        public bool HasQuorum => true;
    }
}
