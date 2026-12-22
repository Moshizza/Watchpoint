using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Testing;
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
        var guard = new ClockGuard(_dbFactory, _filePath, _time);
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
        var guard1 = new ClockGuard(_dbFactory, _filePath, _time);
        await guard1.CheckAsync(CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var keyAfterFirst = db.ClockGuard.Single().SigningKey;

        var guard2 = new ClockGuard(_dbFactory, _filePath, _time);
        _time.Advance(TimeSpan.FromMinutes(10));
        await guard2.CheckAsync(CancellationToken.None);

        await using var db2 = _dbFactory.CreateDbContext();
        db2.ClockGuard.Single().SigningKey.ShouldBe(keyAfterFirst);
    }

    [Fact]
    public async Task LIC_U_038_Clock_moved_back_more_than_24h_is_a_rollback()
    {
        // FakeTimeProvider refuses to go backwards, so simulate a rolled-back clock with a second,
        // independent provider starting earlier than the max-seen value the first one established.
        var start = _time.GetUtcNow();
        var guard1 = new ClockGuard(_dbFactory, _filePath, _time);
        await guard1.CheckAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromDays(10));
        await guard1.CheckAsync(CancellationToken.None); // persists max-seen = start + 10 days

        var rolledBackTime = TestTime.CreateProvider(start - TimeSpan.FromHours(1)); // 10 days + 1h before max-seen
        var guard2 = new ClockGuard(_dbFactory, _filePath, rolledBackTime);
        var result = await guard2.CheckAsync(CancellationToken.None);

        result.RolledBack.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_038_Clock_moved_back_within_24h_is_not_a_rollback()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time);
        await guard.CheckAsync(CancellationToken.None);
        var maxSeen = _time.GetUtcNow();

        var slightlyEarlierTime = TestTime.CreateProvider(maxSeen - TimeSpan.FromHours(23));
        var guard2 = new ClockGuard(_dbFactory, _filePath, slightlyEarlierTime);
        var result = await guard2.CheckAsync(CancellationToken.None);

        result.RolledBack.ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_039_Moving_forward_is_always_accepted_and_raises_the_max_seen()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time);
        await guard.CheckAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromDays(10));
        var result = await guard.CheckAsync(CancellationToken.None);

        result.RolledBack.ShouldBeFalse();
        result.MaxSeenUtc.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_040_Tampered_file_edited_without_updating_the_signature_is_detected()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time);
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
    public async Task LIC_U_040_Database_row_disagreeing_with_the_file_is_detected_as_tampered()
    {
        var guard = new ClockGuard(_dbFactory, _filePath, _time);
        await guard.CheckAsync(CancellationToken.None);

        await using (var db = _dbFactory.CreateDbContext())
        {
            var row = db.ClockGuard.AsTracking().Single();
            row.MaxSeenUtc = row.MaxSeenUtc.AddDays(-5); // DB reset to an earlier point without touching the file
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await guard.CheckAsync(CancellationToken.None);
        result.Tampered.ShouldBeTrue();
    }

    public void Dispose()
    {
        _dbFactory.Dispose();
        GC.SuppressFinalize(this);
    }
}
