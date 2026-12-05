using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>The connection store, held by the node (authoritative, replicated): every call is a context request (IHO §5.3).</summary>
internal sealed class HostStore(string instance, HostSession session) : IConnectionStore
{
    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct)
    {
        var reply = await CallAsync(new ContextRequest { StoreGet = key }, ct).ConfigureAwait(false);
        return reply.Value is { HasValue: true } value ? value.Value.ToByteArray() : null;
    }

    public async ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) =>
        await CallAsync(new ContextRequest { StoreSet = new StoreSet { Key = key, Value = Google.Protobuf.ByteString.CopyFrom(value.Span) } }, ct).ConfigureAwait(false);

    public async ValueTask DeleteAsync(string key, CancellationToken ct) =>
        await CallAsync(new ContextRequest { StoreDelete = key }, ct).ConfigureAwait(false);

    private async Task<ContextReply> CallAsync(ContextRequest request, CancellationToken ct)
    {
        request.InstanceId = instance;
        var reply = await session.CallContextAsync(request, ct).ConfigureAwait(false);
        return reply.Error is { } error ? throw new InvalidOperationException(error.Code + ": " + string.Join(", ", error.Args?.Entries.Select(a => $"{a.Key}={a.Value}") ?? [])) : reply;
    }
}

/// <summary>
/// Secrets, asked of the node one at a time (IHO §5.3): the node refuses fields the connection does not declare. The reply's
/// buffer is zeroed once the value is copied into the <see cref="ConnectorSecret"/> (which zeroes its own copy on dispose).
/// </summary>
internal sealed class HostSecrets(string instance, HostSession session, SecretRedaction redaction) : ISecretAccessor
{
    public async ValueTask<ConnectorSecret?> GetAsync(string fieldId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(fieldId);
        var reply = await session.CallContextAsync(new ContextRequest { InstanceId = instance, SecretGet = fieldId }, ct).ConfigureAwait(false);
        if (reply.Error is { } error)
        {
            // Undeclared field (iho.secret.undeclared) or no such instance: never a value.
            throw new UnauthorizedAccessException($"{error.Code}: secret field '{fieldId}' is not available to this connector.");
        }

        if (reply.Value is not { HasValue: true } value)
        {
            return null;
        }

        var secret = new ConnectorSecret(value.Value.Span);
        Zero(value.Value);
        secret.UseAsString(text =>
        {
            redaction.Remember(text);
            return 0;
        });
        return secret;
    }

    /// <summary>Clears the bytes of a received buffer (protobuf byte strings are immutable only by contract).</summary>
    public static void Zero(Google.Protobuf.ByteString bytes) => MemoryMarshal.AsMemory(bytes.Memory).Span.Clear();
}

/// <summary>Request counters and gauges, streamed to the node, which records them with its connection and package tags.</summary>
internal sealed partial class HostMetrics(string instance, HostSession session) : IConnectorMetrics
{
    public void CountRequest(string operation, bool success, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        Send(new Metric { Request = new RequestMetric { Operation = operation, Success = success, DurationTicks = duration.Ticks } });
    }

    public void SetGauge(string name, double value)
    {
        if (!GaugeName().IsMatch(name))
        {
            throw new ArgumentException($"Gauge name '{name}' does not match ^[a-z][a-z0-9_]{{1,40}}$.", nameof(name));
        }

        Send(new Metric { Gauge = new GaugeMetric { Name = name, Value = value } });
    }

    private void Send(Metric metric)
    {
        metric.InstanceId = instance;
        session.Send(new HostToNode { Metrics = new MetricBatch { Items = { metric } } });
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{1,40}$")]
    private static partial Regex GaugeName();
}

/// <summary>Inbound endpoints in an isolated host arrive with T4.01c (HTTP forwarded by the node, TCP/UDP listeners in the host).</summary>
internal sealed class HostInbound : IInboundEndpoints
{
    public ValueTask<InboundRegistration> RegisterHttpAsync(string path, InboundAuth auth, Func<InboundRequest, CancellationToken, ValueTask<InboundResponse>> handler, CancellationToken ct) =>
        throw NotYet();

    public ValueTask<InboundRegistration> RegisterTcpAsync(int port, IPAddress bindAddress, Func<Stream, CancellationToken, ValueTask> handler, CancellationToken ct) =>
        throw NotYet();

    public ValueTask<InboundRegistration> RegisterUdpAsync(int port, IPAddress bindAddress, string? shareKey, Func<UdpDatagram, CancellationToken, ValueTask> handler, CancellationToken ct) =>
        throw NotYet();

    private static NotSupportedException NotYet() => new("Inbound endpoints are not available in isolated integration hosts yet; run the connection in-process.");
}
