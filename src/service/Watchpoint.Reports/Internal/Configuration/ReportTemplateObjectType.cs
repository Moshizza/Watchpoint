using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;

namespace Watchpoint.Reports.Internal.Configuration;

/// <summary>The CFG object type <c>reports.template</c> (spec RPT §4): the templates of the site. The standard ones are not in it; a copy is made to change one.</summary>
internal sealed class ReportTemplateObjectType(TemplateStore store, TemplateValidator validator, DataSourceCatalogue catalogue, IConfigurationAuthorizer rights) : IConfigurableObjectType
{
    public const string TypeName = "reports.template";

    public string Type => TypeName;

    public string Module => ReportsDbContext.ModuleName;

    public bool SupportsSoftLock => true;

    public bool Tabular => false;

    public string? ImportMatchKey => "/key";

    public JsonElement? Schema => null;

    public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(access switch
    {
        ConfigAccess.View => ReportPermissions.ConfigView,
        ConfigAccess.Edit => ReportPermissions.ConfigEdit,
        _ => "config.publish",
    });

    public async Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => (await DocumentsAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Ref.Id == id);

    public async Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        [.. (await DocumentsAsync(ct).ConfigureAwait(false)).Where(d => ids.Contains(d.Ref.Id))];

    public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var document in (await DocumentsAsync(ct).ConfigureAwait(false)).Take(query?.Take ?? int.MaxValue))
        {
            yield return document;
        }
    }

    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        if (entry.Operation == EntryOperation.Delete)
        {
            return [];
        }

        if (Read(entry.Content) is not { } template)
        {
            return [Problem(ConfigurationErrors.EntryInvalid, null, "content_invalid")];
        }

        var problems = validator.Validate(template).Select(p => Problem(ReportErrors.TemplateInvalidCode, p.Path, p.Reason)).ToList();
        // Who edits or publishes it: only a person who may see the work of the operators makes a report of it.
        if (catalogue.ByPerson(template.Blocks).ToList() is { Count: > 0 } people
            && (draft.Actor is not { } actor || !await rights.IsAllowedAsync(actor, PermissionCode.FromTrusted(ReportPermissions.Operators), null, ct).ConfigureAwait(false)))
        {
            problems.AddRange(people.Select(path => Problem(ReportErrors.TemplateInvalidCode, path, "needs_operators")));
        }

        if (template.Key?.StartsWith(TemplateStore.StandardPrefix, StringComparison.Ordinal) == true)
        {
            problems.Add(Problem(ReportErrors.TemplateInvalidCode, "/key", "standard"));
        }
        else if (template.Key is { } key && await TakenAsync(entry.Ref.Id, key, draft, ct).ConfigureAwait(false))
        {
            problems.Add(Problem(ReportErrors.TemplateInvalidCode, "/key", "duplicate"));
        }

        return problems;
    }

    /// <summary>The locations a template names itself, not by a parameter.</summary>
    public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) =>
        Read(content) is { Blocks: { } blocks } ? 
            [.. Bindings(blocks).SelectMany(b => Named(b, ParameterKind.Scope, "registry.location").Concat(Named(b, ParameterKind.Devices, "registry.device"))).Distinct()] : [];

    public JsonElement Respell(JsonElement content) =>
        DocumentSpelling.Take(content, c => JsonSerializer.SerializeToElement(c.Deserialize(ReportJson.Template)!, ReportJson.Template));

    internal static ReportTemplate? Read(JsonElement? content)
    {
        try
        {
            return content?.Deserialize(ReportJson.Template);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static Problem Problem(string code, string? path, string reason)
    {
        var (word, name) = ReportErrors.Split(reason);
        return new(ProblemSeverity.Error, code, new Dictionary<string, object?> { ["path"] = path, ["reason"] = word, ["name"] = name }, null, path, []);
    }

    private static IEnumerable<DataBinding> Bindings(IReadOnlyList<ReportBlock?>? blocks) => (blocks ?? []).SelectMany(b => b switch
    {
        KpiBlock kpi => (kpi.Items ?? []).Select(i => i.Data),
        TableBlock table => [table.Data],
        ChartBlock chart => [chart.Data],
        GroupBlock group => Bindings(group.Blocks).Prepend(group.Data),
        _ => Enumerable.Empty<DataBinding>(),
    }).Where(b => b is not null);

    private IEnumerable<ConfigObjectRef> Named(DataBinding binding, ParameterKind kind, string type) => (catalogue.Find(binding.Source)?.Descriptor.Arguments ?? []).Where(a => a.Kind == kind)
        .SelectMany(a => binding.Arguments?.TryGetValue(a.Name, out var value) == true ? ParameterValues.Ids(value) ?? [] : []).Select(id => new ConfigObjectRef(type, id));

    private async Task<bool> TakenAsync(Guid id, string key, IDraftView draft, CancellationToken ct)
    {
        var changed = draft.Entries.Where(e => e.Ref.Type == TypeName).ToDictionary(e => e.Ref.Id);
        return changed.Values.Any(e => e.Ref.Id != id && e.Operation != EntryOperation.Delete && Read(e.Content)?.Key == key)
            || (await store.GetAsync(ct).ConfigureAwait(false)).TryGetValue(key, out var live) && live.Id is { } other && other != id && !changed.ContainsKey(other);
    }

    private async Task<IReadOnlyList<ConfigDocument>> DocumentsAsync(CancellationToken ct) =>
        [.. (await store.GetAsync(ct).ConfigureAwait(false)).Values.Where(t => t.Id is not null).OrderBy(t => t.Template.Key, StringComparer.Ordinal)
            .Select(t => new ConfigDocument(new ConfigObjectRef(TypeName, t.Id!.Value), t.Version, JsonSerializer.SerializeToElement(t.Template, ReportJson.Template)))];
}

/// <summary>Applies published templates in the publish transaction; the templates in memory are read again after the commit.</summary>
internal sealed class ReportConfigApplier(ReportTemplateObjectType type, IDbContextFactory<ReportsDbContext> factory, TemplateStore store) : IConfigApplier
{
    public string Module => ReportsDbContext.ModuleName;

    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var applied = new List<AppliedEntry>();
        foreach (var entry in entries)
        {
            var before = await type.LoadAsync(entry.Ref.Id, ct).ConfigureAwait(false);
            var row = await db.Templates.AsTracking().FirstOrDefaultAsync(t => t.Id == entry.Ref.Id, ct).ConfigureAwait(false);
            if (entry.Operation == EntryOperation.Delete)
            {
                if (row is not null)
                {
                    db.Templates.Remove(row);
                }
            }
            else if (ReportTemplateObjectType.Read(entry.Content) is { } template)
            {
                if (row is null)
                {
                    row = new TemplateRecord { Id = entry.Ref.Id };
                    db.Templates.Add(row);
                }

                (row.Key, row.Document) = (template.Key, JsonSerializer.Serialize(template, ReportJson.Template));
                row.RowVersion++;
            }
            else
            {
                return ReportErrors.TemplateInvalid(string.Empty, "content_invalid");
            }

            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, (before?.Version ?? 0) + 1, before?.Content, entry.Content));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return applied;
    }

    public async ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct) => await store.LoadAsync(ct).ConfigureAwait(false);

    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => await store.LoadAsync(ct).ConfigureAwait(false);
}
