using Watchpoint.Audit.Contracts;

namespace Watchpoint.Cluster.Tests.Support;

/// <summary>Keeps what is audited.</summary>
internal sealed class ListAudit(List<AuditRecord> records) : IAuditSink
{
    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        records.Add(record);
        return ValueTask.CompletedTask;
    }
}
