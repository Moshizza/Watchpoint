using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Results;
using ConnectorMessage = Watchpoint.Integration.Abstractions.Model.ConnectorMessage;
using FailureCategory = Watchpoint.Integration.Abstractions.Model.FailureCategory;
using Proto = Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>The node timeouts of host requests (IHO §5.2).</summary>
internal static class RequestTimeouts
{
    public static readonly TimeSpan Initialize = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Start = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Stop = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Describe = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Test = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan Refresh = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Dispose = TimeSpan.FromSeconds(20);

    /// <summary>Longer than the host's own budget to end an instance (10 s).</summary>
    public static readonly TimeSpan EndInstance = TimeSpan.FromSeconds(20);

    /// <summary>Longer than the node's own limit of a diagnostic action (90 s), which decides first.</summary>
    public static readonly TimeSpan RunDiagnostic = TimeSpan.FromSeconds(100);

    /// <summary>Longer than the node's own limit of a video call (15 s), which decides first.</summary>
    public static readonly TimeSpan Video = TimeSpan.FromSeconds(20);

    /// <summary>Margin after a command's deadline (cancellation is sent at the deadline).</summary>
    public static readonly TimeSpan CommandMargin = TimeSpan.FromSeconds(5);

    /// <summary>The timeout of a request kind; commands use their deadline (<see cref="CommandMargin"/>).</summary>
    public static TimeSpan Of(Request.KindOneofCase kind) => kind switch
    {
        Request.KindOneofCase.Initialize => Initialize,
        Request.KindOneofCase.Start => Start,
        Request.KindOneofCase.Stop => Stop,
        Request.KindOneofCase.Dispose => Dispose,
        Request.KindOneofCase.EndInstance => EndInstance,
        Request.KindOneofCase.Describe or Request.KindOneofCase.Discover => Describe,
        Request.KindOneofCase.Test => Test,
        Request.KindOneofCase.RunDiagnostic => RunDiagnostic,
        Request.KindOneofCase.Video => Video,
        _ => Refresh,
    };
}

