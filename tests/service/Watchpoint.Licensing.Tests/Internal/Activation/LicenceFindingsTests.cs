using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Activation;

public sealed class LicenceFindingsTests : IDisposable
{
    private readonly ImportHarness _node = new(trial: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _node.Dispose();

    private static string Licence(int version = 1, DateTimeOffset? issuedAt = null) => LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(
        quotasJson: """{"deviceUnits":200}""", version: version, issuedAt: issuedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "2026-01-02T10:00:00Z"));

    private Task<LicenceStatus> EvaluateAsync(ImportHarness? node = null) => (node ?? _node).Validator.ValidateAsync(Ct);

    private async Task SpoilCurrentLicenceAsync()
    {
        await using var db = _node.Database.CreateDbContext();
        var row = await db.Licences.AsTracking().SingleAsync(l => l.Current, Ct);
        row.Document = "{}";
        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task LIC_U_106_A_new_installation_has_a_trial_of_30_days_with_50_units()
    {
        var gate = new LicenceGate(_node.Validator, _node.Time);

        var first = await EvaluateAsync();

        first.State.ShouldBe(LicenceState.Trial);
        first.Issues.ShouldBeEmpty();
        first.Licence!.ValidUntil.ShouldBe(_node.Time.GetUtcNow() + TrialService.Length);
        gate.CheckQuota(QuotaName.DeviceUnits, 50m).Allowed.ShouldBeTrue();
        gate.CheckQuota(QuotaName.DeviceUnits, 51m).Allowed.ShouldBeFalse();

        _node.Time.Advance(TrialService.Length - TimeSpan.FromMinutes(1));
        (await EvaluateAsync()).State.ShouldBe(LicenceState.Trial);
        _node.Time.Advance(TimeSpan.FromMinutes(2));
        var over = await EvaluateAsync();

        over.State.ShouldBe(LicenceState.Unlicensed);
        over.Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceIssueKind.Missing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LIC_U_107_Removing_the_row_or_the_files_starts_no_second_trial(bool row)
    {
        var started = (await EvaluateAsync()).Licence!.ValidUntil;
        if (row)
        {
            await using var db = _node.Database.CreateDbContext();
            await db.Records.ExecuteDeleteAsync(Ct);
        }
        else
        {
            File.Delete(_node.RecordFile);
            _node.Store.Values.Clear();
        }

        _node.Time.Advance(TimeSpan.FromDays(20));

        (await EvaluateAsync()).Licence!.ValidUntil.ShouldBe(started);
    }

    [Fact]
    public async Task LIC_U_116_A_trial_start_the_database_keeps_to_the_microsecond_still_verifies()
    {
        _node.Time.Advance(TimeSpan.FromTicks(1234567));
        var started = _node.Time.GetUtcNow().AddTicks(-7);
        await OldVersion.WriteRowsAsync(_node.Database, new SiteRecord { Time = started, TrialStart = started });

        var status = await EvaluateAsync();

        status.Issues.ShouldBeEmpty();
        status.Licence!.ValidUntil.ShouldBe(started + TrialService.Length);
    }

    [Fact]
    public async Task LIC_U_117_The_end_of_the_trial_is_announced_from_seven_days_before()
    {
        await EvaluateAsync();
        _node.Time.Advance(TrialService.Length - TermNotice.LastWeek - TimeSpan.FromMinutes(1));
        (await EvaluateAsync()).Issues.ShouldBeEmpty();
        _node.Time.Advance(TimeSpan.FromMinutes(2));

        var ending = await EvaluateAsync();

        ending.State.ShouldBe(LicenceState.Trial);
        var issue = ending.Issues.ShouldHaveSingleItem();
        issue.Kind.ShouldBe(LicenceIssueKind.TrialEnding);
        issue.GraceUntil.ShouldBeNull();
    }

    [Theory]
    [InlineData("""{"kind":"subscription","termEnd":"2027-06-01T00:00:00Z"}""", 30, LicenceIssueKind.TermEnding)]
    [InlineData("""{"kind":"demo","expiresAt":"2027-06-01T00:00:00Z"}""", 7, LicenceIssueKind.TrialEnding)]
    [InlineData("""{"kind":"trial","expiresAt":"2027-06-01T00:00:00Z"}""", 7, LicenceIssueKind.TrialEnding)]
    public async Task LIC_U_239_The_end_of_an_imported_licence_is_announced_restricts_nothing_and_leaves_with_a_renewed_one(string model, int days, LicenceIssueKind kind)
    {
        var end = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
        string Document(int version, string m) => LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: m, version: version));
        (await _node.Importer.ImportAsync(Document(1, model), UserId.New(), Ct)).ShouldBeSuccess();
        _node.Time.Advance(end - _node.Time.GetUtcNow() - TimeSpan.FromDays(days) - TimeSpan.FromMinutes(1));
        await EvaluateAsync();
        // The jump of the test clock counts after a day (LIC §7).
        _node.Validator.Cached!.Issues.ShouldNotContain(i => i.Kind == kind);
        _node.Time.Advance(TimeSpan.FromMinutes(2));

        var ending = await EvaluateAsync();

        ending.State.ShouldBe(LicenceState.Licensed);
        var issue = ending.Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil, issue.Ended).ShouldBe((kind, null, false));
        issue.Details["validUntil"].ShouldBe(end);

