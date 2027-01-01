using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

public class ClockGuardTests : IDisposable
{
    private readonly TestLicensingDbContextFactory _dbFactory;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly string _filePath;

    public ClockGuardTests()
    {
        _dbFactory = new TestLicensingDbContextFactory(_time);
        _filePath = Path.Combine(Path.GetTempPath(), "wp-lic-cg-" + Guid.NewGuid().ToString("N"), "clock-guard.json");
    }

    [Fact]
    public async Task LIC_U_037_First_check_persists_a_signed_record_to_db_and_file()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        var result = await guard.CheckAsync(CancellationToken.None);

        result.Tampered.ShouldBeFalse();
        result.RolledBack.ShouldBeFalse();
        File.Exists(_filePath).ShouldBeTrue();

        await using var db = _dbFactory.CreateDbContext();
        db.ClockGuard.Single().MaxSeenUtc.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_037_Second_check_reuses_the_persisted_signing_key()
    {
        var guard1 = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard1.CheckAsync(CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var keyAfterFirst = db.ClockGuard.Single().SigningKey;

        var guard2 = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        _time.Advance(TimeSpan.FromMinutes(10));
        await guard2.CheckAsync(CancellationToken.None);

        await using var db2 = _dbFactory.CreateDbContext();
        db2.ClockGuard.Single().SigningKey.ShouldBe(keyAfterFirst);
    }

    [Fact]
    public async Task LIC_U_038_Clock_moved_back_by_more_than_a_usual_correction_is_a_rollback()
    {
        // FakeTimeProvider refuses to go backwards, so simulate a rolled-back clock with a second,
        // independent provider starting earlier than the max-seen value the first one established.
        var start = _time.GetUtcNow();
        var guard1 = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard1.CheckAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromDays(10));
        await guard1.CheckAsync(CancellationToken.None); // persists max-seen = start + 10 days

        var rolledBackTime = TestTime.CreateProvider(start.AddDays(10) - TimeSpan.FromMinutes(6));
        var guard2 = new ClockGuard(_dbFactory, _filePath, rolledBackTime, new FakeMachine(rolledBackTime));
        var result = await guard2.CheckAsync(CancellationToken.None);

        result.RolledBack.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_038_A_usual_correction_back_is_not_a_rollback()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard.CheckAsync(CancellationToken.None);
        var maxSeen = _time.GetUtcNow();

        var slightlyEarlierTime = TestTime.CreateProvider(maxSeen - TimeSpan.FromMinutes(5));
        var guard2 = new ClockGuard(_dbFactory, _filePath, slightlyEarlierTime, new FakeMachine(slightlyEarlierTime));
        var result = await guard2.CheckAsync(CancellationToken.None);

        result.RolledBack.ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_039_Moving_forward_is_always_accepted_and_raises_the_max_seen()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard.CheckAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromDays(10));
        var result = await guard.CheckAsync(CancellationToken.None);

        result.RolledBack.ShouldBeFalse();
        result.MaxSeenUtc.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_040_Tampered_file_edited_without_updating_the_signature_is_detected()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard.CheckAsync(CancellationToken.None);

        using (var document = JsonDocument.Parse(File.ReadAllText(_filePath)))
        {
            var tampered = document.RootElement.Clone();
            var json = JsonSerializer.Serialize(new
            {
                maxSeenUtc = _time.GetUtcNow().AddDays(365), // advanced without re-signing
                signature = tampered.GetProperty("signature").GetString(),
                signingKey = tampered.GetProperty("signingKey").GetString(),
            });
            File.WriteAllText(_filePath, json);
        }

        var result = await guard.CheckAsync(CancellationToken.None);
        result.Tampered.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_083_A_second_node_with_its_own_file_never_reads_tampered()
    {
        var first = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        var second = new ClockGuard(_dbFactory, _filePath + ".node2", _time, new FakeMachine(_time));

        for (var round = 0; round < 3; round++)
        {
            (await first.CheckAsync(TestContext.Current.CancellationToken)).Tampered.ShouldBeFalse();
            (await second.CheckAsync(TestContext.Current.CancellationToken)).Tampered.ShouldBeFalse();
            _time.Advance(TimeSpan.FromMinutes(10));
        }
    }

