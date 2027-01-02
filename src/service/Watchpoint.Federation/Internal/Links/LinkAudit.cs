using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Links;

/// <summary>
/// Who changed a link, in the audit (spec FED §4, AUD §4.1). It is written after the act: nothing cancels it, and an audit that fails does not fail the act, its
/// record waits in a queue until the audit takes it.
/// </summary>
internal sealed class LinkAudit(IAuditSink sink, IAuditActors? actors, TimeProvider time, ILogger<LinkAudit> logger) : IAuditQueueStatistics, IAsyncDisposable
{
    private readonly AuditOutbox _later = new(sink, time, ex => FederationLog.AuditWaits(logger, ex), (action, lost) => FederationLog.AuditLost(logger, action, lost));

    public AuditQueueBacklog Read() => _later.Read();

    public ValueTask DisposeAsync() => _later.DisposeAsync();

    /// <summary>A person did something with a link.</summary>
    public Task WriteAsync(string verb, FederationLink link, UserId actor) => WriteAsync(verb, link, actors.Of(actor.Value));

    /// <summary>The other site did.</summary>
    public Task WriteAsync(string verb, FederationLink link) => WriteAsync(verb, link, AuditActor.System("site:" + link.Peer?.Name));

    private async Task WriteAsync(string verb, FederationLink link, AuditActor actor)
    {
        var record = new AuditRecord(new AuditAction("federation." + verb), AuditOutcome.Success, actor, [new AuditObjectRef("federation.link", link.Id.Value)], null,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["name"] = link.Name,
                ["role"] = JsonNamingPolicy.CamelCase.ConvertName(link.Role.ToString()),
                ["peer"] = link.Peer?.Name,
                ["peerSite"] = link.Peer?.Site.Value,
                ["fingerprint"] = link.Peer?.CaFingerprint,
                ["addresses"] = link.Addresses,
            }), AuditSeverity.Sensitive, null, time.GetUtcNow());
        try
        {
            await sink.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever goes wrong there, the act is done and its record is tried again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FederationLog.AuditWaits(logger, ex);
            _later.Add(record);
        }
    }
}
