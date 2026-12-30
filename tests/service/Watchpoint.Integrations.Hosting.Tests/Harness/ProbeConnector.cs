using System.Text.Json;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integrations.Hosting.Tests.Harness;

/// <summary>A connector the tests drive from inside the host: it exposes its (host-side) context and answers as told.</summary>
internal class ProbeConnector : IConnector
{
    private readonly TaskCompletionSource<IConnectorContext> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IConnectorContext? Context { get; private set; }

    public Task<IConnectorContext> Initialized => _initialized.Task;

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>Runs in StopAsync (e.g. reports what must reach the node before the stop reply).</summary>
    public Action<IConnectorContext>? OnStop { get; set; }

    public virtual ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        Context = context;
        _initialized.TrySetResult(context);
        return ValueTask.FromResult(Result.Success());
    }

    public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) =>
        ValueTask.FromResult(new ConnectionTestResult(true, null, null, new ServerIdentity("Probe", "1.0", null, new Dictionary<string, string>())));

    /// <summary>Runs in StartAsync (e.g. throws, as a connector that fails to start).</summary>
    public Action? OnStart { get; set; }

    public ValueTask StartAsync(CancellationToken ct)
    {
        StartCount++;
        OnStart?.Invoke();
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken ct)
    {
        StopCount++;
        if (Context is { } context)
        {
            OnStop?.Invoke(context);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) =>
        ValueTask.FromResult(new InventorySnapshot([new InventoryServerItem("srv", null, "vendor.test.server", "1.0.0", "Server", new Dictionary<string, WpValue>())], [], true));

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>A probe that executes commands: it waits as long as <see cref="CommandDelay"/>, observing cancellation.</summary>
internal sealed class CommandProbeConnector : ProbeConnector, ICommandExecutor, IStateRefresh
{
    public TimeSpan CommandDelay { get; set; }

    public TaskCompletionSource<bool> CommandCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<ConnectorCommand> CommandStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        CommandStarted.TrySetResult(command);
        try
        {
            await Task.Delay(CommandDelay, TimeProvider.System, ct);
            return ConnectorCommandResult.Succeeded();
        }
        catch (OperationCanceledException)
        {
            CommandCancelled.TrySetResult(true);
            throw;
        }
    }

    public ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct) => ValueTask.CompletedTask;
}

/// <summary>A node-side context whose sink answers flushes with chosen counts (S3 unknown devices).</summary>
internal sealed class CountingContext(TestConnectorContext inner) : IConnectorContext
{
    public CountingSink CountingSink { get; } = new(inner.Sink);

    public ConnectionInfo Connection => inner.Connection;

    public JsonElement Settings => inner.Settings;

    public ISecretAccessor Secrets => inner.Secrets;

    public IObservationSink Sink => SinkOverride ?? CountingSink;

    public IObservationSink? SinkOverride { get; set; }

    public IDeviceMap Devices => inner.Devices;

    public IConnectionStore Store => StoreOverride ?? inner.Store;

    public IConnectionStore? StoreOverride { get; set; }

    public IConnectorScheduler Scheduler => inner.Scheduler;

    public IRequestGate Gate => inner.Gate;

    public IConnectionHealth Health => inner.Health;

    public ISecureHttp Http => inner.Http;

    public IInboundEndpoints Inbound => inner.Inbound;

    public IConnectorMetrics Metrics => inner.Metrics;

    public Microsoft.Extensions.Logging.ILoggerFactory Logging => inner.Logging;

    public TimeProvider Time => inner.Time;

    public CancellationToken Stopping => inner.Stopping;

    public T GetSettings<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) => inner.GetSettings(typeInfo);
}

