using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>Import and export of configuration (spec CFG §10): bundles (<see cref="BundleExporter"/>, <see cref="BundleImporter"/>) and tables (<see cref="TabularImporter"/>).</summary>
internal sealed class ImportExportService : IImportExportService
{
    private readonly BundleExporter _exporter;
    private readonly BundleImporter _importer;
    private readonly TabularImporter _tables;

    public ImportExportService(
        DraftService drafts, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, TimeProvider time, ILogger<ImportExportService>? logger = null,
        IConfigAudit? audit = null)
    {
        var log = (ILogger?)logger ?? NullLogger.Instance;
        _exporter = new BundleExporter(types, authorizer, time, audit);
        _importer = new BundleImporter(drafts, types, authorizer, log, audit);
        _tables = new TabularImporter(drafts, types, authorizer, log, audit);
    }

    public Task<Result<ConfigBundle>> ExportAsync(ExportRequest request, UserId actor, CancellationToken ct) => _exporter.ExportAsync(request, actor, ct);

    public Task<Result<ImportReport>> ImportAsync(ConfigBundle bundle, ImportRequest request, UserId actor, CancellationToken ct) => _importer.ImportAsync(bundle, request, actor, ct);

    public Task<Result<byte[]>> ExportTableAsync(string type, TableFormat format, string culture, UserId actor, CancellationToken ct) =>
        _tables.ExportAsync(type, format, culture, actor, ct);

    public Task<Result<TableImportResult>> ImportTableAsync(string type, TableFormat format, ReadOnlyMemory<byte> content, bool dryRun, UserId actor, CancellationToken ct) =>
        _tables.ImportAsync(type, format, content, dryRun, actor, ct);
}
