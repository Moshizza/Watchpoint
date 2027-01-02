using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents.Library;

namespace Watchpoint.Integrations.Internal;

/// <summary>
/// Who installs and removes packages, and who starts and stops connections by hand, in the audit trail (spec AUD §4.1, IRT §4.6, §10). The act is done when it is
/// written here: it does not fail because the audit does, its entry waits.
/// </summary>
internal sealed class IntegrationAudit(TimeProvider time, ILogger<IntegrationAudit> logger, IAuditSink? sink = null, IAuditActors? actors = null) : IAuditQueueStatistics, IAsyncDisposable
{
    private readonly AuditOutbox _outbox = new(sink, time, ex => IntegrationLog.ActNotAudited(logger, ex), (action, lost) => IntegrationLog.ActsLost(logger, action, lost));

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _outbox.Read();

    /// <summary>Somebody uploaded a package, which the site has now or refused.</summary>
    public void Uploaded(UserId actor, Result<PackageInfo> result)
    {
        if (!result.TryGetValue(out var package, out var error))
        {
            // What is no package at all has no name but that of its file, which may say anything.
            Package("integrations.packageInstalled", actor, error.Args.GetValueOrDefault("package") as string, error.Args.GetValueOrDefault("version") as string, error.Code.Value);
            return;
        }

        var refused = package.State == PackageState.Invalid ? package.Problems.FirstOrDefault(p => p.Severity == ProblemSeverity.Error)?.Code.Value ?? IntegrationErrors.PackageUnreadable : null;
        Package("integrations.packageInstalled", actor, package.Id.Value, package.Version.ToString(), refused);
    }

    /// <summary>A package was found in the folder of this node, and is now that of the whole site. Who put it there is not known.</summary>
    public void Found(PackageId package, string version) => Package("integrations.packageInstalled", null, package.Value, version, null);

    /// <summary>Somebody removed a package from the site, or was refused.</summary>
    public void Removed(UserId actor, PackageId package, string version, Result result) =>
        Package("integrations.packageRemoved", actor, package.Value, version, result.IsSuccess ? null : result.Error.Code.Value);

    /// <summary>Somebody enabled, disabled or restarted a connection.</summary>
    public void Connection(string action, ConnectionId connection, UserId? actor, string origin) => Add(
        action, AuditOutcome.Success, action == "integrations.connectionDisabled" ? AuditSeverity.Sensitive : AuditSeverity.Normal,
        actor, origin, [new AuditObjectRef("connection", connection.Value)], null);

    public ValueTask DisposeAsync() => _outbox.DisposeAsync();

    private void Package(string action, UserId? actor, string? package, string? version, string? refused)
    {
        var details = new JsonObject { ["package"] = package, ["version"] = version, ["source"] = actor is null ? "folder" : "upload" };
        if (action == "integrations.packageRemoved")
        {
            details.Remove("source");
        }

        if (refused is not null)
        {
            details["code"] = refused;
        }

        Add(action, refused is null ? AuditOutcome.Success : AuditOutcome.Failure, AuditSeverity.Sensitive, actor, "integrations", [new AuditObjectRef("package", null)], details);
    }

    private void Add(string action, AuditOutcome outcome, AuditSeverity severity, UserId? actor, string origin, IReadOnlyList<AuditObjectRef> objects, JsonObject? details)
    {
        if (_outbox.IsActive)
        {
            _outbox.Add(new AuditRecord(new AuditAction(action), outcome, actor is { } user ? actors.Of(user.Value) : AuditActor.System(origin), objects, null,
                details is null ? null : JsonSerializer.SerializeToElement(details), severity, null, time.GetUtcNow()));
        }
    }
}