/// <summary>Records like the test sink and holds the events of one device, as the node's sink does while it is not imported.</summary>
internal sealed class HoldingSink(TestObservationSink inner, DeviceKey held) : IObservationSink, IHeldReportSink
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _total;

    public long HeldTotal => Interlocked.Read(ref _total);

    /// <summary>Gets the ids of the reports made with one.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<Guid> Ids { get; } = new();

    /// <summary>Gets or sets a value indicating whether the partition of the held device has no owner now, instead of a hold: a flush does not wait for it.</summary>
    public bool WaitsForOwner { get; init; }

    public bool IsOnItsWay(string serverNativeId, string? deviceNativeId) =>
        WaitsForOwner && !_settled.Task.IsCompleted && new DeviceKey(serverNativeId, deviceNativeId ?? string.Empty) == held;

    /// <summary>Gets what was counted as lost, one entry for each call.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<long> Lost { get; } = new();

    public void CountLost(long count) => Lost.Enqueue(count);

    /// <summary>The held device is imported, or its hold ended.</summary>
    public void Settle() => _settled.TrySetResult();

    /// <summary>The connection stops within the hold.</summary>
    public void Close() => _settled.TrySetCanceled();

    public void ReportAs(Guid id, Action report)
    {
        Ids.Enqueue(id);
        report();
    }

    public Task SettleAsync(string serverNativeId, string? deviceNativeId, CancellationToken ct) =>
        new DeviceKey(serverNativeId, deviceNativeId ?? string.Empty) == held ? _settled.Task : Task.CompletedTask;

    public void ReportProperty(DeviceKey device, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null) =>
        inner.ReportProperty(device, propertyPath, value, quality, sourceTime, unit, causedByCommand);

    public void ReportEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null, DateTimeOffset? sourceTime = null)
    {
        inner.ReportEvent(device, eventPath, payload, sourceTime);
        if (device == held && !WaitsForOwner)
        {
            Interlocked.Increment(ref _total);
        }
    }

    public void ReportDeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) =>
        inner.ReportDeviceHealth(device, connectivity, faults, reason);

    public void ReportServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) =>
        inner.ReportServerHealth(serverNativeId, connectivity, faults, reason);

    public void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null) =>
        inner.ReportServerProperty(serverNativeId, propertyPath, value, quality, sourceTime);

    public void ReportInventoryChanged(InventorySnapshot partialOrComplete) => inner.ReportInventoryChanged(partialOrComplete);

    public ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
}

/// <summary>Records like the test sink; a report on a device whose native id starts with <c>unknown</c> counts as an unknown device.</summary>
internal sealed class CountingSink(TestObservationSink inner) : IObservationSink
{
    private int _accepted;
    private int _unknown;

    public int Flushes { get; private set; }

    /// <summary>Gets or sets what a flush waits for: nothing is confirmed before.</summary>
    public Task Confirms { get; set; } = Task.CompletedTask;

    public void ReportProperty(DeviceKey device, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null)
    {
        Count(device);
        inner.ReportProperty(device, propertyPath, value, quality, sourceTime, unit, causedByCommand);
    }

    public void ReportEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null, DateTimeOffset? sourceTime = null)
    {
        Count(device);
        inner.ReportEvent(device, eventPath, payload, sourceTime);
    }

    public void ReportDeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) =>
        inner.ReportDeviceHealth(device, connectivity, faults, reason);

    public void ReportServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) =>
        inner.ReportServerHealth(serverNativeId, connectivity, faults, reason);

    public void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null) =>
        inner.ReportServerProperty(serverNativeId, propertyPath, value, quality, sourceTime);

    public void ReportInventoryChanged(InventorySnapshot partialOrComplete) => inner.ReportInventoryChanged(partialOrComplete);

    public async ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct)
    {
        Flushes++;
        await Confirms;
        return new SinkFlushResult(Interlocked.Exchange(ref _accepted, 0), 0, Interlocked.Exchange(ref _unknown, 0));
    }

    private void Count(DeviceKey device)
    {
        if (device.NativeId.StartsWith("unknown", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _unknown);
        }
        else
        {
            Interlocked.Increment(ref _accepted);
        }
    }
}

/// <summary>A node store with the IRT value limit (16 bytes here): beyond, it throws like <c>ConnectionStore</c>.</summary>
internal sealed class LimitedStore : IConnectionStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _values = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, byte[]> Values => _values;

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct) => ValueTask.FromResult(_values.GetValueOrDefault(key));

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        if (value.Length > 16)
        {
            throw new InvalidOperationException("irt.store.limit: what=value, limit=16");
        }

        _values[key] = value.ToArray();
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string key, CancellationToken ct)
    {
        _values.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }
}
