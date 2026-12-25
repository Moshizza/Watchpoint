using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;

namespace Watchpoint.Reports.Internal;

/// <summary>The audit trail of reports (spec RPT §6.1).</summary>
internal sealed class ReportAudit(ReportExecutor executor, IAuditSink audit, IUserNames users)
{
    /// <summary>Records who saw what about named people or the audit trail, before it is shown: without the record there is no report.</summary>
    public async Task WriteAsync(StoredTemplate template, ReportData data, ICurrentUser reader, CancellationToken ct)
    {
        if (executor.SensitiveSources(template.Template) is not { Count: > 0 } sources)
        {
            return;
        }

        var details = JsonSerializer.SerializeToElement(new ReportRunDetails(template.Template.Key, sources, data.Range?.From, data.Range?.To), ReportJson.Default.ReportRunDetails);
        await audit.WriteAsync(new AuditRecord(new AuditAction("reports.run"), AuditOutcome.Success,
            AuditActor.User(reader.UserId.Value, users.NameOf(reader.UserId) ?? reader.UserId.Value.ToString("D")),
            [new AuditObjectRef("reports.template", template.Id, template.Template.Name.Default)], null, details, AuditSeverity.Sensitive), ct).ConfigureAwait(false);
    }
}

/// <summary>What the audit trail keeps of a run.</summary>
internal sealed record ReportRunDetails(string Template, IReadOnlyList<string> Sources, DateTimeOffset? From, DateTimeOffset? To);
