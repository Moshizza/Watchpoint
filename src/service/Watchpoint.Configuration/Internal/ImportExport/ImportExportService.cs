using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>Import and export of configuration (spec CFG §10): bundles (<see cref="BundleExporter"/>, <see cref="BundleImporter"/>) and tables (<see cref="TabularImporter"/>).</summary>
internal sealed class ImportExportService : IImportExportService
{
    private readonly BundleExporter _exporter;
    private readonly BundleImporter _importer;
    private readonly TabularImporter _tables;
    private readonly IConfigObjectTypeRegistry _types;
    private readonly IFileStore? _files;
    private readonly IFileTransfer? _transfer;

    public ImportExportService(
        DraftService drafts, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, TimeProvider time, ILogger<ImportExportService>? logger = null,
        IConfigAudit? audit = null, IFileStore? files = null, IFileTransfer? transfer = null)
    {
        _types = types;
        _files = files;
        _transfer = transfer;
        var log = (ILogger?)logger ?? NullLogger.Instance;
        _exporter = new BundleExporter(types, authorizer, time, audit, files);
        _importer = new BundleImporter(drafts, types, authorizer, log, audit);
        _tables = new TabularImporter(drafts, types, authorizer, log, audit);
    }

    public Task<Result<ConfigBundle>> ExportAsync(ExportRequest request, UserId actor, CancellationToken ct) => _exporter.ExportAsync(request, actor, ct);

    public Task<Result<ImportReport>> ImportAsync(ConfigBundle bundle, ImportRequest request, UserId actor, CancellationToken ct) => _importer.ImportAsync(bundle, request, actor, ct);

    public Task WritePackageAsync(ConfigBundle bundle, Stream target, CancellationToken ct) =>
        BundlePackage.WriteAsync(target, bundle, async (file, token) =>
            (await _files!.OpenAsync(FileId.From(file.Id), null, token).ConfigureAwait(false)).TryGetValue(out var content, out var gone)
                ? content.Stream : throw new IOException($"A file of the export is gone: {gone.Code.Value}."), ct);

    public async Task<Result<ImportReport>> ImportPackageAsync(FileId file, ImportRequest request, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);
        if (_files is null || _transfer is null || !(await _files.GetInfoAsync(file, ct).ConfigureAwait(false)).TryGetValue(out var info, out _)
            || info.Category.Code != BundlePackage.Category || info.CreatedBy != user.UserId)
        {
            return Error.NotFound(FileErrors.FileNotFound, ("id", file.ToString()));
        }

        if (!(await _files.OpenAsync(file, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out var gone))
        {
            return gone;
        }

        await using (content.ConfigureAwait(false))
        {
            if (!(await BundlePackage.OpenAsync(content.Stream, ct).ConfigureAwait(false)).TryGetValue(out var package, out var invalid))
            {
                return invalid;
            }

            await using (package.ConfigureAwait(false))
            {
                return await _importer.ImportAsync(package.Bundle, request, user.UserId, ct, new BundleFiles(package, user, _files, _transfer, _types, request.DryRun))
                    .ConfigureAwait(false);
            }
        }
    }

    public Task<Result<byte[]>> ExportTableAsync(string type, TableFormat format, string culture, UserId actor, CancellationToken ct) =>
        _tables.ExportAsync(type, format, culture, actor, ct);

    public Task<Result<TableImportResult>> ImportTableAsync(string type, TableFormat format, ReadOnlyMemory<byte> content, bool dryRun, UserId actor, CancellationToken ct) =>
        _tables.ImportAsync(type, format, content, dryRun, actor, ct);
}
