using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Connections;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>Video calls to a connection that runs on another node (IRT §7.7, VID §5).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class NodeVideoChannelTests
{
    private static readonly DeviceHandle _camera = new(new("srv", "cam-1"), "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_070_The_node_that_runs_the_connection_answers_and_the_next_one_after_it()
    {
        await using var site = await Site.StartAsync();

        (await site.B.LiveAsync(site.Id)).Value.Credentials!.Password.ShouldBe(ScriptedVideoProvider.Password);
        (site.A.Camera.Calls.Count, site.B.Camera.Calls.Count).ShouldBe((1, 0));
        (await site.A.LiveAsync(site.Id)).IsSuccess.ShouldBeTrue();
        site.Wire.Messages.Count.ShouldBe(2, "A does not ask anybody");
        (await site.B.LiveAsync(ConnectionId.New())).Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotFound);

        site.A.Ownership.Lose(site.Id);
        await Eventually.UntilAsync(() => site.Wire.Listeners.IsEmpty, ct: Ct);
        (await site.B.LiveAsync(site.Id)).Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotRunning);
        site.B.Ownership.Gain(site.Id, 8);
        await site.B.Harness.WaitForAsync(site.Id, ConnectionState.Connected);
        await Eventually.UntilAsync(() => site.Wire.Listeners.Count == 1, ct: Ct);

        (await site.A.LiveAsync(site.Id)).IsSuccess.ShouldBeTrue();
        site.B.Camera.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_071_Between_the_nodes_nobody_reads_the_password_or_asks_in_their_place()
    {
        await using var site = await Site.StartAsync();
        await site.B.LiveAsync(site.Id);

        foreach (var readable in site.Wire.Messages.Select(Encoding.Latin1.GetString))
        {
            readable.ShouldNotContain(ScriptedVideoProvider.Password);
            readable.ShouldNotContain("cam-1");
            readable.ShouldNotContain("10.0.0.5");
        }

        var question = site.Wire.Messages.First();

        // Somebody without the key: no answer, and the connector is not asked.
        (await site.Wire.AskAsync(site.Id, question[..^1])).ShouldBeEmpty();
        (await site.Wire.AskAsync(site.Id, "{}"u8.ToArray())).ShouldBeEmpty();

        // A question of before, sent once more: at once, and when the node has forgotten it.
        (await site.Wire.AskAsync(site.Id, question)).ShouldBeEmpty();
        site.A.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        (await site.Wire.AskAsync(site.Id, question)).ShouldBeEmpty();
        site.A.Camera.Calls.Count.ShouldBe(1);
        site.A.Harness.Logs.WithEventId(1906).Count().ShouldBe(4);

        // An answer to another question.
        site.Wire.Tamper = _ => site.Wire.Messages.ElementAt(1);
        site.B.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        (await site.B.LiveAsync(site.Id)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
        site.B.Harness.Logs.WithEventId(1906).Count().ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_077_A_node_goes_on_listening_after_an_error_and_never_answers_twice()
    {
        await using var site = await Site.StartAsync();
        var first = site.Wire.Listeners[site.Id.Value];

        // The end of a subscription fails, and it goes on listening.
        site.Wire.EndFails = true;
        site.A.Ownership.Lose(site.Id);
        await Eventually.UntilAsync(() => site.A.Harness.Logs.WithEventId(1907).Any(), ct: Ct);
        site.Wire.EndFails = false;
        await Should.ThrowAsync<InvalidOperationException>(() => first(new byte[1]), "without an answer the asking node takes that of the other one");

        // The start fails too, and with an error nobody expected.
        site.Wire.StartFails = true;
        site.A.Ownership.Gain(site.Id, 9);
        await Eventually.UntilAsync(() => site.A.Harness.Logs.WithEventId(1907).Count() == 2, ct: Ct);
        site.Wire.StartFails = false;
        site.A.Harness.Clock.Advance(TimeSpan.FromSeconds(5));
        await Eventually.UntilAsync(() => site.Wire.Listeners[site.Id.Value] != first, ct: Ct);
        await site.A.Harness.WaitForAsync(site.Id, ConnectionState.Connected);

        (await site.B.LiveAsync(site.Id)).IsSuccess.ShouldBeTrue();
        await Should.ThrowAsync<InvalidOperationException>(() => first(site.Wire.Messages.First()));
        site.A.Camera.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_072_Refusals_pass_and_pictures_do_not()
    {
        await using var site = await Site.StartAsync();
        site.A.Camera.Refusal = VideoProviderErrors.OfflineError();
        (await site.B.LiveAsync(site.Id)).Error.Code.Value.ShouldBe(VideoProviderErrors.Offline);
        site.A.Camera.Refusal = null;

        (await site.B.Provider(site.Id).GetSnapshotAsync(_camera, null, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);

        site.Wire.Silent = true;
        (await site.B.LiveAsync(site.Id)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
    }

    [Fact]
    public async Task VID_U_098_The_node_that_has_the_picture_stores_it_and_the_other_gets_the_file()
    {
        await using var site = await Site.StartAsync();
        var note = JsonSerializer.SerializeToElement(new { name = "Gate" });

        var file = (await site.B.Moves.StoreAsync(site.Id, VideoCalls.Picture(_camera.Key, null), note, Ct)).Value;

        file.ShouldBe(site.A.Pictures.Files.Single());
        site.B.Pictures.Files.ShouldBeEmpty();
        site.A.Pictures.Notes.Single().ShouldBe("""{"name":"Gate"}""");
        site.A.Pictures.Bytes.Single().ShouldBe(site.A.Camera.Picture);
        site.Wire.Messages.ShouldAllBe(m => m.Length < 1_000, "the picture did not travel");

        site.A.Camera.Refusal = VideoProviderErrors.UnsupportedError("snapshot");
        (await site.B.Moves.StoreAsync(site.Id, VideoCalls.Picture(_camera.Key, null), note, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        (await site.A.Moves.StoreAsync(site.Id, VideoCalls.Picture(_camera.Key, null), note, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        site.A.Pictures.Files.Count.ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_081_Whoever_moves_a_camera_has_it_on_every_node()
    {
        await using var site = await Site.StartAsync();
        PtzCaller alice = new(AuditActor.User(TestIds.Uuid(1), "Alice", AuditClientKind.Desktop, "PC-1", "10.1.1.1"), "Alice", 5, TestIds.Uuid(11), 1);
        PtzCaller bob = new(AuditActor.User(TestIds.Uuid(2), "Bob"), "Bob", 5, TestIds.Uuid(12), 1);
        PtzCaller chief = new(AuditActor.User(TestIds.Uuid(3), "Chief"), "Chief", 9, TestIds.Uuid(13), 1);
        var left = new PtzOperation.ContinuousMove(-0.5, 0, 0, TimeSpan.FromHours(1));

        (await site.B.Moves.MoveAsync(site.Id, _camera.Key, left, alice, Ct)).IsSuccess.ShouldBeTrue();
        var refused = await site.A.Moves.MoveAsync(site.Id, _camera.Key, new PtzOperation.Home(), bob, Ct);
        refused.Error.Code.Value.ShouldBe(PtzErrors.Locked);
        var elsewhere = await site.B.Moves.MoveAsync(site.Id, _camera.Key, new PtzOperation.Home(), bob with { Number = 2 }, Ct);
        elsewhere.Error.Code.Value.ShouldBe(PtzErrors.Locked);
        elsewhere.Error.Args["by"].ShouldBe("Alice");
        elsewhere.Error.Args["until"].ShouldBe(ArgumentText.Of(refused.Error.Args["until"]));
        (await site.B.Moves.GetStateAsync(site.Id, _camera.Key, Ct)).Value.ShouldBe((await site.A.Moves.GetStateAsync(site.Id, _camera.Key, Ct)).Value);

        // The camera stops although the node that asked says nothing any more.
        site.A.Harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually.UntilAsync(() => site.A.Camera.Calls.Count(c => c.Contains("Stop", StringComparison.Ordinal)) == 1, ct: Ct);

        // And at once when that node knows that the client is gone.
        (await site.B.Moves.MoveAsync(site.Id, _camera.Key, left, alice with { Number = 2 }, Ct)).IsSuccess.ShouldBeTrue();
        (await site.B.Moves.EndAsync(site.Id, _camera.Key, alice.Source, Ct)).IsSuccess.ShouldBeTrue();
        site.A.Camera.Calls.Count(c => c.Contains("Stop", StringComparison.Ordinal)).ShouldBe(2);

        (await site.B.Moves.MoveAsync(site.Id, _camera.Key, new PtzOperation.Home(), chief, Ct)).IsSuccess.ShouldBeTrue();
        (await site.B.Moves.LetGoAsync(site.Id, _camera.Key, chief, Ct)).IsSuccess.ShouldBeTrue();
        (await site.B.Moves.GetStateAsync(site.Id, _camera.Key, Ct)).Value.ShouldBe(PtzState.Free);
        site.B.Camera.Calls.Count.ShouldBe(0);

        // On the node that has the lock: a record for each new holder and for each person that was kept from it.
        site.B.Harness.Audit.Records.ShouldBeEmpty();
        var records = site.A.Harness.Audit.Records.Where(r => r.Action.Value.StartsWith("video.", StringComparison.Ordinal)).ToList();
        records.Select(r => (r.Action.Value, r.Actor.DisplayName, r.Outcome)).ShouldBe(
            [("video.ptzTaken", "Alice", AuditOutcome.Success), ("video.ptzRefused", "Bob", AuditOutcome.Denied), ("video.ptzTaken", "Chief", AuditOutcome.Success)]);
        records[0].Actor.ShouldBe(alice.Actor);
        records[0].Objects.Single().Type.ShouldBe("registry.device");
        records[2].Details!.Value.GetProperty("from").GetString().ShouldBe("Alice");
    }

    [Fact]
    public async Task VID_U_082_A_move_for_a_node_that_lost_the_connection_is_not_done()
    {
        await using var site = await Site.StartAsync();
        PtzCaller alice = new(AuditActor.User(TestIds.Uuid(1), "Alice"), "Alice", 5, TestIds.Uuid(11), 1);

        site.B.Ownership.HeldElsewhere(site.Id, 6);
        (await site.B.Moves.MoveAsync(site.Id, _camera.Key, new PtzOperation.Home(), alice, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotRunning);
        site.A.Camera.Calls.ShouldBeEmpty();

        site.B.Ownership.HeldElsewhere(site.Id, 7);
        (await site.B.Moves.MoveAsync(site.Id, _camera.Key, new PtzOperation.ContinuousMove(1, 0, 0, TimeSpan.FromSeconds(1)), alice, Ct)).IsSuccess.ShouldBeTrue();
        site.A.Ownership.Lose(site.Id);
        site.A.Harness.Clock.Advance(TimeSpan.FromSeconds(5));
        site.A.Camera.Calls.Count.ShouldBe(1, "the limit in the connector stops it, not a node that no longer runs it");
        site.A.Harness.Manager.CameraState(site.Id, _camera.Key).ShouldBe(PtzState.Free);
    }

    [Fact]
    public async Task VID_U_093_What_was_done_is_reported_as_done_when_the_audit_trail_cannot_take_it()
    {
        await using var h = new ConnectionHarness();
        var executed = 0;
        h.Host.Configure = c => c.OnExecute = (_, _) =>
        {
            executed++;
            return ValueTask.FromResult(ConnectorCommandResult.Succeeded());
        };
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        PtzCaller alice = new(AuditActor.User(TestIds.Uuid(1), "Alice"), "Alice", 5, TestIds.Uuid(11), 1);
        PtzCaller bob = new(AuditActor.User(TestIds.Uuid(2), "Bob"), "Bob", 5, TestIds.Uuid(12), 1);
        var command = ConnectionRuntimeTests.Command("d1", h.Clock.GetUtcNow().AddSeconds(5));
        h.Audit.Fails = true;

        (await h.Manager.MoveCameraAsync(id, command, null, alice, Ct)).Value.Outcome.ShouldBe(CommandOutcome.Succeeded);
        (await h.Manager.MoveCameraAsync(id, command, null, bob, Ct)).Error.Code.Value.ShouldBe(PtzErrors.Locked);

        executed.ShouldBe(1);
        h.Logs.WithEventId(1910).Count().ShouldBe(2);
        h.Manager.CameraState(id, command.Target.Key).Name.ShouldBe("Alice");
    }

    [Fact]
    public async Task VID_U_083_No_other_way_moves_a_camera()
    {
        await using var site = await Site.StartAsync();

        await Should.ThrowAsync<InvalidOperationException>(async () => await site.A.Provider(site.Id).PtzAsync(_camera, new PtzOperation.Home(), Ct));
        site.A.Camera.Calls.ShouldBeEmpty();
    }

    /// <summary>Two nodes that share the connections, one with the camera.</summary>
    private sealed class Site : IAsyncDisposable
    {
        public Wire Wire { get; } = new();

        public required Node A { get; init; }

        public required Node B { get; init; }

        public ConnectionId Id { get; private set; }

        public static async Task<Site> StartAsync()
        {
            var repository = new InMemoryConnectionRepository();
            var site = new Site { A = new Node(repository), B = new Node(repository) };
            site.Id = await site.A.Harness.CreateAsync();
            foreach (var node in new[] { site.A, site.B })
            {
                node.Harness.Registry.AddDevice(node.Harness.Registry.AddServer(site.Id, "srv"), "cam-1");
                await node.StartAsync(site.Wire);
            }

            site.A.Ownership.Gain(site.Id, 7);
            site.B.Ownership.HeldElsewhere(site.Id, 7);
            await site.A.Harness.WaitForAsync(site.Id, ConnectionState.Connected);
            await Eventually.UntilAsync(() => site.Wire.Listeners.Count == 1, ct: Ct);
            return site;
        }

        public async ValueTask DisposeAsync()
        {
            await A.DisposeAsync();
            await B.DisposeAsync();
        }
    }

    private sealed class Node : IAsyncDisposable
    {
        private NodeVideoChannel? _channel;

        public Node(InMemoryConnectionRepository repository)
        {
            Harness = new ConnectionHarness { Repository = repository, Ownership = Ownership };
            Harness.Host.OtherFactory = () => Camera;
        }

        public TestWorkOwnership Ownership { get; } = new();

        public ConnectionHarness Harness { get; }

        public VideoChannelTests.CameraConnector Camera { get; } = new();

        public async Task StartAsync(Wire wire)
        {
            await Harness.Manager.ActivateAsync(Ct);
            _channel = new NodeVideoChannel(Harness.Manager, Ownership, wire, new Seal(), Harness.Clock, Harness.Loggers.CreateLogger<NodeVideoChannel>(), () => Pictures);
            await _channel.StartAsync(Ct);
        }

        public IVideoProvider Provider(ConnectionId id) => VideoCalls.Remote(async (call, ct) =>
        {
            var answer = await _channel!.CallAsync(id, call, ct);
            return answer.IsSuccess ? answer.Value : VideoCalls.Refuse(answer.Error);
        });

        public NodeVideoChannel Moves => _channel!;

        public Pictures Pictures { get; } = new();

        public async Task<Result<StreamSource>> LiveAsync(ConnectionId id) => await Provider(id).GetLiveSourceAsync(_camera, StreamProfile.Main, Ct);

        public async ValueTask DisposeAsync()
        {
            await _channel!.StopAsync(CancellationToken.None);
            _channel.Dispose();
            await Harness.DisposeAsync();
        }
    }

    /// <summary>What was stored on a node.</summary>
    private sealed class Pictures : IVideoPictures
    {
        public List<FileId> Files { get; } = [];

        public List<string> Notes { get; } = [];

        public List<byte[]> Bytes { get; } = [];

        public Task<Result<FileId>> StoreAsync(VideoMessage answer, JsonElement note, CancellationToken ct)
        {
            if (!VideoCalls.PictureOf(answer).TryGetValue(out var picture, out var error))
            {
                return Task.FromResult<Result<FileId>>(error);
            }

            Notes.Add(note.GetRawText());
            Bytes.Add(picture.Image.ToArray());
            Files.Add(FileId.New());
            return Task.FromResult<Result<FileId>>(Files[^1]);
        }
    }

    /// <summary>The way between the nodes, and what somebody sees there.</summary>
    private sealed class Wire : INodeCalls
    {
        public ConcurrentDictionary<Guid, Func<ReadOnlyMemory<byte>, Task<byte[]>>> Listeners { get; } = new();

        public ConcurrentQueue<byte[]> Messages { get; } = new();

        public Func<byte[], byte[]> Tamper { get; set; } = answer => answer;

        public bool Silent { get; set; }

        public bool StartFails { get; set; }

        public bool EndFails { get; set; }

        public Task<byte[]> AskAsync(ConnectionId id, byte[] question) => Listeners[id.Value](question);

        public async Task<Result<byte[]>> CallAsync(string topic, Guid key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
        {
            if (!Listeners.TryGetValue(key, out var listener))
            {
                return PipelineErrors.OperationNotTaken();
            }

            if (Silent)
            {
                return PipelineErrors.OperationNotConfirmed();
            }

            Messages.Enqueue(request.ToArray());
            var answer = await listener(request);
            Messages.Enqueue(answer);
            return Tamper(answer);
        }

        public Task<IAsyncDisposable> ListenAsync(string topic, Guid key, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct)
        {
            if (StartFails)
            {
                throw new IOException("no connection");
            }

            Listeners[key] = handler;
            return Task.FromResult<IAsyncDisposable>(new Subscription(() =>
            {
                if (EndFails)
                {
                    throw new IOException("the connection is gone");
                }

                Listeners.TryRemove(key, out _);
            }));
        }

        private sealed class Subscription(Action end) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                end();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>The key both nodes have.</summary>
    private sealed class Seal : INodeSeal
    {
        private static readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        byte[] INodeSeal.Seal(string name, ReadOnlySpan<byte> message)
        {
            using var aes = new AesGcm(_key, 16);
            var result = new byte[28 + message.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            aes.Encrypt(result.AsSpan(0, 12), message, result.AsSpan(28), result.AsSpan(12, 16), Encoding.UTF8.GetBytes(name));
            return result;
        }

        public Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedMessage)
        {
            if (sealedMessage.Length < 28)
            {
                return SecretsErrors.IntegrityFailed("test");
            }

            using var aes = new AesGcm(_key, 16);
            var message = new byte[sealedMessage.Length - 28];
            try
            {
                aes.Decrypt(sealedMessage[..12], sealedMessage[28..], sealedMessage[12..28], message, Encoding.UTF8.GetBytes(name));
                return SecretValue.Copy(message);
            }
            catch (AuthenticationTagMismatchException)
            {
                return SecretsErrors.IntegrityFailed("test");
            }
        }
    }
}
