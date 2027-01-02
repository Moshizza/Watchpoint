using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Pictures;
using Watchpoint.Video.Internal.Proxy;
using Watchpoint.Video.Internal.Ptz;
using Watchpoint.Video.Internal.Streams;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>The video of a node on stand-ins: go2rtc, the connector, rights, sessions and the audit log.</summary>
internal sealed class VideoHarness : IAsyncDisposable
{
    public const string Offer = "v=0\r\na=fingerprint:sha-256 AA:BB\r\na=ice-ufrag:abcd\r\na=ice-pwd:0123456789012345678901\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=recvonly\r\na=candidate:1 1 udp 1 192.0.2.7 5000 typ host\r\na=end-of-candidates\r\n";

    private readonly ILoggerFactory _loggers;

    public VideoHarness(VideoSettings? settings = null)
    {
        _loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        Settings = settings ?? new VideoSettings();
        Rights = new VideoRights(Grants, Time);
        Monitor = new GatewayMonitor(Go2rtc, Go2rtc, Go2rtc, Settings, Time, _loggers.CreateLogger<GatewayMonitor>());
        Tickets = new Tickets(Time);
        Broker = new StreamBroker(Cameras, Go2rtc, Monitor, Tickets, Settings, Time, _loggers.CreateLogger<StreamBroker>());
        Frames = new Frames(Broker, Go2rtc, Go2rtc, Time);
        var watch = new AccessWatch(Rights, Sessions, Cameras, Time);
        Viewers = new Viewers(Broker, Go2rtc, Monitor, Tickets, watch, Audit, Cameras, Names, Metrics, Time, _loggers.CreateLogger<Viewers>());
        Ptz = new PtzSessions(Rights, Cameras, Lock, Tickets, watch, Names, Metrics, Time);
        Service = new VideoService(Rights, Cameras, Broker, Tickets, Viewers, Ptz, Monitor, Frames, Sessions, new RefreshTokenOptions(TimeSpan.FromHours(12), default, default, default), Settings, Metrics, Time, "node-1");
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static DeviceId Camera { get; } = TestIds.Device(1);

    public static VideoRequester Alice { get; } = new(TestIds.User(1), SessionId.From(TestIds.Uuid(11)), ClientKind.Desktop, "10.0.0.1", "desk-1", ScriptedVideoProvider.T0.AddMinutes(10));

    public FakeTimeProvider Time { get; } = new(ScriptedVideoProvider.T0);

    public LogCollector Logs { get; } = new();

    public VideoSettings Settings { get; }

    public FakeGo2rtc Go2rtc { get; } = new();

    public FakeGrants Grants { get; } = new();

    public FakeSessions Sessions { get; } = new();

    public FakeAudit Audit { get; } = new();

    public FakeCameras Cameras { get; } = new();

    public FakeNames Names { get; } = new();

    public VideoMetrics Metrics { get; } = new();

    public VideoRights Rights { get; }

    public GatewayMonitor Monitor { get; }

    public Tickets Tickets { get; }

    public StreamBroker Broker { get; }

    public Frames Frames { get; }

    public Viewers Viewers { get; }

    public FakePtz Lock { get; } = new();

    public PtzSessions Ptz { get; }

    public VideoService Service { get; }

    /// <summary>A node whose gateway answers.</summary>
    public static async Task<VideoHarness> StartAsync(VideoSettings? settings = null)
    {
        var harness = new VideoHarness(settings);
        await harness.Monitor.CheckAsync(Ct);
        return harness;
    }

    public async Task<StreamTicket> TicketAsync(VideoRequester? who = null, StreamProfile profile = StreamProfile.Main) =>
        (await Service.RequestLiveAsync(Camera, profile, who ?? Alice, Ct)).Value;

    /// <summary>Opens a stream with a new ticket.</summary>
    public async Task<TestViewer> WatchAsync(VideoRequester? who = null, CancellationTokenSource? gone = null) => await OpenAsync(await TicketAsync(who), who, gone);

    /// <summary>Opens the stream of a ticket.</summary>
    public async Task<TestViewer> OpenAsync(StreamTicket ticket, VideoRequester? who = null, CancellationTokenSource? gone = null)
    {
        var grant = Viewers.Admit(ticket.Ticket, (who ?? Alice).Address).Value;
        var (near, far) = await SocketPair.CreateAsync();
        var before = Go2rtc.Signallings.Count;
        var served = Viewers.ServeAsync(grant, far, gone?.Token ?? CancellationToken.None);
        if (!Go2rtc.RefusesSignalling)
        {
            await Eventually.UntilAsync(() => Go2rtc.Signallings.Count > before, ct: Ct);
        }

        return new TestViewer(near, served, Go2rtc.Signallings.LastOrDefault());
    }

    /// <summary>
    /// Lets time pass and waits for what follows from it. For the end of a connection: time that goes on while both sides say goodbye also uses up the second
    /// they have for it, so another second passes only when nothing happened for half a real one (the watch may not have begun when the first passed).
    /// </summary>
    public async Task AdvanceAsync(TimeSpan by, Func<bool> condition)
    {
        Time.Advance(by);
        var waited = TimeProvider.System.GetTimestamp();
        await Eventually.UntilAsync(
            () =>
            {
                if (condition())
                {
                    return true;
                }

                if (TimeProvider.System.GetElapsedTime(waited) > TimeSpan.FromMilliseconds(500))
                {
                    waited = TimeProvider.System.GetTimestamp();
                    Time.Advance(TimeSpan.FromSeconds(1));
                }

                return false;
            },
            ct: Ct);
    }

    /// <summary>
    /// A connection goes on until a time, in steps: after each one the watch has asked again and has not ended it. The first ones are seconds, until the watch
    /// has begun.
    /// </summary>
    public async Task GoesOnAsync(Task end, DateTimeOffset until, TimeSpan step)
    {
        int Asked()
        {
            lock (Grants.Asked)
            {
                return Grants.Asked.Count;
            }
        }

        var asked = Asked();
        await PassingTime.StepUntilAsync(Time, TimeSpan.FromSeconds(1), () => Asked() > asked, "the watch begins", Ct);
        while (Time.GetUtcNow() < until)
        {
            asked = Asked();
            var left = until - Time.GetUtcNow();
            Time.Advance(left < step ? left : step);
            await Eventually.UntilAsync(() => end.IsCompleted || Asked() > asked, because: "the watch asks again", ct: Ct);
            end.IsCompleted.ShouldBeFalse($"it goes on at {Time.GetUtcNow():O}");
        }
    }

    /// <summary>Lets time pass in steps of a second until something is so.</summary>
    public Task AdvanceUntilAsync(Func<bool> condition) => Eventually.UntilAsync(
        () =>
        {
            if (condition())
            {
                return true;
            }

            Time.Advance(TimeSpan.FromSeconds(1));
            return false;
        },
        ct: Ct);

    public async ValueTask DisposeAsync()
    {
        await Broker.DisposeAsync();
        await Monitor.DisposeAsync();
        Go2rtc.Dispose();
        Frames.Dispose();
        Metrics.Dispose();
        _loggers.Dispose();
    }
}

/// <summary>A client with an open stream.</summary>
internal sealed class TestViewer(WebSocket socket, Task served, FakeSignalling? signalling)
{
    public Task Served => served;

