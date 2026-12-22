using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Bundle;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Health.Tests;

public sealed class BundleTests : IDisposable
{
    private static readonly Guid _admin = Guid.CreateVersion7();
    private static readonly BundleRequest _request = new([BundleParts.Logs, BundleParts.Config], Readings.T0.AddHours(-1), Readings.T0);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "wp-health-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = TestTime.CreateProvider(Readings.T0);
    private readonly RecordingAudit _audit = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task HLT_U_024_preview_lists_the_contents_before_anything_is_built()
    {
        var builder = Builder(new FixedPart(BundleParts.Logs, ("logs/node-1.log", "line\n")), new FixedPart(BundleParts.Config, ("config/export.json", "{}")));

        var preview = (await builder.PreviewAsync(_request, _admin, TestContext.Current.CancellationToken)).ShouldBeSuccess();

        preview.Entries.Select(e => e.Path).ShouldBe(["logs/node-1.log", "config/export.json"]);
        preview.TotalBytes.ShouldBe(7);
        preview.ExpiresAt.ShouldBe(Readings.T0 + DiagnosticBundleBuilder.PreviewLifetime);
        Directory.Exists(_directory).ShouldBeFalse();
        _audit.Records.ShouldBeEmpty();

        // Only the administrator who asked can confirm, once, before the preview lapses.
        (await builder.BuildAsync(preview.Id, Guid.CreateVersion7(), "Other", TestContext.Current.CancellationToken)).ShouldFailWith("health.bundle.not_found");
        var built = (await builder.BuildAsync(preview.Id, _admin, "Admin", TestContext.Current.CancellationToken)).ShouldBeSuccess();
        built.Entries.ShouldBe(preview.Entries);
        (await builder.BuildAsync(preview.Id, _admin, "Admin", TestContext.Current.CancellationToken)).ShouldFailWith("health.bundle.not_found");

        var lapsed = (await builder.PreviewAsync(_request, _admin, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        _time.Advance(DiagnosticBundleBuilder.PreviewLifetime);
        (await builder.BuildAsync(lapsed.Id, _admin, "Admin", TestContext.Current.CancellationToken)).ShouldFailWith("health.bundle.not_found");
    }

    [Fact]
    public async Task HLT_U_024_invalid_or_oversized_requests_are_refused()
    {
        var builder = Builder(new FixedPart(BundleParts.Logs, ("logs/huge.log", "")) { Size = DiagnosticBundleBuilder.MaxBytes + 1 });

        (await builder.PreviewAsync(_request with { Include = ["logs", "secrets"] }, _admin, TestContext.Current.CancellationToken))
            .ShouldFailWith("common.validation.failed");
        (await builder.PreviewAsync(_request with { To = _request.From }, _admin, TestContext.Current.CancellationToken))
            .ShouldFailWith("common.validation.failed");
        (await builder.PreviewAsync(_request, _admin, TestContext.Current.CancellationToken)).ShouldFailWith("health.bundle.too_large");
    }

    [Fact]
    public async Task HLT_U_025_bundle_files_are_redacted()
    {
        const string fixture = """
            2026-12-19 10:00:01 INF Connecting rtsp://admin:S3cr3t!@10.1.2.3:554/stream1
            2026-12-19 10:00:02 DBG GET /api/v1/sites Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig
            2026-12-19 10:00:03 INF {"user":"jane.doe@example.com","password":"hunter2","apiKey":"k-123","clientSecret":"abc"}
            2026-12-19 10:00:04 WRN SMS to +33 6 12 34 56 78 failed, fallback 06 12 34 56 78; token=tok_987 cookie: sid=42
            2026-12-19 10:00:05 INF version 10.0.12 started on 192.168.1.20 at 10:00:05
            """;
        var builder = Builder(new FixedPart(BundleParts.Logs, ("logs/node-1.log", fixture)));

        var kept = await ReadAsync(builder, _request with { Include = [BundleParts.Logs] }, "logs/node-1.log");
        foreach (var secret in new[] { "S3cr3t!", "admin:", "eyJhbGciOiJIUzI1NiJ9", "hunter2", "k-123", "\"abc\"", "jane.doe@example.com", "+33 6 12 34 56 78", "06 12 34 56 78", "tok_987", "sid=42" })
        {
            kept.ShouldNotContain(secret);
        }

        kept.ShouldContain("rtsp://***@10.1.2.3:554/stream1");
        kept.ShouldContain("Authorization: ***");
        kept.ShouldContain("\"password\":\"***\"");
        kept.ShouldMatch(@"""user"":""email:[0-9a-f]{12}""");
        kept.ShouldMatch(@"SMS to phone:[0-9a-f]{12} failed, fallback phone:[0-9a-f]{12};");
        kept.ShouldContain("version 10.0.12 started on 192.168.1.20 at 10:00:05");

        var masked = await ReadAsync(builder, _request with { Include = [BundleParts.Logs], RedactIps = true }, "logs/node-1.log");
        masked.ShouldNotContain("10.1.2.3");
        masked.ShouldNotContain("192.168.1.20");
        masked.ShouldContain("version 10.0.12");
    }

    [Fact]
    public async Task HLT_U_026_config_export_contains_no_secret_or_secret_ref()
    {
        var export = JsonNode.Parse("""
            {
              "integrations": [
                { "name": "Cam 1", "settings": { "host": "10.0.0.5", "password": { "$secretRequired": true }, "rtspUrl": "rtsp://u:p@10.0.0.5/s" } },
                { "name": "Mail", "settings": { "smtpPassword": "plain", "apiToken": "t", "$secretRef": "vault:mail" } }
              ],
              "notes": "contact ops@example.com"
            }
            """);
        var sanitized = ConfigExportSanitizer.Sanitize(export)!.ToJsonString();
        sanitized.ShouldNotContain("$secret");
        sanitized.ShouldNotContain("plain");
        sanitized.ShouldNotContain("\"t\"");
        sanitized.ShouldContain("\"host\":\"10.0.0.5\"");

        var builder = Builder(new FixedPart(BundleParts.Config, ("config/export.json", sanitized)));
        var inBundle = await ReadAsync(builder, _request with { Include = [BundleParts.Config] }, "config/export.json");
        inBundle.ShouldNotContain("$secret");
        inBundle.ShouldNotContain("u:p@");
        inBundle.ShouldNotContain("ops@example.com");
        JsonNode.Parse(inBundle).ShouldNotBeNull();
    }

    [Fact]
    public async Task HLT_U_027_bundle_is_kept_seven_days_and_audited()
    {
        var builder = Builder(new FixedPart(BundleParts.Logs, ("logs/node-1.log", "line\n")));
        var preview = (await builder.PreviewAsync(_request with { Include = [BundleParts.Logs] }, _admin, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        var info = (await builder.BuildAsync(preview.Id, _admin, "Admin", TestContext.Current.CancellationToken)).ShouldBeSuccess();

        info.ExpiresAt.ShouldBe(Readings.T0 + TimeSpan.FromDays(7));
        info.CreatedBy.ShouldBe(_admin);
        var found = (await builder.FindAsync(info.Id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (found with { Entries = info.Entries }).ShouldBe(info);
        found.Entries.ShouldBe(info.Entries);
        await using (var zip = builder.Open(info.Id).ShouldNotBeNull())
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
            archive.Entries.Select(e => e.FullName).ShouldBe(["manifest.json", "logs/node-1.log"]);
            using var manifest = JsonDocument.Parse(await archive.GetEntry("manifest.json")!.Open().ReadToEndAsync());
            manifest.RootElement.GetProperty("site").GetString()!.Length.ShouldBe(16);
            manifest.RootElement.GetProperty("product").GetString().ShouldBe("1.0.0-test");
        }

        var record = _audit.Records.ShouldHaveSingleItem();
        record.Action.ShouldBe(new AuditAction("health.bundleExported"));
        record.Outcome.ShouldBe(AuditOutcome.Success);
        record.Objects.ShouldHaveSingleItem().ShouldBe(new AuditObjectRef("health.bundle", info.Id));

        _time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        (await builder.PurgeAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        _time.Advance(TimeSpan.FromMinutes(1));
        (await builder.PurgeAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        (await builder.FindAsync(info.Id, TestContext.Current.CancellationToken)).ShouldBeNull();
        builder.Open(info.Id).ShouldBeNull();
    }

    private DiagnosticBundleBuilder Builder(params IDiagnosticPartSource[] parts) => new(
        parts,
        new DirectoryBundleStore(_directory),
        _audit,
        () => new DiagnosticContext(Guid.CreateVersion7(), "1.0.0-test", [new HealthNode(Guid.CreateVersion7(), "node-1", ["front"])]),
        _time,
        NullLogger<DiagnosticBundleBuilder>.Instance);

    private static async Task<string> ReadAsync(DiagnosticBundleBuilder builder, BundleRequest request, string path)
    {
        var preview = (await builder.PreviewAsync(request, _admin, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        var info = (await builder.BuildAsync(preview.Id, _admin, "Admin", TestContext.Current.CancellationToken)).ShouldBeSuccess();
        await using var zip = builder.Open(info.Id).ShouldNotBeNull();
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        await using var entry = await archive.GetEntry(path)!.OpenAsync(TestContext.Current.CancellationToken);
        return await entry.ReadToEndAsync();
    }

    private sealed class FixedPart(string part, params (string Path, string Text)[] files) : IDiagnosticPartSource
    {
        public long? Size { get; init; }

        public string Part => part;

        public Task<IReadOnlyList<BundleEntry>> ListAsync(BundleRequest request, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BundleEntry>>([.. files.Select(f => new BundleEntry(f.Path, Size ?? System.Text.Encoding.UTF8.GetByteCount(f.Text)))]);

        public async Task WriteAsync(BundleRequest request, string path, TextWriter output, CancellationToken ct)
        {
            foreach (var line in files.Single(f => f.Path == path).Text.Split('\n'))
            {
                await output.WriteLineAsync(line.AsMemory(), ct);
            }
        }
    }

    private sealed class RecordingAudit : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }
}

internal static class StreamText
{
    public static async Task<string> ReadToEndAsync(this Stream stream)
    {
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
