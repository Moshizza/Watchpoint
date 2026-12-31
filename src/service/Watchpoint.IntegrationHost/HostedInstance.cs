using System.Text.Json;
using Google.Protobuf;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Protobuf;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.IntegrationHost;

/// <summary>One connector instance in the host: its package lease, its context and the node's requests on it (IHO §5.2).</summary>
internal sealed class HostedInstance(string id, HostSession session) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private PackageContexts.Lease? _lease;
    private IConnector? _connector;
    private ConnectorScheduler? _scheduler;
    private RequestGate? _gate;
    private SecretRedaction _redaction = new([]);
    private HostInbound? _inbound;
    private HostStore? _store;
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _disposal;
    private int _calls;
    private long _traceUntilUs;

    public string Id { get; } = id;

    public HostDeviceMap Map { get; } = new();

    /// <summary>Gets a task that completes once the instance is disposed and every connector call of it has returned.</summary>
    public Task Ended => _ended.Task;

    /// <summary>Gets or sets whether a bounded end of this instance failed (T4.01g): it may go on running in this process.</summary>
    public bool Stuck { get; set; }

    /// <summary>Gets or sets whether the host is stopping this instance with its others (shutdown, restart, new session).</summary>
    public bool Leaving { get; set; }

    /// <summary>Gets the connection this instance runs (set first thing in <see cref="InitializeAsync"/>).</summary>
    public string? ConnectionId { get; private set; }

    /// <summary>Starts, prolongs or stops the protocol trace.</summary>
    /// <param name="untilUs">Until when it is on: microseconds in the node's clock, 0 = off.</param>
    public void SetProtocolTrace(long untilUs) => Volatile.Write(ref _traceUntilUs, untilUs);

    private bool IsTraceOn() =>
        Volatile.Read(ref _traceUntilUs) is > 0 and var until && until > WpValueProto.ToMicroseconds(session.Time.GetUtcNow() + session.NodeClockOffset);

    public Task<InitializeReply> InitializeAsync(Initialize init, CancellationToken ct)
    {
        ConnectionId = init.Info.Id;
        return CountedAsync(() => InitializeCoreAsync(init, ct));
    }

    public Task<Reply> ExecuteAsync(Request request, CancellationToken ct) => CountedAsync(() => ExecuteCoreAsync(request, ct));

    /// <summary>Gives the node the store writes kept while there was none (IHO §10), once their observations are confirmed.</summary>
    public Task PushStoreWritesAsync() => _store?.PushAsync() ?? Task.CompletedTask;

    /// <summary>Counts a connector call: the instance has not ended while one has not returned.</summary>
    private async Task<T> CountedAsync<T>(Func<Task<T>> call)
    {
        lock (_lock)
        {
            _calls++;
        }

        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _calls--;
                SignalEnded();
            }
        }
    }

    private void SignalEnded()
    {
        if (_calls == 0 && _disposal is { IsCompleted: true })
        {
            _ended.TrySetResult();
        }
    }

    private async Task<InitializeReply> InitializeCoreAsync(Initialize init, CancellationToken ct)
    {
        var info = init.Info.ToModel();

        SetProtocolTrace(init.ProtocolTraceUntilUs);

        // First: the instance is registered already, and device map updates sent after Initialize are applied to Map as
        // they come. Resetting after the package download (a remote host fetching it) dropped those that came meanwhile.
        Map.Reset(init.Devices.Select(d => d.ToModel()), init.DisabledDevices.Select(k => k.ToModel()));
        _connector = session.ConnectorFactory?.Invoke(init);
        if (_connector is null)
        {
            var (assembly, _) = ConnectorClass.Split(init.ConnectorClass);
            var folder = session.ResolvePackage is { } resolve ? await resolve(init, ct).ConfigureAwait(false) : init.PackageDir;
            var key = init.PackageSha256.Length > 0 ? $"{info.PackageId}@{info.PackageVersion}#{init.PackageSha256}" : $"{info.PackageId}@{info.PackageVersion}";
            _lease = session.Packages.Acquire(key, folder, assembly);
            _connector = ConnectorClass.Create(_lease.Context, init.ConnectorClass);
        }

        _redaction = new SecretRedaction([.. init.SecretFields]);
        var sink = new HostSink(Id, session.Observations);
        var scheduler = _scheduler = new ConnectorScheduler(sink, session.Time);
        _gate = new RequestGate(init.MaxConcurrency is > 0 and var max ? (int)max : 4);
        var health = new ConnectionHealthReporter((status, reason) =>
        {
            scheduler.SetConnected(status is Integration.Abstractions.Context.ConnectionStatus.Connected or Integration.Abstractions.Context.ConnectionStatus.Degraded);
            session.Send(new HostToNode { Health = new HealthReport { InstanceId = Id, Status = status.ToProto(), Reason = reason.ToProto() } });
        });
        var logging = new HostLoggerFactory(Id, info.PackageId, _redaction, IsTraceOn, session.Logs, session.Time);
        using var settings = JsonDocument.Parse(init.SettingsJson.Length == 0 ? "{}" : init.SettingsJson);
        var context = new ConnectorContext(
            info, settings.RootElement.Clone(), new HostSecrets(Id, session, _redaction), sink, Map, _store = new HostStore(Id, init.Info.Id, session), scheduler, _gate, health,
            new ConnectorHttp(init.AllowInsecureHttp), _inbound = new HostInbound(Id, session, init.Permissions.ToHashSet(StringComparer.Ordinal), init.InboundTcp, session.Loggers.CreateLogger("Watchpoint.Connector." + info.PackageId), session.Time,
                count => new HostMetrics(Id, session).SetGauge("inbound_tcp_refused", count)), new HostMetrics(Id, session), logging, session.Time, _stopping.Token);
        var result = await _connector.InitializeAsync(context, ct).ConfigureAwait(false);
        var features = ConnectorFeatures.Of(_connector);
        return new InitializeReply { Result = result.ToProto(), Features = { ConnectorFeatures.All.Where(features.Contains) } };
    }

    private async Task<Reply> ExecuteCoreAsync(Request request, CancellationToken ct)
    {
        if (_connector is not { } connector)
        {
            return Faults.Of(Faults.NotInitialized, Id, Model.FailureCategory.InvalidState);
        }

        switch (request.KindCase)
        {
            case Request.KindOneofCase.Start:
                await connector.StartAsync(ct).ConfigureAwait(false);
                return Ok();
            case Request.KindOneofCase.Stop:
                await connector.StopAsync(ct).ConfigureAwait(false);
                _scheduler?.Dispose();
                return Ok();
            case Request.KindOneofCase.Describe:
                return new Reply { Inventory = (await connector.DescribeAsync(ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.Test:
                return new Reply { Test = (await connector.TestAsync(ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.Execute when connector is ICommandExecutor executor:
                return new Reply { Command = (await executor.ExecuteAsync(request.Execute.ToModel(), ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.ExecuteBatch when connector is IBatchCommandExecutor batch:
                var results = await batch.ExecuteBatchAsync([.. request.ExecuteBatch.Commands.Select(c => c.ToModel())], ct).ConfigureAwait(false);
                return new Reply { Commands = new CommandResultList { Results = { results.Select(r => r.ToProto()) } } };
            case Request.KindOneofCase.Refresh when connector is IStateRefresh refresh:
                var devices = request.Refresh.Devices is { } list ? (IReadOnlyList<Model.DeviceHandle>)[.. list.Items.Select(d => d.ToModel())] : null;
                await refresh.RefreshAsync(new Model.RefreshScope(devices, request.Refresh.IncludeServers), ct).ConfigureAwait(false);
                return Ok();
            case Request.KindOneofCase.CatchUp when connector is IEventCatchUp catchUp:
                await catchUp.CatchUpAsync(ct).ConfigureAwait(false);
                return Ok();
            case Request.KindOneofCase.Diagnostics when connector is IDiagnostics diagnostics:
                var items = await diagnostics.GetDiagnosticsAsync(ct).ConfigureAwait(false);
                return new Reply { Diagnostics = new DiagnosticList { Items = { items.Select(i => i.ToProto()) } } };
            case Request.KindOneofCase.RunDiagnostic when connector is IDiagnostics diagnostics:
                using (var args = JsonDocument.Parse(request.RunDiagnostic.ArgsJson.Length == 0 ? "{}" : request.RunDiagnostic.ArgsJson))
                {
                    var run = await diagnostics.RunActionAsync(request.RunDiagnostic.ActionId, args.RootElement.Clone(), ct).ConfigureAwait(false);
                    return new Reply { DiagnosticRun = run.TryGetValue(out var message, out var error) ? new MessageResult { Message = message.ToProto() } : new MessageResult { Error = error.ToProto() } };
                }

            case Request.KindOneofCase.Discover when connector is IDiscovery discovery:
                return new Reply { Inventory = (await discovery.DiscoverAsync(new Progress<DiscoveryProgress>(), ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.Lookup when connector is ILookup lookup:
                var target = request.Lookup.Device?.ToModel();
                return new Reply { Lookup = (await lookup.LookupAsync(new LookupRequest(request.Lookup.Kind, request.Lookup.Reference, target), ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.GetTime when connector is ITimeSync time:
                return new Reply { Time = (await time.GetTimeAsync(ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.SetTimeUs when connector is ITimeSync time:
                return new Reply { Result = (await time.SetTimeAsync(WpValueProto.FromMicroseconds(request.SetTimeUs), ct).ConfigureAwait(false)).ToProto() };
            case Request.KindOneofCase.Video when connector is IVideoProvider video:
                var answer = await VideoCalls.ServeAsync(video, Map, new(request.Video.Json.Memory, request.Video.Data.Memory), ct).ConfigureAwait(false);
                return new Reply { Video = new() { Json = UnsafeByteOperations.UnsafeWrap(answer.Json), Data = UnsafeByteOperations.UnsafeWrap(answer.Data) } };
            default:
                return Faults.Of(Faults.NotImplemented, request.KindCase.ToString(), Model.FailureCategory.NotSupported);
        }

        static Reply Ok() => new() { Ok = new Empty() };
    }

    /// <summary>Masks the secrets this instance read and its secret field names in an exception's text.</summary>
    public string Mask(Exception ex) => _redaction.Mask(ex.GetType().FullName + ": " + ex.Message);

    /// <summary>Stops the connector (if running) within <paramref name="ct"/>, then disposes it (host shutting down or link lost).</summary>
    public async Task StopAndDisposeAsync(CancellationToken ct)
    {
        try
        {
            if (_connector is { } connector)
            {
                await CountedAsync(async () =>
                {
                    await connector.StopAsync(ct).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Best effort: the process is going away.
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Runs an inbound HTTP call the node forwarded (404 before the connector registered the route).</summary>
    public Task<InboundReply> HandleInboundAsync(InboundCall call, CancellationToken ct) =>
        _inbound is { } inbound ? CountedAsync(() => inbound.HandleAsync(call, ct)) : Task.FromResult(new InboundReply { Id = call.Id, StatusCode = 404 });

    /// <summary>Disposes the instance, once: every caller waits for the same disposal.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposal is null)
            {
                // On the pool: a connector that blocks before its first await must not hold the caller.
                _disposal = Task.Run(DisposeCoreAsync);
                _ = _disposal.ContinueWith(
                    _ =>
                    {
                        lock (_lock)
                        {
                            SignalEnded();
                        }
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            return new ValueTask(_disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _scheduler?.Dispose();
        try
        {
            if (_connector is { } connector)
            {
                await connector.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_inbound is { } inbound)
            {
                await inbound.DisposeAsync().ConfigureAwait(false);
            }

            _gate?.Dispose();
            _lease?.Dispose();
            _stopping.Dispose();
        }
    }
}