    public FakeSignalling Gateway => signalling!;

    /// <summary>Gets what the client was told at the end.</summary>
    public string? Reason => socket.CloseStatusDescription;

    public WebSocketCloseStatus? Status => socket.CloseStatus;

    public Task SendAsync(string type, string value) => SendAsync(new SignalMessage(type, value).ToBytes());

    public Task SendAsync(byte[] message) => socket.SendAsync(message, WebSocketMessageType.Text, true, CancellationToken.None);

    public Task<byte[]?> ReadAsync() => SocketPair.ReadAsync(socket);

    public async Task<SignalMessage?> ReadMessageAsync() => await ReadAsync() is { } text ? SignalMessage.Read(text) : null;

    public Task CloseAsync() => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);

    /// <summary>Sends an offer and gets the answer.</summary>
    public async Task ConnectAsync()
    {
        await SendAsync(SignalMessage.Offer, VideoHarness.Offer);
        (await ReadMessageAsync()).ShouldBe(new SignalMessage(SignalMessage.Answer, "answer"));
    }
}

/// <summary>The lock of the cameras, as another node could answer.</summary>
internal sealed class FakePtz : IPtzChannel
{
    private readonly List<(PtzOperation Operation, PtzCaller Caller)> _moves = [];

    public static ConnectionId Connection { get; } = ConnectionId.From(TestIds.Uuid(77));

