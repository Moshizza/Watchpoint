using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Requests;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

public class LicenceRecordsTests : IDisposable
{
    private readonly TestLicensingDbContextFactory _dbFactory;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-lic-rec-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSecretVault _vault = new();
    private readonly FakeBootstrapStore _store = new();

    public LicenceRecordsTests() => _dbFactory = new TestLicensingDbContextFactory(_time);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_folder, "licensing", "record.json");

    private LicenceRecords Records(TimeProvider? time = null) =>
        LicenceDbFixtures.Records(_dbFactory, _folder, time ?? _time, _vault, _store, machine: new FakeMachine(time ?? _time));

    private static bool Tampered(SiteRecord record) => record.Findings.Any(f => f.Kind == nameof(LicenceIssueKind.Tampered));

    [Fact]
    public async Task LIC_U_037_First_check_persists_a_signed_record_to_db_and_file()
    {
        using var records = Records();
        var record = await records.CheckAsync(Ct);

        record.Findings.ShouldBeEmpty();
        records.Clock.Behind.ShouldBeNull();
        (await OldVersion.ReadAsync(_dbFactory)).Time.ShouldBe(_time.GetUtcNow());
        var file = JsonNode.Parse(await File.ReadAllTextAsync(FilePath, Ct))!;
        var key = RecordKey.Of(_vault.Secrets.ShouldHaveSingleItem().Value.Value);
        new SignedText((string)file["key"]!, (string)file["text"]!, (string)file["signature"]!).Verifies(key, "node").ShouldBeTrue();
        ((string?)JsonNode.Parse((string)file["text"]!)!["node"]).ShouldBe("local");
    }

    [Fact]
    public async Task LIC_U_037_Second_check_reuses_the_signing_key()
    {
        using var first = Records();
        await first.CheckAsync(Ct);
        using var second = Records();
        _time.Advance(TimeSpan.FromMinutes(10));
        (await second.CheckAsync(Ct)).Findings.ShouldBeEmpty();

        _vault.Secrets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_038_Clock_moved_back_by_more_than_a_usual_correction_is_a_rollback()
    {
        // FakeTimeProvider refuses to go backwards, so the clock that is behind is a provider of its own.
        var start = _time.GetUtcNow();
        using var records = Records();
        await records.CheckAsync(Ct);
        _time.Advance(TimeSpan.FromDays(10));
        await records.CheckAsync(Ct);

        using var behind = Records(TestTime.CreateProvider(start.AddDays(10) - TimeSpan.FromMinutes(6)));
        await behind.CheckAsync(Ct);

        behind.Clock.Behind.ShouldNotBeNull();
    }

    [Fact]
    public async Task LIC_U_038_A_usual_correction_back_is_not_a_rollback()
    {
        using var records = Records();
        await records.CheckAsync(Ct);

        using var earlier = Records(TestTime.CreateProvider(_time.GetUtcNow() - TimeSpan.FromMinutes(5)));
        await earlier.CheckAsync(Ct);

        earlier.Clock.Behind.ShouldBeNull();
    }

    [Fact]
    public async Task LIC_U_039_Moving_forward_is_always_accepted_and_raises_the_max_seen()
    {
        using var records = Records();
        await records.CheckAsync(Ct);

        _time.Advance(TimeSpan.FromDays(10));
        var record = await records.CheckAsync(Ct);

        records.Clock.Behind.ShouldBeNull();
        record.Time.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_040_A_file_edited_without_its_signature_is_detected()
    {
        using var records = Records();
        await records.CheckAsync(Ct);
        var file = JsonNode.Parse(await File.ReadAllTextAsync(FilePath, Ct))!;
        var text = JsonNode.Parse((string)file["text"]!)!;
        text["site"]!["time"] = _time.GetUtcNow().AddDays(365);
        file["text"] = text.ToJsonString();
        await File.WriteAllTextAsync(FilePath, file.ToJsonString(), Ct);

        // It is not used. While another copy is right it is made good from that; without one it is a finding.
        var record = await records.CheckAsync(Ct);
        Tampered(record).ShouldBeFalse();
        record.Time.ShouldBe(_time.GetUtcNow());
        await File.WriteAllTextAsync(FilePath, file.ToJsonString(), Ct);
        await LoseOthersAsync(row: true);

        record = await records.CheckAsync(Ct);

        Tampered(record).ShouldBeTrue();
        record.Time.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_083_A_second_node_with_its_own_file_never_reads_tampered()
    {
        using var first = Records();
        using var second = LicenceDbFixtures.Records(_dbFactory, _folder + "-2", _time, _vault, node: "second", machine: new FakeMachine(_time));
        for (var round = 0; round < 3; round++)
        {
            (await first.CheckAsync(Ct)).Findings.ShouldBeEmpty();
            (await second.CheckAsync(Ct)).Findings.ShouldBeEmpty();
            _time.Advance(TimeSpan.FromMinutes(10));
        }
    }

    [Fact]
    public async Task LIC_U_084_A_restored_database_is_not_tampering_and_the_newer_value_is_kept()
    {
        using var records = Records();
        await records.CheckAsync(Ct);
        var backup = await RowAsync();
        _time.Advance(TimeSpan.FromDays(5));
        await records.CheckAsync(Ct);
        await RestoreAsync(backup);

        // Also after a restart, with what the files hold.
        using var again = Records(TestTime.CreateProvider(_time.GetUtcNow().AddDays(-2)));
        var record = await again.CheckAsync(Ct);

        record.Findings.ShouldBeEmpty();
        record.Time.ShouldBe(_time.GetUtcNow());
        (await OldVersion.ReadAsync(_dbFactory)).Time.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_085_A_stop_between_the_two_writes_is_not_tampering()
    {
        using var records = Records();
        await records.CheckAsync(Ct);
        var oldFile = await File.ReadAllTextAsync(FilePath, Ct);
        _time.Advance(TimeSpan.FromMinutes(10));
        await records.CheckAsync(Ct);
        await File.WriteAllTextAsync(FilePath, oldFile, Ct);

        (await records.CheckAsync(Ct)).Findings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LIC_U_086_A_database_row_edited_without_its_signature_is_detected(bool count)
    {
        using var records = Records();
        await records.CheckAsync(Ct);
        await records.CheckAsync(Ct);
        var row = await RowAsync();
        if (count)
        {
            row.Count--;
        }
        else
        {
            var document = JsonNode.Parse(row.Document)!;
            document["text"] = ((string)document["text"]!).Replace("\"resets\":0", "\"resets\":1", StringComparison.Ordinal);
            row.Document = document.ToJsonString();
        }

        // While another copy is right the row is made good from that; without one it is a finding.
        await RestoreAsync(row);
        Tampered(await records.CheckAsync(Ct)).ShouldBeFalse();
        Tampered(await records.CheckAsync(Ct)).ShouldBeFalse();
        await RestoreAsync(row);
        await LoseOthersAsync(row: false);

        Tampered(await records.CheckAsync(Ct)).ShouldBeTrue();
    }

    // The copy in the bootstrap secrets is gone, and the row or the file.
    private async Task LoseOthersAsync(bool row)
    {
        _store.Values.TryRemove(RecordKeys.LocalRecord, out _).ShouldBeTrue();
        if (row)
        {
            await using var db = _dbFactory.CreateDbContext();
            (await db.Records.ExecuteDeleteAsync(Ct)).ShouldBe(1);
        }
        else
        {
            File.Delete(FilePath);
        }
    }

    [Fact]
    public async Task LIC_U_114_The_time_is_kept_to_the_microsecond_as_the_database_does()
    {
        using var records = Records(TestTime.CreateProvider(TestTime.Start.AddTicks(1234567)));

        (await records.CheckAsync(Ct)).Time.ShouldBe(TestTime.Start.AddTicks(1234560));
        (await records.CheckAsync(Ct)).Findings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1234567)]
    public async Task LIC_U_115_A_row_that_an_older_version_signed_over_every_tick_still_verifies(int ticks)
    {
        var written = TestTime.Start.AddTicks(ticks);
        await OldVersion.WriteRowsAsync(_dbFactory, new SiteRecord { Time = written });
        await using (var db = _dbFactory.CreateDbContext())
        {
            // PostgreSQL keeps microseconds.
            await db.ClockGuard.ExecuteUpdateAsync(c => c.SetProperty(x => x.MaxSeenUtc, written.AddTicks(-(ticks % 10))), Ct);
        }

        using var records = Records();

        (await records.CheckAsync(Ct)).Findings.ShouldBeEmpty();
    }

    private async Task<LicenceRecordRow> RowAsync()
    {
        await using var db = _dbFactory.CreateDbContext();
        return await db.Records.SingleAsync(Ct);
    }

    private async Task RestoreAsync(LicenceRecordRow backup)
    {
        await using var db = _dbFactory.CreateDbContext();
        (await db.Records.ExecuteUpdateAsync(r => r.SetProperty(x => x.Count, backup.Count).SetProperty(x => x.Document, backup.Document), Ct)).ShouldBe(1);
    }

    public void Dispose()
    {
        _dbFactory.Dispose();
        GC.SuppressFinalize(this);
    }
}
