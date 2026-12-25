using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Storage;

/// <summary>A template with where it comes from.</summary>
/// <param name="Id">The id; <see langword="null"/> for a standard one.</param>
/// <param name="Template">The template.</param>
/// <param name="Version">The version; 0 for a standard one.</param>
internal sealed record StoredTemplate(Guid? Id, ReportTemplate Template, long Version)
{
    public bool Standard => Id is null;
}

/// <summary>The standard templates and those of the site by key, in memory.</summary>
internal sealed class TemplateStore(IDbContextFactory<ReportsDbContext> factory) : IDisposable
{
    public const string StandardPrefix = "std.";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile FrozenDictionary<string, StoredTemplate>? _templates;

    public static IReadOnlyList<ReportTemplate> Standard { get; } = [.. Shipped()];

    public void Dispose() => _gate.Dispose();

    public async Task<IReadOnlyDictionary<string, StoredTemplate>> GetAsync(CancellationToken ct) => _templates ?? await LoadAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, StoredTemplate>> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var rows = await db.Templates.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            return _templates = Standard.Select(t => new StoredTemplate(null, t, 0))
                .Concat(rows.Select(r => new StoredTemplate(r.Id, JsonSerializer.Deserialize(r.Document, ReportJson.Template)!, r.RowVersion)))
                .ToFrozenDictionary(t => t.Template.Key, StringComparer.Ordinal);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IEnumerable<ReportTemplate> Shipped()
    {
        var assembly = typeof(TemplateStore).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Watchpoint.Reports.Standard.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            yield return JsonSerializer.Deserialize(stream, ReportJson.Template)!;
        }
    }
}