    public Error? Refusal { get; set; }

    public PtzState State { get; set; } = PtzState.Free;

    public ConcurrentQueue<Guid> Ended { get; } = new();

    public ConcurrentQueue<Guid> LetGo { get; } = new();

    public IReadOnlyList<(PtzOperation Operation, PtzCaller Caller)> Moves
    {
        get
        {
            lock (_moves)
            {
                return [.. _moves];
            }
        }
    }

    public Task<Result> MoveAsync(ConnectionId connection, DeviceKey camera, PtzOperation operation, PtzCaller caller, CancellationToken ct)
    {
        connection.ShouldBe(Connection);
        lock (_moves)
        {
            _moves.Add((operation, caller));
        }

        if (Refusal is { } no)
        {
            return Task.FromResult<Result>(no);
        }

        State = new PtzState(caller.Id, caller.Name, ScriptedVideoProvider.T0.AddSeconds(30));
        return Task.FromResult(Result.Success());
    }

    public Task<Result> EndAsync(ConnectionId connection, DeviceKey camera, Guid source, CancellationToken ct)
    {
        Ended.Enqueue(source);
        return Task.FromResult(Result.Success());
    }

    public Task<Result> LetGoAsync(ConnectionId connection, DeviceKey camera, PtzCaller caller, CancellationToken ct)
    {
        LetGo.Enqueue(caller.Id);
        State = PtzState.Free;
        return Task.FromResult(Result.Success());
    }

    public Task<Result<PtzState>> GetStateAsync(ConnectionId connection, DeviceKey camera, CancellationToken ct) => Task.FromResult<Result<PtzState>>(State);
}

internal sealed class FakeNames : IUserNames
{
    public string? Name { get; set; } = "Alice Martin";

    public string? NameOf(UserId? id) => id is null ? null : Name;
}

internal sealed class FakeCameras : ICameras
{
    public bool InUse { get; set; } = true;

    public bool IsInUse(DeviceId camera) => InUse;

    public ScriptedLive Provider { get; } = new();

    /// <summary>Gets or sets why there is no camera.</summary>
    public Error? Missing { get; set; }

    /// <summary>Gets the cameras of other connections.</summary>
    public ConcurrentDictionary<DeviceId, ConnectionId> Connections { get; } = new();

    public Result<CameraProvider> Find(DeviceId camera) =>
        Missing is { } missing ? missing : new CameraProvider(Connections.GetValueOrDefault(camera, FakePtz.Connection), new DeviceHandle(new("root", camera.ToString()), "video.camera", "1.0", new Dictionary<string, WpValue>(), []), Provider);

    public string Name { get; set; } = "Gate";

    public string? NameOf(DeviceId camera) => Name;

    public Error Shown(DeviceId camera, Error error) => error;
}

/// <summary>A provider whose live source can change.</summary>
internal sealed class ScriptedLive : ScriptedVideoProvider, IVideoProvider
{
    public StreamSource Source { get; set; } = new(new Uri("rtsp://10.0.0.5/live"), new StreamCredentials("viewer", Password), null, "h264", false);

    public DateTimeOffset? PlaybackEnds { get; set; }

    public RecordingTimeline? Timeline { get; set; }

    /// <summary>Gets or sets a value indicating whether the system gives pictures.</summary>
    public bool GivesPictures { get; set; } = true;

