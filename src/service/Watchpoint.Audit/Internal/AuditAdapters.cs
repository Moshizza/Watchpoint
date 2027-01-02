using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Audit.Internal;

/// <summary>
/// Replaces the identity module's log-only sink: its records go to the audit trail (callers do not change). What identity writes has happened already, so a sink
/// that fails does not fail the caller: the record waits in a queue until the sink takes it (spec AUD §5).
/// </summary>
internal sealed class IdentityAuditAdapter(IAuditSink sink, TimeProvider time, ILogger<IdentityAuditAdapter> logger, IAuditActors? actors = null)
    : IIdentityAuditSink, IAuditQueueStatistics, IAsyncDisposable
{
    private readonly AuditOutbox _later = new(sink, time, ex => AuditLog.IdentityWaits(logger, ex), (action, lost) => AuditLog.IdentityLost(logger, action, lost));

    public async ValueTask RecordAsync(IdentityAuditRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var actor = record.Actor is { } user ? actors.Of(user.Value) : AuditActor.System("identity");
        IReadOnlyList<AuditObjectRef> objects = record.Subject is { } subject ? [new AuditObjectRef("user", subject.Value)] : [];
        var details = record.Details.Count == 0 ? (JsonElement?)null : JsonSerializer.SerializeToElement(record.Details);
        var action = record.Action.Contains('.', StringComparison.Ordinal) ? record.Action : "identity." + record.Action;
        var audited = new AuditRecord(
            new AuditAction(action), (AuditOutcome)(int)record.Outcome, actor, objects, record.Reason, details, (AuditSeverity)(int)record.Severity, null, record.At, record.RecordId);
        try
        {
            await sink.WriteAsync(audited, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // whatever goes wrong there, the act is done and its record is tried again
        catch (Exception ex)
#pragma warning restore CA1031
        {
            AuditLog.IdentityWaits(logger, ex);
            _later.Add(audited);
        }
    }

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _later.Read();

    public ValueTask DisposeAsync() => _later.DisposeAsync();
}

/// <summary>Replaces the secrets module's log-only sink.</summary>
internal sealed class SecretsAuditAdapter(IAuditSink sink) : ISecretsAuditSink
{
    public void Record(SecretAuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var task = sink.WriteAsync(
            new AuditRecord(
                new AuditAction(record.Action), record.Denied ? AuditOutcome.Denied : AuditOutcome.Success, AuditActor.System(record.Module), [new AuditObjectRef("secret", record.SecretId.Value)], null,
                JsonSerializer.SerializeToElement(new { module = record.Module, entityId = record.EntityId, count = record.Count }),
                record.Denied ? AuditSeverity.Sensitive : AuditSeverity.Normal, null, record.At));
        if (!task.IsCompleted)
        {
            // The sink completes when the record is queued; the secrets vault cannot await here.
            _ = task.AsTask();
        }
    }
}

/// <summary>Who acts, with the client, the workstation and the address of the request that is being answered.</summary>
internal sealed class RequestAuditActors(IHttpContextAccessor requests, Func<IUserNames?> names) : IAuditActors
{
    public AuditActor User(Guid id)
    {
        var name = names()?.NameOf(UserId.From(id)) ?? id.ToString("D");
        if (requests.HttpContext is not { } http || http.Features.Get<ICurrentUser>() is not { } user || (user.IsAuthenticated && user.UserId.Value != id))
        {
            return AuditActor.User(id, name);
        }

        var ip = http.Connection.RemoteIpAddress;
        var address = (ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip)?.ToString();
        return user.IsAuthenticated
            ? AuditActor.User(id, name, Enum.Parse<AuditClientKind>(user.ClientKind.ToString()), user.WorkstationId ?? user.WorkstationName, address)
            : AuditActor.User(id, name, ipAddress: address);
    }
}

/// <summary>Records the configuration changes the API refused to a client that is not a desktop (spec API §5.3).</summary>
internal sealed class RefusedRequestAudit(IAuditSink sink, IUserNames? names = null) : IRefusedRequestAudit
{
    public ValueTask ConfigurationRefusedAsync(ICurrentUser user, string method, string route, string? remoteAddress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var actor = AuditActor.User(user.UserId.Value, names?.NameOf(user.UserId) ?? user.UserId.ToString(), Enum.Parse<AuditClientKind>(user.ClientKind.ToString()),
            user.WorkstationId ?? user.WorkstationName, remoteAddress);
        return sink.WriteAsync(
            new AuditRecord(
                new AuditAction("config.changeRefused"), AuditOutcome.Denied, actor, [], null, JsonSerializer.SerializeToElement(new { method, route }), AuditSeverity.Sensitive),
            ct);
    }
}
