using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>
/// Publishes the system events of the identity module (spec EVT §6, IDN §12): sign-ins, failures, lockouts, break-glass use and rights
/// changes. Identity payloads are string maps; the sink keeps the catalogue definition of a kind in step with the keys it sees and
/// drops empty values.
/// </summary>
internal sealed class IdentitySystemEventSink(ISystemEventCatalogue catalogue, ISystemEventPublisher publisher) : ISystemEventSink
{
    private static readonly string[] _personalKeys = ["login", "user", "userName", "remoteIp"];
    private readonly object _gate = new();

    public async ValueTask PublishAsync(IdentitySystemEvent systemEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(systemEvent);
        var payload = systemEvent.Payload.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => WpValue.String(p.Value!), StringComparer.Ordinal);
        Ensure(systemEvent, payload.Keys);
        await publisher.PublishAsync(systemEvent.Kind, payload, null, RecordOrigin.System, ct).ConfigureAwait(false);
    }

    private void Ensure(IdentitySystemEvent e, IEnumerable<string> keys)
    {
        lock (_gate)
        {
            var known = catalogue.Find(e.Kind) is { } d ? PropertyNames(d.Payload) : [];
            var all = known.Union(keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (catalogue.Find(e.Kind) is not null && all.Count == known.Count)
            {
                return;
            }

            var properties = all.ToDictionary(k => k, _ => new { type = "string" });
            var schema = new ParameterSchema(JsonSerializer.SerializeToElement(new { type = "object", properties }));
            var severity = e.Severity switch
            {
                IdentitySystemEventSeverity.Alarm => Severity.Fault,
                IdentitySystemEventSeverity.Warning => Severity.Warning,
                _ => Severity.Normal,
            };
            catalogue.Register(new SystemEventDefinition(e.Kind, severity, schema, $"events.{e.Kind}.title", [.. all.Intersect(_personalKeys, StringComparer.Ordinal)], DeviceBound: false)
            {
                SubjectFields = catalogue.Find(e.Kind)?.SubjectFields ?? [],
            });
        }
    }

    private static HashSet<string> PropertyNames(ParameterSchema schema) =>
        schema.RawElement.TryGetProperty("properties", out var p) ? [.. p.EnumerateObject().Select(o => o.Name)] : [];
}