    async ValueTask<Result<VideoSnapshot>> IVideoProvider.GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct) =>
        GivesPictures ? await GetSnapshotAsync(camera, at, ct) : VideoProviderErrors.UnsupportedError("snapshot");

    /// <summary>Gets or sets what the system says of an export.</summary>
    public VideoExportStatus ExportStatus { get; set; } = new(VideoExportState.Running, 0.25);

    /// <summary>Gets or sets the finished file.</summary>
    public byte[] ExportFile { get; set; } = [.. Enumerable.Range(0, (2 * VideoExportStatus.MaxChunk) + 7).Select(i => (byte)i)];

    /// <summary>Gets or sets a value indicating whether an export can have a password.</summary>
    public bool ExportPassword { get; set; } = true;

    /// <summary>Gets or sets what a start waits for.</summary>
    public Task Starting { get; set; } = Task.CompletedTask;

    async ValueTask<Result<VideoCapabilities>> IVideoProvider.GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct) =>
        (await GetCapabilitiesAsync(camera, ct)).TryGetValue(out var can, out var error) ? can with { ExportPassword = ExportPassword } : error;

    async ValueTask<Result<VideoExportHandle>> IVideoProvider.StartExportAsync(VideoExportRequest request, CancellationToken ct)
    {
        await Starting.WaitAsync(ct);
        return await StartExportAsync(request, ct);
    }

    ValueTask<Result<VideoExportStatus>> IVideoProvider.GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct) =>
        ValueTask.FromResult<Result<VideoExportStatus>>(Refusal is { } refusal ? refusal : ExportStatus);

    ValueTask<Result<ReadOnlyMemory<byte>>> IVideoProvider.ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct)
    {
        Calls.Add($"read {offset}");
        return ValueTask.FromResult<Result<ReadOnlyMemory<byte>>>(Refusal is { } refusal ? refusal : (ReadOnlyMemory<byte>)ExportFile.AsMemory((int)offset, Math.Min(count, ExportFile.Length - (int)offset)));
    }

    async ValueTask<Result<StreamSource>> IVideoProvider.GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct) =>
        (await GetPlaybackSourceAsync(camera, start, speed, ct)).TryGetValue(out var source, out var error) ? source with { ExpiresAt = PlaybackEnds, Url = new Uri(source.Url, $"/play/{Calls.Count}") } : error;

    async ValueTask<Result<RecordingTimeline>> IVideoProvider.GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        Timeline is { } timeline ? timeline : await GetTimelineAsync(camera, from, until, ct);

    ValueTask<Result<StreamSource>> IVideoProvider.GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct)
    {
        Calls.Add($"live {profile}");
        return ValueTask.FromResult<Result<StreamSource>>(Refusal is { } refusal ? refusal : Source);
    }
}

/// <summary>Everybody may do everything, except what is in <see cref="Denied"/>.</summary>
internal sealed class FakeGrants : IRightsEvaluator
{
    public ConcurrentDictionary<string, string> Denied { get; } = new();

    /// <summary>Gets what one person may not do.</summary>
    public ConcurrentDictionary<UserId, string> DeniedFor { get; } = new();

    public GrantConstraints Limits { get; set; } = GrantConstraints.None;

    public List<(UserId User, string Permission, AuthorizationTarget Target, ClientKind? Client)> Asked { get; } = [];

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, ClientKind? client = null)
    {
        lock (Asked)
        {
            Asked.Add((user, permission.Value, target, client));
        }

        return DeniedFor.TryGetValue(user, out var none) && none == permission.Value ? new(false, GrantConstraints.None, "common.forbidden")
            : Denied.TryGetValue(permission.Value, out var code) ? new(false, GrantConstraints.None, code) : new(true, Limits, null);
    }

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();
}

internal sealed class FakeSessions : ISessionRegistry
{
    public ConcurrentDictionary<SessionId, bool> Revoked { get; } = new();

    public bool MayMissRevocations { get; set; }

    public bool IsRevoked(SessionId id) => Revoked.ContainsKey(id);

    public IReadOnlyList<Session> ListActive(SessionQuery query) => throw new NotSupportedException();

    /// <summary>Gets or sets when every session is over, whatever is done with it.</summary>
    public DateTimeOffset End { get; set; } = ScriptedVideoProvider.T0.AddDays(7);

    public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => Task.FromResult<Result<Session>>(new Session(
        id, VideoHarness.Alice.User, ClientKind.Desktop, "client", null, null, null, null, ScriptedVideoProvider.T0, ScriptedVideoProvider.T0, End, null, null));

    public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

    public void Touch(SessionId id) => throw new NotSupportedException();
}

internal sealed class FakeAudit : IAuditSink
{
    public ConcurrentQueue<AuditRecord> Records { get; } = new();

    /// <summary>Gets or sets a value indicating whether nothing can be written.</summary>
    public bool Fails { get; set; }

    /// <summary>Gets or sets what happens while a record is written.</summary>
    public Func<AuditRecord, Task>? Meanwhile { get; set; }

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Fails)
        {
            throw new IOException("no space left");
        }

        Records.Enqueue(record);
        return new ValueTask(Meanwhile?.Invoke(record) ?? Task.CompletedTask);
    }
}