    [Fact]
    public async Task LIC_U_084_A_restored_database_is_not_tampering_and_the_newer_value_is_kept()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard.CheckAsync(TestContext.Current.CancellationToken);
        var backup = await RowAsync();
        _time.Advance(TimeSpan.FromDays(5));
        await guard.CheckAsync(TestContext.Current.CancellationToken);
        var newest = _time.GetUtcNow();
        await RestoreAsync(backup);

        var result = await guard.CheckAsync(TestContext.Current.CancellationToken);

        result.Tampered.ShouldBeFalse();
        result.MaxSeenUtc.ShouldBe(newest);
        (await RowAsync()).MaxSeenUtc.ShouldBe(newest);
    }

    [Fact]
    public async Task LIC_U_085_A_stop_between_the_two_writes_is_not_tampering()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard.CheckAsync(TestContext.Current.CancellationToken);
        var oldFile = await File.ReadAllTextAsync(_filePath, TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(10));
        await guard.CheckAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(_filePath, oldFile, TestContext.Current.CancellationToken);

        (await guard.CheckAsync(TestContext.Current.CancellationToken)).Tampered.ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_086_A_database_row_edited_without_its_signature_is_detected()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time));
        await guard.CheckAsync(TestContext.Current.CancellationToken);

        await using (var db = _dbFactory.CreateDbContext())
        {
            var row = db.ClockGuard.AsTracking().Single();
            row.MaxSeenUtc = row.MaxSeenUtc.AddDays(-5);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        (await guard.CheckAsync(TestContext.Current.CancellationToken)).Tampered.ShouldBeTrue();
    }

    // PostgreSQL keeps microseconds; SQLite keeps every tick, so the tests cut the value as PostgreSQL does.
    private async Task CutToMicrosecondsAsync()
    {
        var row = await RowAsync();
        row.MaxSeenUtc = row.MaxSeenUtc.AddTicks(-(row.MaxSeenUtc.Ticks % 10));
        await RestoreAsync(row);
    }

    [Fact]
    public async Task LIC_U_114_A_time_the_database_keeps_to_the_microsecond_still_verifies()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, TestTime.CreateProvider(TestTime.Start.AddTicks(1234567)));
        await guard.CheckAsync(TestContext.Current.CancellationToken);
        await CutToMicrosecondsAsync();

        (await guard.CheckAsync(TestContext.Current.CancellationToken)).Tampered.ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_115_A_row_signed_over_every_tick_by_an_older_version_still_verifies()
    {
        var key = new byte[32];
        var written = TestTime.Start.AddTicks(1234567);
        var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(
            key, System.Text.Encoding.UTF8.GetBytes(written.ToString("O", System.Globalization.CultureInfo.InvariantCulture))));
        await using (var db = _dbFactory.CreateDbContext())
        {
            db.ClockGuard.Add(new ClockGuardRecord { Id = 1, MaxSeenUtc = written.AddTicks(-7), Signature = signature, SigningKey = Convert.ToBase64String(key) });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await new ClockGuard(_dbFactory, _filePath, _time, new FakeMachine(_time)).CheckAsync(TestContext.Current.CancellationToken);

        result.Tampered.ShouldBeFalse();
    }

    private async Task<ClockGuardRecord> RowAsync()
    {
        await using var db = _dbFactory.CreateDbContext();
        return await db.ClockGuard.SingleAsync(TestContext.Current.CancellationToken);
    }

    private async Task RestoreAsync(ClockGuardRecord backup)
    {
        await using var db = _dbFactory.CreateDbContext();
        db.ClockGuard.Update(backup);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public void Dispose()
    {
        _dbFactory.Dispose();
        GC.SuppressFinalize(this);
    }
}
