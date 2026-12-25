using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Tests;

/// <summary>The templates table in memory.</summary>
internal sealed class MemoryTemplates : IDbContextFactory<ReportsDbContext>, IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public MemoryTemplates()
    {
        _connection.Open();
        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public ReportsDbContext CreateDbContext() => new(new DbContextOptionsBuilder().UseSqlite(_connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
        new StorageContextInfo(ReportsDbContext.ModuleName, StorageNaming.TablePrefixes, TimeProvider.System));

    public void Add(Guid id, ReportTemplate template)
    {
        using var db = CreateDbContext();
        db.Templates.Add(new TemplateRecord { Id = id, Key = template.Key, Document = JsonSerializer.Serialize(template, ReportJson.Template), RowVersion = 1 });
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();
}
