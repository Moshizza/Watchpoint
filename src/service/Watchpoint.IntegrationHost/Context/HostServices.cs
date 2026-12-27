using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;

namespace Watchpoint.IntegrationHost.Context;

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