/// <summary>
/// The node-side proxy of a connector running in an integration host (IHO §4): what IRT's connection runtime drives. It
/// forwards the connector calls as host requests, and serves the host's context traffic with the node services of the
/// context it was initialized with (sink, device map, store, secrets, health, metrics, logging).
/// </summary>
internal sealed partial class RemoteConnector(IsolatedConnectorSpec spec, IConnectorHost host, HostingOptions options, TimeProvider time, ILogger logger)
    : IConnector, ICommandExecutor, IBatchCommandExecutor, IStateRefresh, IEventCatchUp, IDiagnostics, IDiscovery, ILookup, ITimeSync, IReportedFeatures, IHostedInstance
{
    private IReadOnlySet<string> _features = new HashSet<string>(StringComparer.Ordinal);
    private NodeHostSession? _session;
    private IConnectorContext? _context;
    private int _disposed;
    private int _timeouts;
    private volatile bool _started;
    private volatile bool _hostUnreachable;
    private HealthReport? _lastHealth;
    private readonly Lock _traceLock = new();
    private long _traceUntilUs = ToTraceUs(spec.ProtocolTraceUntil);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, InboundRegistration> _routes = new(StringComparer.Ordinal);

    public event EventHandler<HostFaultedEventArgs>? HostFaulted;

    public event EventHandler<PredecessorCheckedEventArgs>? PredecessorChecked;

    public event EventHandler<HostRestartExpectedEventArgs>? HostRestartExpected;

    internal void OnHostRestartExpected(TimeSpan within) => HostRestartExpected?.Invoke(this, new HostRestartExpectedEventArgs(within));

    public bool IsHostUnreachable => _hostUnreachable;

    public string InstanceId { get; } = Guid.CreateVersion7().ToString("D");

    public IReadOnlySet<string> Features => _features;

    public IsolatedConnectorSpec Spec => spec;

    /// <summary>Gets the settings the connector was initialized with, as given to the host.</summary>
    internal string SettingsJson => _context?.Settings.GetRawText() ?? string.Empty;

    public async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        var session = _session = await host.GetSessionAsync(ct).ConfigureAwait(false);
        session.Register(this);
        host.Attach(this);
        context.Devices.Changed += OnDevicesChanged;
        var reply = await InitializeInstanceAsync(context, ct).ConfigureAwait(false);
        _features = reply.Initialized.Features.ToHashSet(StringComparer.Ordinal);
        return reply.Initialized.Result.ToModel();
    }

    public void SetProtocolTrace(DateTimeOffset? until)
    {
        lock (_traceLock)
        {
            var untilUs = ToTraceUs(until);
            if (_traceUntilUs != untilUs)
            {
                _traceUntilUs = untilUs;
                SendProtocolTrace();
            }
        }
    }

    /// <summary>Tells the host the trace's end (under the lock). Before a session exists, <see cref="InitializeRequest"/> carries it.</summary>
    private void SendProtocolTrace()
    {
        if (_session is { HasEnded: false } session)
        {
            session.Send(new NodeToHost { ProtocolTrace = new ProtocolTraceUpdate { InstanceId = InstanceId, UntilUs = _traceUntilUs } });
        }
    }

    private static long ToTraceUs(DateTimeOffset? until) => until is { } at ? WpValueProto.ToMicroseconds(at) : 0;

    private async Task<Reply> InitializeInstanceAsync(IConnectorContext context, CancellationToken ct)
    {
        var request = InitializeRequest(context);
        var sent = request.ProtocolTraceUntilUs;
        Reply reply;
        if (_session is { } session)
        {
            // What the host has not ended yet is settled first: nothing starts beside it unasked.
            if (await host.SettleAsync(this, session).ConfigureAwait(false))
            {
                PredecessorChecked?.Invoke(this, new PredecessorCheckedEventArgs(mayRun: false));
            }

            request.NodeEndsInstances = host.EndsInstances;
        }

        while (true)
        {
            reply = await CallAsync(new Request { Initialize = request.Clone() }, ct).ConfigureAwait(false);
            if (reply.Initialized.PredecessorInstanceId is not { Length: > 0 } predecessor || request.BesidePredecessor || _session is not { } current)
            {
                break;
            }

            var gone = await host.EndPredecessorAsync(this, predecessor, current).ConfigureAwait(false);
            request.BesidePredecessor = !gone;
            PredecessorChecked?.Invoke(this, new PredecessorCheckedEventArgs(mayRun: !gone));
        }

        lock (_traceLock)
        {
            // Changed while the instance was created: the host may have received the change before it knew the instance.
            if (_traceUntilUs != sent)
            {
                SendProtocolTrace();
            }
        }

        return reply;
    }

    private Initialize InitializeRequest(IConnectorContext context) =>
        new()
        {
            Info = context.Connection.ToProto(),
            PackageDir = spec.PackageDir,
            PackageSha256 = spec.PackageSha256,
            ConnectorClass = spec.ConnectorClass,
            SettingsJson = context.Settings.GetRawText(),
            SecretFields = { spec.SecretFields },
            Permissions = { spec.Permissions },
            MaxConcurrency = (uint)context.Gate.MaxConcurrency,
            AllowInsecureHttp = Flag(context.Settings, "allowInsecureHttp"),
            InboundTcp = Flag(context.Settings, "inboundTcp"),
            ProtocolTraceUntilUs = Interlocked.Read(ref _traceUntilUs),
            Devices = { context.Devices.All.Select(d => d.ToProto()) },
            DisabledDevices = { context.Devices.Disabled.Select(k => k.ToProto()) },
        };

    public async ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) =>
        (await CallAsync(new Request { Test = new Empty() }, ct).ConfigureAwait(false)).Test.ToModel();

    public async ValueTask StartAsync(CancellationToken ct)
    {
        await CallAsync(new Request { Start = new Empty() }, ct).ConfigureAwait(false);
        _started = true;
    }

    public async ValueTask StopAsync(CancellationToken ct)
    {
        _started = false;
        await CallAsync(new Request { Stop = new Empty() }, ct).ConfigureAwait(false);
    }

    public async ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) =>
        (await CallAsync(new Request { Describe = new Empty() }, ct).ConfigureAwait(false)).Inventory.ToModel();

    /// <summary>
    /// Runs a command; the host is asked to cancel it at its deadline. A link lost before the reply is a <see cref="FailureCategory.ConnectionDown"/>
    /// failure: the command may have run, the node never sends it again (CMD decides from what it observes).
    /// </summary>
    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            // The deadline is in the node's clock (the context's); one already past is cancelled at once.
            var untilDeadline = command.Deadline - (_context?.Time ?? time).GetUtcNow() is { Ticks: > 0 } d ? d : TimeSpan.Zero;
            var reply = await CallAsync(new Request { Execute = command.ToProto() }, ct, untilDeadline + RequestTimeouts.CommandMargin, untilDeadline).ConfigureAwait(false);
            return reply.Command.ToModel();
        }
        catch (HostLinkException ex)
        {
            return ConnectorCommandResult.Failed(ex.Failure, ConnectorMessage.Of("hostLink", ("code", ex.Code)));
        }
    }

    public async ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(IReadOnlyList<ConnectorCommand> commands, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var now = (_context?.Time ?? time).GetUtcNow();
        var deadline = commands.Count == 0 ? now : commands.Max(c => c.Deadline);
        try
        {
            var untilDeadline = deadline - now is { Ticks: > 0 } d ? d : TimeSpan.Zero;
            var reply = await CallAsync(new Request { ExecuteBatch = new CommandList { Commands = { commands.Select(c => c.ToProto()) } } }, ct,
                untilDeadline + RequestTimeouts.CommandMargin, untilDeadline).ConfigureAwait(false);
            return [.. reply.Commands.Results.Select(r => r.ToModel())];
        }
        catch (HostLinkException ex)
        {
            var failed = ConnectorCommandResult.Failed(ex.Failure, ConnectorMessage.Of("hostLink", ("code", ex.Code)));
            return [.. commands.Select(_ => failed)];
        }
    }

    public async ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var refresh = new Proto.Refresh { IncludeServers = scope.IncludeServers };
        if (scope.Devices is { } devices)
        {
            refresh.Devices = new DeviceHandleList { Items = { devices.Select(d => d.ToProto()) } };
        }

        await CallAsync(new Request { Refresh = refresh }, ct).ConfigureAwait(false);
    }

    public async ValueTask CatchUpAsync(CancellationToken ct) => await CallAsync(new Request { CatchUp = new Empty() }, ct).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Integration.Abstractions.Features.DiagnosticItem>> GetDiagnosticsAsync(CancellationToken ct) =>
        [.. (await CallAsync(new Request { Diagnostics = new Empty() }, ct).ConfigureAwait(false)).Diagnostics.Items.Select(i => i.ToModel())];

    public async ValueTask<Result<ConnectorMessage>> RunActionAsync(string actionId, JsonElement args, CancellationToken ct)
    {
        var reply = await CallAsync(new Request { RunDiagnostic = new RunDiagnostic { ActionId = actionId, ArgsJson = args.ValueKind == JsonValueKind.Undefined ? string.Empty : args.GetRawText() } }, ct)
            .ConfigureAwait(false);
        return reply.DiagnosticRun.BodyCase == MessageResult.BodyOneofCase.Error ? reply.DiagnosticRun.Error.ToError() : reply.DiagnosticRun.Message.ToModel()!;
    }

    public async ValueTask<InventorySnapshot> DiscoverAsync(IProgress<DiscoveryProgress> progress, CancellationToken ct) =>
        (await CallAsync(new Request { Discover = new Empty() }, ct).ConfigureAwait(false)).Inventory.ToModel();

    public async ValueTask<Integration.Abstractions.Features.LookupResult> LookupAsync(LookupRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lookup = new Lookup { Kind = request.Kind, Reference = request.Reference, Device = request.Device?.ToProto() };
        return (await CallAsync(new Request { Lookup = lookup }, ct).ConfigureAwait(false)).Lookup.ToModel();
    }

    public async ValueTask<TimeSyncStatus> GetTimeAsync(CancellationToken ct) =>
        (await CallAsync(new Request { GetTime = new Empty() }, ct).ConfigureAwait(false)).Time.ToModel();

    public async ValueTask<Result> SetTimeAsync(DateTimeOffset utc, CancellationToken ct) =>
        (await CallAsync(new Request { SetTimeUs = WpValueProto.ToMicroseconds(utc) }, ct).ConfigureAwait(false)).Result.ToModel();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_context is { } context)
        {
            context.Devices.Changed -= OnDevicesChanged;
        }

        host.Detach(this);
        DropRoutes();
        if (_session is { HasEnded: false } session)
        {
            try
            {
                await CallAsync(new Request { Dispose = new Empty() }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (HostLinkException)
            {
                // The host is gone, and the instance with it.
            }

            session.Unregister(this);
        }
    }

    public async Task<bool> AbandonAsync()
    {
        // A hung DisposeAsync went this way already in part: ending the process is still to do.
        var disposing = Interlocked.Exchange(ref _disposed, 1) == 1;
        if (!disposing && _context is { } context)
        {
            context.Devices.Changed -= OnDevicesChanged;
        }

        DropRoutes();
        var session = _session;
        session?.Unregister(this);
        var gone = await host.AbandonAsync(this, session).ConfigureAwait(false);
        if (!gone && !disposing && !host.EndsInstances && session is { HasEnded: false })
        {
            // A host that cannot say whether it ended (an older one) is only asked to dispose of it.
            _ = CallAsync(new Request { Dispose = new Empty() }, CancellationToken.None)
                .ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        return gone;
    }

    /// <summary>Hands an observation of the host to the node's sink.</summary>
    /// <param name="item">The observation.</param>
    /// <param name="replayed">An event replayed late from a remote host's buffer (<see cref="IReplayedEventSink"/>).</param>
    internal void OnObservation(Observation item, bool replayed = false)
    {
        if (_context?.Sink is not { } sink)
        {
            return;
        }

        if (IsUsableId(item.Id.Span, time.GetUtcNow()) && _session is { } session && sink is IHeldReportSink withId)
        {
            withId.ReportAs(BoundId(session.HostId, spec.ConnectionId, item.Id.Span), () => Report(sink, item, replayed));
        }
        else
        {
            Report(sink, item, replayed);
        }
    }

    /// <summary>
    /// How far the time in an id a host gave may be from the node's clock. The event journal finds a record by the time in its
    /// id, within 10 minutes of when the node received it (EVT §11a): an id of a host with a wrong clock, or of a row that
    /// waited long in the buffer, would hide the event. Half of that leaves time for a held report.
    /// </summary>
    internal static readonly TimeSpan IdTolerance = TimeSpan.FromMinutes(5);

    /// <summary>Whether an id a host gave can be used: 16 bytes whose UUID v7 time is close to <paramref name="now"/>.</summary>
    internal static bool IsUsableId(ReadOnlySpan<byte> given, DateTimeOffset now)
    {
        if (given.Length != 16)
        {
            return false;
        }

        var time = ((long)BinaryPrimitives.ReadUInt32BigEndian(given) << 16) | BinaryPrimitives.ReadUInt16BigEndian(given[4..]);
        return Math.Abs(time - now.ToUnixTimeMilliseconds()) <= (long)IdTolerance.TotalMilliseconds;
    }

    /// <summary>
    /// The observation id for an id a host gave: the same for every resend, but never the one of another host or connection. A
    /// host is not trusted across that border: the event log drops a record whose id it has, whoever sent it (IHO §10).
    /// </summary>
    internal static Guid BoundId(string hostId, Guid connection, ReadOnlySpan<byte> given)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(given);
        hash.AppendData(connection.ToByteArray(bigEndian: true));
        hash.AppendData(Encoding.UTF8.GetBytes(hostId));
        var id = hash.GetHashAndReset().AsSpan(0, 16);

        // Still a UUID v7: the time (48 bits) of the given one, then version and variant.
        given[..6].CopyTo(id);
        id[6] = (byte)((id[6] & 0x0F) | 0x70);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }

    private static void Report(IObservationSink sink, Observation item, bool replayed)
    {
        switch (item.BodyCase)
        {
            case Observation.BodyOneofCase.Property:
                var p = item.Property;
                sink.ReportProperty(p.Device.ToModel(), p.Path, p.Value.ToWpValue(), p.Quality.ToModel(), p.HasSourceTimeUs ? WpValueProto.FromMicroseconds(p.SourceTimeUs) : null,
                    p.HasUnit ? p.Unit : null, p.HasCausedByCommand && Guid.TryParse(p.CausedByCommand, out var command) ? command : null);
                break;
            case Observation.BodyOneofCase.Event:
                var e = item.Event;
                if (replayed && e.HasSourceTimeUs && sink is IReplayedEventSink late)
                {
                    late.ReportReplayedEvent(e.Device.ToModel(), e.Path, e.Payload.ToWpValues(), WpValueProto.FromMicroseconds(e.SourceTimeUs), e.HasKey ? e.Key : null);
                }
                else if (e.HasKey && e.HasSourceTimeUs)
                {
                    sink.ReportKeyedEvent(e.Device.ToModel(), e.Path, e.Key, WpValueProto.FromMicroseconds(e.SourceTimeUs), e.Payload.ToWpValues());
                }
                else
                {
                    sink.ReportEvent(e.Device.ToModel(), e.Path, e.Payload.ToWpValues(), e.HasSourceTimeUs ? WpValueProto.FromMicroseconds(e.SourceTimeUs) : null);
                }

                break;
            case Observation.BodyOneofCase.DeviceHealth:
                var d = item.DeviceHealth;
                sink.ReportDeviceHealth(d.Device.ToModel(), d.Connectivity.ToModel(), [.. d.Faults], d.HasReason ? d.Reason : null);
                break;
            case Observation.BodyOneofCase.ServerHealth:
                var s = item.ServerHealth;
                sink.ReportServerHealth(s.ServerNativeId, s.Connectivity.ToModel(), [.. s.Faults], s.HasReason ? s.Reason : null);
                break;
            case Observation.BodyOneofCase.ServerProperty:
                var sp = item.ServerProperty;
                sink.ReportServerProperty(sp.ServerNativeId, sp.Path, sp.Value.ToWpValue(), sp.Quality.ToModel(), sp.HasSourceTimeUs ? WpValueProto.FromMicroseconds(sp.SourceTimeUs) : null);
                break;
            case Observation.BodyOneofCase.InventoryChanged:
                sink.ReportInventoryChanged(item.InventoryChanged.ToModel());
                break;
        }
    }

    /// <summary>Gets the node sink's count of held reports (<see cref="IHeldReportSink.HeldTotal"/>); 0 for a sink that holds none.</summary>
    internal long HeldTotal => (_context?.Sink as IHeldReportSink)?.HeldTotal ?? 0;

    /// <summary>The host dropped reports of this instance (<see cref="IHeldReportSink.CountLost"/>).</summary>
    internal void OnReportsLost(long count) => (_context?.Sink as IHeldReportSink)?.CountLost(count);

    /// <summary>Whether reports of the target are still on their way to the event log (<see cref="IHeldReportSink.IsOnItsWay"/>).</summary>
    internal bool IsOnItsWay(string server, string? device) => _context?.Sink is IHeldReportSink sink && sink.IsOnItsWay(server, device);

    /// <summary>Completes when the node's sink holds no report of the target any more and what it delivered is durable.</summary>
    internal Task SettleAsync(string server, string? device) =>
        _context?.Sink is IHeldReportSink sink ? sink.SettleAsync(server, device, CancellationToken.None) : Task.CompletedTask;

    internal async Task<SinkFlushResult> FlushSinkAsync(CancellationToken ct) =>
        _context?.Sink is { } sink ? await sink.FlushAsync(ct).ConfigureAwait(false) : new SinkFlushResult(0, 0, 0);

    internal void OnHealth(HealthReport report)
    {
        _lastHealth = report;
        _context?.Health.Report(report.Status.ToModel(), report.Reason.ToModel());
    }

    internal void OnLog(LogEvent logEvent)
    {
        if (_context is not { } context)
        {
            return;
        }

        var level = (LogLevel)logEvent.Level;
        var connectorLogger = context.Logging.CreateLogger(logEvent.Category);
        if (connectorLogger.IsEnabled(level))
        {
            var exception = logEvent.Exception.Length == 0 ? null : new HostedConnectorException(logEvent.Exception);
            connectorLogger.Log(level, new EventId(logEvent.EventId, logEvent.EventName.Length == 0 ? null : logEvent.EventName), logEvent.Message, exception, static (s, _) => s);
        }
    }

    /// <summary>Logged as the connector's own, so a protocol trace shows its gap.</summary>
    internal void OnLogsDropped(ulong dropped) =>
        HostingLog.LogEventsDropped(_context?.Logging.CreateLogger("Host") ?? logger, spec.ConnectionId, (long)dropped);

    internal void OnMetric(Metric metric)
    {
        if (_context is not { } context)
        {
            return;
        }

        try
        {
            switch (metric.BodyCase)
            {
                case Metric.BodyOneofCase.Request:
                    context.Metrics.CountRequest(metric.Request.Operation, metric.Request.Success, TimeSpan.FromTicks(metric.Request.DurationTicks));
                    break;
                case Metric.BodyOneofCase.Gauge:
                    context.Metrics.SetGauge(metric.Gauge.Name, metric.Gauge.Value);
                    break;
            }
        }
        catch (ArgumentException)
        {
            // Checked in the host; a bad name here is ignored.
        }
    }

    /// <summary>Serves a store or secret request of the host with the node's services.</summary>
    internal async Task<ContextReply> AnswerContextAsync(ContextRequest request)
    {
        if (_context is not { } context)
        {
            return new ContextReply { Error = Error.Unavailable("iho.instance.not_initialized", ("instance", InstanceId)).ToProto() };
        }

        try
        {
            switch (request.KindCase)
            {
                case ContextRequest.KindOneofCase.StoreGet:
                    return Bytes(await context.Store.GetAsync(request.StoreGet, CancellationToken.None).ConfigureAwait(false));
                case ContextRequest.KindOneofCase.StoreSet:
                    await context.Store.SetAsync(request.StoreSet.Key, request.StoreSet.Value.Memory, CancellationToken.None).ConfigureAwait(false);
                    return new ContextReply { Ok = new Empty() };
                case ContextRequest.KindOneofCase.StoreDelete:
                    await context.Store.DeleteAsync(request.StoreDelete, CancellationToken.None).ConfigureAwait(false);
                    return new ContextReply { Ok = new Empty() };
                case ContextRequest.KindOneofCase.StoreReplace when context.Store is IConditionalStore store:
                    var replace = request.StoreReplace;
                    return await store.ReplaceAsync(replace.Key, replace.HasValue ? replace.Value.Memory : null, [.. replace.Known.Select(k => k.ToByteArray())], CancellationToken.None).ConfigureAwait(false)
                        ? new ContextReply { Ok = new Empty() }
                        : new ContextReply { Error = Error.Conflict(HostingErrors.StoreChanged, ("key", replace.Key)).ToProto() };
                case ContextRequest.KindOneofCase.SecretGet when !MayRead(spec, request.SecretGet):
                    HostingLog.SecretUndeclared(logger, spec.ConnectionId, request.SecretGet);
                    return new ContextReply { Error = Error.Forbidden(HostingErrors.SecretUndeclared, ("field", request.SecretGet)).ToProto() };
                case ContextRequest.KindOneofCase.SecretGet:
                    using (var secret = await context.Secrets.GetAsync(request.SecretGet, CancellationToken.None).ConfigureAwait(false))
                    {
                        return new ContextReply { Value = secret is null ? new OptionalBytes() : new OptionalBytes { Value = secret.UseBytes(ByteString.CopyFrom) } };
                    }

                case ContextRequest.KindOneofCase.InboundRegister:
                    return await RegisterInboundAsync(context, request.InboundRegister).ConfigureAwait(false);
                case ContextRequest.KindOneofCase.InboundUnregister:
                    if (_routes.TryRemove(request.InboundUnregister, out var route))
                    {
                        await route.DisposeAsync().ConfigureAwait(false);
                    }

                    return new ContextReply { Ok = new Empty() };
                default:
                    return new ContextReply { Error = Error.Unprocessable("iho.context.unknown", ("kind", request.KindCase.ToString())).ToProto() };
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Store limits (irt.store.limit: …) and bad keys: the code leads the message. A database that is away is an answer too: the
            // connector must not wait for one that never comes.
            var code = ex.Message.Split(':', 2)[0];
            return new ContextReply { Error = Error.Unprocessable(ErrorCodeOrDefault(code), ("detail", ex.Message)).ToProto() };
        }

        static ContextReply Bytes(byte[]? value) => new() { Value = value is null ? new OptionalBytes() : new OptionalBytes { Value = ByteString.CopyFrom(value) } };
    }

    /// <summary>
    /// Serves an inbound HTTP route for the instance (IHO §5.3): the node's inbound router authenticates each call (secrets stay
    /// on the node), then it is forwarded to the host, which has <see cref="HostingOptions.InboundTimeout"/> to answer (else 504).
    /// </summary>
    private async Task<ContextReply> RegisterInboundAsync(IConnectorContext context, InboundHttpRoute route)
    {
        InboundAuth? auth;
        try
        {
            auth = JsonSerializer.Deserialize<InboundAuth>(route.AuthJson);
        }
        catch (JsonException)
        {
            auth = null;
        }

        if (auth is null)
        {
            return new ContextReply { Error = Error.Unprocessable(HostingErrors.InboundRefused, ("path", route.Path), ("detail", "auth")).ToProto() };
        }

        if (_routes.ContainsKey(route.Path))
        {
            return new ContextReply { Error = Error.Conflict(HostingErrors.InboundPathInUse, ("path", route.Path)).ToProto() };
        }

        try
        {
            var path = route.Path;
            var registration = await context.Inbound.RegisterHttpAsync(path, auth, (request, ct) => ForwardInboundAsync(request, ct), CancellationToken.None)
                .ConfigureAwait(false);
            _routes[path] = registration;
            return new ContextReply { Address = registration.Address };
        }
        catch (InvalidOperationException)
        {
            return new ContextReply { Error = Error.Conflict(HostingErrors.InboundPathInUse, ("path", route.Path)).ToProto() };
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException)
        {
            return new ContextReply { Error = Error.Unprocessable(HostingErrors.InboundRefused, ("path", route.Path), ("detail", ex.Message)).ToProto() };
        }
    }

    private async ValueTask<InboundResponse> ForwardInboundAsync(InboundRequest request, CancellationToken ct)
    {
        if (_session is not { } session)
        {
            return new InboundResponse(503);
        }

        var call = new InboundCall
        {
            InstanceId = InstanceId,
            Path = request.Path,
            Method = request.Method,
            Query = request.Query,
            RemoteAddress = request.RemoteAddress.ToString(),
            Body = ByteString.CopyFrom(request.Body.Span),
        };
        foreach (var (name, values) in request.Headers)
        {
            call.Headers[name] = string.Join(", ", values);
        }

        try
        {
            return await session.CallInboundAsync(call, options.InboundTimeout, ct).ConfigureAwait(false) is { } reply
                ? new InboundResponse(reply.StatusCode, reply.Body.Memory, reply.ContentType.Length == 0 ? null : reply.ContentType)
                : new InboundResponse(504);
        }
        catch (HostLinkException)
        {
            return new InboundResponse(502);
        }
    }

    /// <summary>Releases the inbound routes served for the instance (its host process is gone; a new one registers them again).</summary>
    private void DropRoutes()
    {
        foreach (var path in _routes.Keys)
        {
            if (_routes.TryRemove(path, out var registration))
            {
                _ = registration.DisposeAsync().AsTask();
            }
        }
    }

    /// <summary>The link dropped: the connection is disconnected until the host is restarted and the instance initialized again in it.</summary>
    internal void OnLinkLost()
    {
        DropRoutes();
        _context?.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected, ConnectorMessage.Of("hostRestarted", ("host", host.Id)));
    }

    /// <summary>
    /// A remote host's link dropped (IHO §10): the instance goes on running there and its session may be resumed, but the node
    /// cannot reach it meanwhile, so the connection shows disconnected (<c>hostUnreachable</c>).
    /// </summary>
    internal void OnHostUnreachable()
    {
        _hostUnreachable = true;
        _context?.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected, ConnectorMessage.Of("hostUnreachable", ("host", host.Id)));
    }

    /// <summary>The remote host's session was resumed: the connection's health is again the last one the host reported.</summary>
    internal void OnHostReachable()
    {
        _hostUnreachable = false;
        if (_lastHealth is { } last)
        {
            _context?.Health.Report(last.Status.ToModel(), last.Reason.ToModel());
        }
    }

    /// <summary>The host came back after a failure: the instance is initialized (and started, if it ran) again in the new process.</summary>
    internal void OnHostRestarted(NodeHostSession session) => _ = ReinitializeAsync(session);

    /// <summary>The host cannot run the instance (crash loop, disabled): the runtime shows the connection faulted until the host comes back.</summary>
    internal void OnHostFaulted(string code = "irt.host.crash_loop", bool relaunch = false) => HostFaulted?.Invoke(this, new HostFaultedEventArgs(code, relaunch));

    private async Task ReinitializeAsync(NodeHostSession session)
    {
        if (Volatile.Read(ref _disposed) == 1 || _context is not { } context || ReferenceEquals(session, _session))
        {
            return;
        }

        _session = session;
        _hostUnreachable = false;
        session.Register(this);
        Interlocked.Exchange(ref _timeouts, 0);
        try
        {
            var reply = await InitializeInstanceAsync(context, CancellationToken.None).ConfigureAwait(false);
            if (reply.Initialized.Result.ToModel() is { IsSuccess: false } refused)
            {
                context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected,
                    ConnectorMessage.Of("hostRestartRefused", ("code", refused.Error.Code.Value)));
                return;
            }

            if (_started)
            {
                await CallAsync(new Request { Start = new Empty() }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HostLinkException or OperationCanceledException)
        {
            // The host failed again: the next restart tries again.
        }
        finally
        {
            // Disposed meanwhile (the connection moves to its backup just as this host is back): that Dispose may have gone to the
            // old session, or before this Initialize. Without this one the instance would run here next to its successor.
            if (Volatile.Read(ref _disposed) == 1 && !session.HasEnded)
            {
                await DisposeAgainAsync(session).ConfigureAwait(false);
            }
        }
    }

    private async Task DisposeAgainAsync(NodeHostSession session)
    {
        try
        {
            await session.RequestAsync(new Request { InstanceId = InstanceId, Dispose = new Empty() }, RequestTimeouts.Dispose, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (HostLinkException)
        {
            // Already disposed of there, or the host is gone and the instance with it.
        }

        session.Unregister(this);
    }

    private static bool MayRead(IsolatedConnectorSpec spec, string field) => spec.SecretFields.Contains(field, StringComparer.Ordinal)
        || spec.SecretPatterns.Any(p => field.Length > p.Length + 1 && field[p.Length] == ':' && field.StartsWith(p, StringComparison.Ordinal));

    private static string ErrorCodeOrDefault(string code) =>
        Kernel.Ids.ErrorCode.Parse(code).IsSuccess ? code : "iho.context.failed";

    private static bool Flag(JsonElement settings, string name) =>
        settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    private async Task<Reply> CallAsync(Request request, CancellationToken ct, TimeSpan? timeout = null, TimeSpan? cancelAt = null)
    {
        var session = _session ?? throw new InvalidOperationException("The connector is not initialized.");
        request.InstanceId = InstanceId;
        Reply reply;
        try
        {
            reply = await session.RequestAsync(request, timeout ?? RequestTimeouts.Of(request.KindCase), cancelAt, ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _timeouts, 0);
        }
        catch (HostLinkException ex) when (ex.Code == HostingErrors.LinkTimeout)
        {
            // A connector thread that hangs is not seen by the host's heartbeat (ADR-003): repeated timeouts, or a stop that
            // does not return, kill the host.
            if (Interlocked.Increment(ref _timeouts) >= options.HungAfterTimeouts || request.KindCase == Request.KindOneofCase.Stop)
            {
                host.ReportHung($"connection {spec.ConnectionId}: {request.KindCase} timed out");
            }

            throw;
        }

        if (reply.BodyCase == Reply.BodyOneofCase.Fault)
        {
            ct.ThrowIfCancellationRequested();
            if (reply.Fault.Code == "iho.request.cancelled")
            {
                throw new OperationCanceledException(reply.Fault.Detail);
            }

            var fault = new HostLinkException(reply.Fault.Code, reply.Fault.Failure.ToModel() ?? FailureCategory.InternalError, reply.Fault.Detail);
            if (reply.Fault.ExceptionType.Length > 0)
            {
                fault.Data[HostingErrors.ConnectorExceptionTypeKey] = reply.Fault.ExceptionType;
            }

            throw fault;
        }

        return reply;
    }

    private void OnDevicesChanged(object? sender, DeviceMapChangedEventArgs e)
    {
        if (_session is { HasEnded: false } session)
        {
            session.Send(new NodeToHost
            {
                DeviceMap = new DeviceMapUpdate
                {
                    InstanceId = InstanceId,
                    Added = { e.Added.Select(d => d.ToProto()) },
                    Updated = { e.Updated.Select(d => d.ToProto()) },
                    Removed = { e.Removed.Select(k => k.ToProto()) },
                    Disabled = { _context!.Devices.Disabled.Select(k => k.ToProto()) },
                },
            });
        }
    }
}

/// <summary>An exception of a connector in a host, as logged there: its type and masked message.</summary>
internal sealed class HostedConnectorException : Exception
{
    public HostedConnectorException(string message)
        : base(message)
    {
    }

    public HostedConnectorException()
    {
    }

    public HostedConnectorException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
