using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>
/// Builds diagnostic bundles (spec HLT §8): a preview of the files first (HLT-U-024), then, once the same administrator
/// confirms, a zip of a manifest and the redacted files (HLT-U-025, HLT-U-026), kept 7 days and audited (HLT-U-027).
/// </summary>
internal sealed class DiagnosticBundleBuilder(
    IEnumerable<IDiagnosticPartSource> sources,
    IDiagnosticBundleStore store,
    IAuditSink audit,
    Func<DiagnosticContext> context,
    TimeProvider time,
    ILogger<DiagnosticBundleBuilder> logger)
{
    /// <summary>The largest bundle (estimated, before compression).</summary>
    public const long MaxBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>How long a built bundle is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// <summary>How long a preview waits for its confirmation.</summary>
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Dictionary<string, IDiagnosticPartSource> _sources = sources.ToDictionary(s => s.Part, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

    /// <summary>Lists the files of a bundle without building it (step 1).</summary>
    /// <param name="request">The request.</param>
    /// <param name="user">The administrator asking.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The preview, or a validation error.</returns>
    public async Task<Result<BundlePreview>> PreviewAsync(BundleRequest request, Guid user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<FieldError>();
        if (request.Include is not { Count: > 0 })
        {
            problems.Add(FieldError.Create("/include", Kernel.Ids.ErrorCode.FromTrusted("common.value.required")));
        }
        else
        {
            problems.AddRange(request.Include.Select((p, i) => (p, i)).Where(x => !BundleParts.All.Contains(x.p))
                .Select(x => FieldError.Create($"/include/{x.i}", Kernel.Ids.ErrorCode.FromTrusted("common.value.not_allowed"), ("allowed", string.Join(",", BundleParts.All)))));
        }

        if (request.To <= request.From)
        {
            problems.Add(FieldError.Create("/to", Kernel.Ids.ErrorCode.FromTrusted("common.range.invalid")));
        }

        if (problems.Count > 0)
        {
            return Error.Validation("common.validation_failed", problems);
        }

        var entries = new List<BundleEntry>();
        var parts = new Dictionary<string, IDiagnosticPartSource>(StringComparer.Ordinal);
        foreach (var part in BundleParts.All.Where(request.Include.Contains))
        {
            if (_sources.TryGetValue(part, out var source))
            {
                foreach (var entry in await source.ListAsync(request, ct).ConfigureAwait(false))
                {
                    if (parts.TryAdd(entry.Path, source))
                    {
                        entries.Add(entry);
                    }
                }
            }
        }

        var total = entries.Sum(e => e.Bytes);
        if (total > MaxBytes)
        {
            return HealthErrors.BundleTooLarge(total);
        }

        var now = time.GetUtcNow();
        Sweep(now);
        var preview = new BundlePreview(Guid.CreateVersion7(), entries, total, now + PreviewLifetime);
        _pending[preview.Id] = new Pending(request, preview, user, parts);
        return preview;
    }

    /// <summary>Builds a previewed bundle once its administrator confirms (steps 2–4).</summary>
    /// <param name="id">The preview id.</param>
    /// <param name="user">The administrator confirming: the one who asked for the preview.</param>
    /// <param name="displayName">Their display name, for the audit.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bundle, or <c>health.bundle.not_found</c> for an unknown, lapsed or someone else's preview.</returns>
    public async Task<Result<BundleInfo>> BuildAsync(Guid id, Guid user, string displayName, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (!_pending.TryGetValue(id, out var pending) || pending.User != user || pending.Preview.ExpiresAt <= now || !_pending.TryRemove(id, out _))
        {
            return Error.NotFound("health.bundle.not_found", ("id", id));
        }

        var redactor = Redactor.Create(pending.Request.RedactIps);
        long bytes;
        await using (var output = store.Create(id))
        {
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteTextAsync(zip, "manifest.json", JsonSerializer.Serialize(Manifest(pending, now), _json), ct).ConfigureAwait(false);
                foreach (var entry in pending.Preview.Entries)
                {
                    var source = pending.Sources[entry.Path];
                    var zipEntry = zip.CreateEntry(entry.Path, CompressionLevel.Optimal);
                    await using var stream = await zipEntry.OpenAsync(ct).ConfigureAwait(false);
                    await using var text = new StreamWriter(stream, new UTF8Encoding(false));
                    await using var redacting = new RedactingWriter(text, redactor);
                    await source.WriteAsync(pending.Request, entry.Path, redacting, ct).ConfigureAwait(false);
                }
            }

            bytes = output.Length;
        }

        var info = new BundleInfo(id, bytes, now, now + Retention, user, pending.Preview.Entries);
        await store.CommitAsync(info, ct).ConfigureAwait(false);
        await audit.WriteAsync(new AuditRecord(new AuditAction("health.bundleExported"), AuditOutcome.Success, AuditActor.User(user, displayName),
            [new AuditObjectRef("health.bundle", id)], null,
            JsonSerializer.SerializeToElement(new { include = pending.Request.Include, from = pending.Request.From, to = pending.Request.To, redactIps = pending.Request.RedactIps, bytes }, _json)),
            ct).ConfigureAwait(false);
        HealthLog.BundleCreated(logger, id, bytes, user);
        return info;
    }

    /// <summary>Finds a built bundle.</summary>
    /// <param name="id">The id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bundle, or null.</returns>
    public Task<BundleInfo?> FindAsync(Guid id, CancellationToken ct) => store.FindAsync(id, ct);

    /// <summary>Opens a built bundle for download.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The zip, or null.</returns>
    public Stream? Open(Guid id) => store.Open(id);

    /// <summary>Deletes the expired bundles.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How many were deleted.</returns>
    public Task<int> PurgeAsync(CancellationToken ct) => store.PurgeAsync(time.GetUtcNow(), ct);

    private object Manifest(Pending pending, DateTimeOffset now)
    {
        var site = context();
        return new
        {
            format = "watchpoint.diagnostic-bundle",
            version = 1,
            createdAt = now,
            site = Convert.ToHexStringLower(SHA256.HashData(site.SiteId.ToByteArray()).AsSpan(0, 8)),
            product = site.Version,
            nodes = site.Nodes.Select(n => new { id = n.Id, name = n.Name, roles = n.Roles }),
            from = pending.Request.From,
            to = pending.Request.To,
            include = pending.Request.Include,
            redaction = new { secrets = true, urlCredentials = true, authorizationHeaders = true, emails = true, phones = true, ips = pending.Request.RedactIps },
            files = pending.Preview.Entries,
        };
    }

    private static async Task WriteTextAsync(ZipArchive zip, string path, string text, CancellationToken ct)
    {
        await using var stream = await zip.CreateEntry(path, CompressionLevel.Optimal).OpenAsync(ct).ConfigureAwait(false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var lapsed in _pending.Where(p => p.Value.Preview.ExpiresAt <= now).Select(p => p.Key).ToList())
        {
            _pending.TryRemove(lapsed, out _);
        }
    }

    private sealed record Pending(BundleRequest Request, BundlePreview Preview, Guid User, Dictionary<string, IDiagnosticPartSource> Sources);
}