        (await _node.Importer.ImportAsync(Document(2, model.Replace("2027-06", "2028-06", StringComparison.Ordinal)), UserId.New(), Ct)).ShouldBeSuccess();
        (await EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_240_The_last_week_and_another_date_are_changes_of_the_state_although_the_issue_is_the_same()
    {
        var end = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
        string Document(int version, string day) =>
            LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: $$"""{"kind":"subscription","termEnd":"2027-06-{{day}}T00:00:00Z"}""", version: version));
        (await _node.Importer.ImportAsync(Document(1, "01"), UserId.New(), Ct)).ShouldBeSuccess();
        _node.Time.Advance(end - _node.Time.GetUtcNow() - TimeSpan.FromDays(8));
        await EvaluateAsync();
        var changes = new List<LicenceStatus>();
        _node.Validator.StatusChanged += changes.Add;

        await EvaluateAsync();
        changes.ShouldBeEmpty();
        _node.Time.Advance(TimeSpan.FromDays(1));
        await EvaluateAsync();
        await EvaluateAsync();
        changes.ShouldHaveSingleItem().EndIsForEverybody.ShouldBeTrue();

        (await _node.Importer.ImportAsync(Document(2, "03"), UserId.New(), Ct)).ShouldBeSuccess();
        await EvaluateAsync();
        changes[^1].Licence!.ValidUntil.ShouldBe(end.AddDays(2));
        changes[^1].EndIsForEverybody.ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_108_A_site_that_had_a_licence_gets_no_trial()
    {
        // Its trial had begun, and its days are not over.
        (await EvaluateAsync()).State.ShouldBe(LicenceState.Trial);
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        await EvaluateAsync();
        await using (var db = _node.Database.CreateDbContext())
        {
            await db.Licences.ExecuteUpdateAsync(s => s.SetProperty(l => l.Current, false), Ct);
        }

        // Two weeks to import it again, without the features and the limits of a trial, then nothing.
        var status = await EvaluateAsync();
        (status.State, status.Licence).ShouldBe((LicenceState.Grace, null));
        status.Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceIssueKind.LicenceOutdated);
        _node.Validator.CachedQuotas!.DeviceUnits.ShouldBe(200m);
        _node.Time.Advance(TimeSpan.FromDays(14) + TimeSpan.FromMinutes(1));
        (await EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    [Fact]
    public async Task LIC_U_109_A_licence_that_cannot_be_read_keeps_its_limits_for_seven_days_that_start_once()
    {
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        var gate = new LicenceGate(_node.Validator, _node.Time);
        await SpoilCurrentLicenceAsync();
        var since = _node.Time.GetUtcNow();

        var found = await EvaluateAsync();

        found.State.ShouldBe(LicenceState.Grace);
        found.Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(since + TimeSpan.FromDays(7));
        gate.CheckQuota(QuotaName.DeviceUnits, 200m).Allowed.ShouldBeTrue();

        // A restart and another node: the same start.
        _node.Time.Advance(TimeSpan.FromDays(6));
        await EvaluateAsync();
        using var other = new ImportHarness(_node, trial: true, node: "node-b");
        var elsewhere = await EvaluateAsync(other);
        elsewhere.State.ShouldBe(LicenceState.Grace);
        elsewhere.Issues.ShouldHaveSingleItem().Since.ShouldBe(since);

        _node.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        (await EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    [Theory]
    [InlineData("\"keyId\": \"lic-test-1\"", "\"keyId\": \"lic-retired-or-newer\"")]
    [InlineData("watchpoint-licence/1", "watchpoint-licence/2")]
    public async Task LIC_U_118_A_key_or_format_this_build_does_not_know_is_not_tampering_and_closes_by_itself(string from, string to)
    {
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        var document = await ReplaceInCurrentAsync(from, to);

        var status = await EvaluateAsync();

        status.State.ShouldBe(LicenceState.Grace);
        status.Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceIssueKind.Unverifiable);

        await ReplaceInCurrentAsync(document, null);
        (await EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    // Replaces text in the stored document and returns the old one; with no text, puts a whole document back.
    private async Task<string> ReplaceInCurrentAsync(string from, string? to)
    {
        await using var db = _node.Database.CreateDbContext();
        var row = await db.Licences.AsTracking().SingleAsync(l => l.Current, Ct);
        var before = row.Document;
        row.Document = to is null ? from : before.Replace(from, to, StringComparison.Ordinal);
        row.Document.ShouldNotBe(before);
        await db.SaveChangesAsync(Ct);
        return before;
    }

    [Fact]
    public async Task LIC_U_110_Tampering_that_was_written_over_stays_until_a_valid_import()
    {
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        await using (var db = _node.Database.CreateDbContext())
        {
            var row = await db.Records.AsTracking().SingleAsync(Ct);
            row.Document = row.Document.Replace("resets", "resetS", StringComparison.Ordinal);
            await db.SaveChangesAsync(Ct);
        }

        // No other copy is left that is right.
        File.Delete(_node.RecordFile);
        _node.Store.Values.TryRemove(RecordKeys.LocalRecord, out var _).ShouldBeTrue();

        (await EvaluateAsync()).Issues.ShouldContain(i => i.Kind == LicenceIssueKind.Tampered);
        var again = await EvaluateAsync();
        again.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.Tampered);
        again.State.ShouldBe(LicenceState.Grace);

        // The licence that is here already proves nothing; one that was issued after it was found does.
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        _node.Validator.Cached!.Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceIssueKind.Tampered);
        _node.Time.Advance(TimeSpan.FromHours(1));
        (await _node.Importer.ImportAsync(Licence(2, _node.Time.GetUtcNow()), UserId.New(), Ct)).ShouldBeSuccess();

        _node.Validator.Cached!.Issues.ShouldBeEmpty();
        _node.Validator.Cached.State.ShouldBe(LicenceState.Licensed);
    }

    [Fact]
    public async Task LIC_U_111_A_finding_about_one_node_is_neither_closed_nor_restarted_by_another()
    {
        using var moved = new ImportHarness(_node, node: "node-b", footprint: FakeFootprintCollector.NonMatchingFootprint);
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        var since = (await EvaluateAsync(moved)).Issues.ShouldHaveSingleItem().Since;

        _node.Time.Advance(TimeSpan.FromDays(1));
        (await EvaluateAsync()).Issues.ShouldBeEmpty();

        (await EvaluateAsync(moved)).Issues.ShouldHaveSingleItem().Since.ShouldBe(since);
    }

    [Fact]
    public async Task LIC_U_112_A_database_that_is_away_and_a_restored_backup_are_no_findings()
    {
        (await _node.Importer.ImportAsync(Licence(), UserId.New(), Ct)).ShouldBeSuccess();
        await using var db = _node.Database.CreateDbContext();
        var backup = await db.Records.SingleAsync(Ct);
        _node.Time.Advance(TimeSpan.FromDays(5));
        await EvaluateAsync();

        (await db.Records.ExecuteUpdateAsync(r => r.SetProperty(x => x.Count, backup.Count).SetProperty(x => x.Document, backup.Document), Ct)).ShouldBe(1);
        var restored = await EvaluateAsync();

        restored.Issues.ShouldBeEmpty();
        restored.EvaluatedAt.ShouldBe(_node.Time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_113_The_history_holds_changes_not_every_evaluation()
    {
        await EvaluateAsync();
        _node.Time.Advance(TimeSpan.FromMinutes(10));
        await EvaluateAsync();

        await using var db = _node.Database.CreateDbContext();
        (await db.StatusHistory.CountAsync(Ct)).ShouldBe(1);
    }
}
