using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>The copies of the record (spec LIC §7.7): what an honest site can lose, restore or replace restricts nobody at once.</summary>
public class RecordCopiesTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LicenceStatus> RunAsync(LicensedSite site, SiteNode node, TimeSpan time)
    {
        for (var left = time; left > TimeSpan.Zero; left -= 4 * _hour)
        {
            site.Time.Advance(left < 4 * _hour ? left : 4 * _hour);
            await node.EvaluateAsync();
        }

        return await node.EvaluateAsync();
    }

    private static async Task<(LicensedSite Site, SiteNode Node, LicenceIssue Issue)> WithOveruseAsync(TimeSpan since)
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TemporaryOveruse));
        await site.UseAsync(LicensedSite.Units + 1);
        await node.EvaluateAsync();
        return (site, node, (await RunAsync(site, node, since)).Issues.ShouldHaveSingleItem());
    }

    [Fact]
    public async Task LIC_U_189_The_key_is_in_no_row_and_in_no_file_of_the_data_folder()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var key = site.Vault.Secrets.ShouldHaveSingleItem().Value.Value;
        node.Store.Values[RecordKeys.LocalKey].ShouldBe(key);

        string[] texts = [Convert.ToBase64String(key), Convert.ToHexString(key), Convert.ToHexStringLower(key)];
        var written = new StringBuilder(await File.ReadAllTextAsync(node.RecordFile, Ct));
        await using var db = site.Database.CreateDbContext();
        written.Append((await db.Records.SingleAsync(Ct)).Document);
        (await db.ClockGuard.AnyAsync(Ct) || await db.Trial.AnyAsync(Ct) || await db.Findings.AnyAsync(Ct)).ShouldBeFalse();
        texts.ShouldAllBe(t => !written.ToString().Contains(t, StringComparison.Ordinal));
        node.Audit.Records.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("row")]
    [InlineData("file")]
    [InlineData("half a file")]
    [InlineData("secrets")]
    [InlineData("disk")]
    [InlineData("vault")]
    public async Task LIC_U_190_One_copy_that_is_lost_is_made_good_from_the_others(string lost)
    {
        var (site, node, before) = await WithOveruseAsync(20 * _day);
        using var _ = site;
        switch (lost)
        {
            case "row":
                await using (var db = site.Database.CreateDbContext())
                {
                    (await db.Records.ExecuteDeleteAsync(Ct)).ShouldBe(1);
                }

                break;
            case "file":
                File.Delete(node.RecordFile);
                break;
            case "half a file":
                var text = await File.ReadAllTextAsync(node.RecordFile, Ct);
                await File.WriteAllTextAsync(node.RecordFile, text[..(text.Length / 2)], Ct);
                break;
            case "secrets":
                node.Store.Values.Clear();
                break;
            case "disk":
                node.LoseDisk();
                break;
            default:
                site.Vault.Secrets.Clear();
                break;
        }

        node.Restart();
        var after = await node.EvaluateAsync();

        after.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(TemporaryOveruse), i => i.Since.ShouldBe(before.Since), i => i.GraceUntil.ShouldBe(before.GraceUntil));
        File.Exists(node.RecordFile).ShouldBeTrue();
        node.Store.Values.Keys.Order(StringComparer.Ordinal).ShouldBe([RecordKeys.LocalRecord, RecordKeys.LocalKey], ignoreOrder: true);
        site.Vault.Secrets.ShouldHaveSingleItem().Value.Version.ShouldBe(2);
        (await RunAsync(site, node, 11 * _day)).State.ShouldBe(LicenceState.Restricted);
    }

    [Theory]
    [InlineData(20, LicenceState.Grace)]
    [InlineData(31, LicenceState.Restricted)]
    public async Task LIC_U_191_After_an_update_the_records_of_the_older_version_go_on_and_it_is_written_down_once(int days, LicenceState state)
    {
        var (site, node, before) = await WithOveruseAsync(days * _day);
        using var _ = site;
        await site.GoBackToOldVersionAsync();
        node.Restart();
        node.Audit.Records.Clear();

        var after = await node.EvaluateAsync();
        await node.EvaluateAsync();

        after.State.ShouldBe(state);
        after.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(TemporaryOveruse), i => i.Since.ShouldBe(before.Since), i => i.GraceUntil.ShouldBe(before.GraceUntil));
        var entry = node.Audit.Records.ShouldHaveSingleItem();
        entry.Action.Value.ShouldBe("licence.recordsStarted");
        ((string)JsonNode.Parse(entry.Details!.Value.GetRawText())!["reason"]!).ShouldBe("update");
    }

    [Fact]
    public async Task LIC_U_192_A_backup_from_before_the_update_changes_nothing_where_the_files_are_still_there()
    {
        var (site, node, before) = await WithOveruseAsync(20 * _day);
        using var _ = site;
        var now = await OldVersion.ReadAsync(site.Database);
        await OldVersion.WriteRowsAsync(site.Database, now with { Time = now.Time - (15 * _day), Findings = [] });
        site.Vault.Secrets.Clear();
        node.Restart();

        var after = await node.EvaluateAsync();

        after.Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(before.GraceUntil);
        after.EvaluatedAt.ShouldBe(site.Time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_193_A_backup_from_before_the_update_on_a_new_server_leaves_at_least_two_weeks_for_everything()
    {
        var (site, node, _) = await WithOveruseAsync(31 * _day);
        using var _1 = site;
        await OldVersion.WriteRowsAsync(site.Database, await OldVersion.ReadAsync(site.Database));
        site.Vault.Secrets.Clear();
        site.Time.Advance(100 * _day);
        node.LoseDisk();

        var back = await node.EvaluateAsync();
        back.State.ShouldBe(LicenceState.Grace);
        back.Issues.Select(i => i.Kind).ShouldBe([TemporaryOveruse, ClockAhead], ignoreOrder: true);
        (await RunAsync(site, node, 13 * _day)).State.ShouldBe(LicenceState.Grace);
        (await RunAsync(site, node, 2 * _day)).State.ShouldBe(LicenceState.Restricted);
    }

    [Fact]
    public async Task LIC_U_194_A_backup_on_a_new_server_restricts_nobody_at_once_but_not_any_number_of_times()
    {
        var (site, node, _) = await WithOveruseAsync(31 * _day);
        using var _1 = site;
        for (var time = 1; time <= 4; time++)
        {
            (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
            site.Time.Advance(3 * _day);
            node.LoseDisk();

            var back = await node.EvaluateAsync();

            back.State.ShouldBe(time <= 3 ? LicenceState.Grace : LicenceState.Restricted);
            if (time <= 3)
            {
                (await RunAsync(site, node, 13 * _day)).State.ShouldBe(LicenceState.Grace);
                await RunAsync(site, node, 5 * _day);
            }
        }

        // The cause repaired, as always.
        await site.UseAsync(LicensedSite.Units);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
    }

    [Fact]
    public async Task LIC_U_195_A_node_that_was_off_during_the_update_joins_and_changes_nothing()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(NodeNotLicensed));
        using var _ = site;
        var late = site.Nodes[1];
        await late.EvaluateAsync();
        await site.UseAsync(LicensedSite.Units + 1);
        await node.EvaluateAsync();
        await site.GoBackToOldVersionAsync();
        node.Restart();
        late.Restart();
        await node.EvaluateAsync();
        var before = (await RunAsync(site, node, 40 * _day)).Issues.ShouldHaveSingleItem();

        var joined = await late.EvaluateAsync();

        joined.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(TemporaryOveruse), i => i.GraceUntil.ShouldBe(before.GraceUntil), i => i.Ended.ShouldBeTrue());
        joined.EvaluatedAt.ShouldBe(site.Time.GetUtcNow());
        (await node.EvaluateAsync()).Issues.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_196_A_pause_counts_once_also_when_both_nodes_return_at_the_same_time()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(NodeNotLicensed));
        using var _ = site;
        var other = site.Nodes[1];
        await site.UseAsync(LicensedSite.Units + 1);
        await node.EvaluateAsync();
        await other.EvaluateAsync();
        await RunAsync(site, node, 10 * _day);
        await other.EvaluateAsync();

        node.Off(100 * _day);
        other.Off(TimeSpan.Zero);
        for (var hour = 0; hour < 26; hour++)
        {
            await Task.WhenAll(node.EvaluateAsync(), other.EvaluateAsync());
            site.Time.Advance(_hour);
        }

        foreach (var back in new[] { await node.EvaluateAsync(), await other.EvaluateAsync() })
        {
            (back.Issues.ShouldHaveSingleItem().GraceUntil!.Value - back.EvaluatedAt).ShouldBe(19 * _day, 2 * _hour);
        }
    }

    [Fact]
    public async Task LIC_U_197_A_licence_that_was_here_before_closes_nothing_also_when_its_rows_are_gone()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var first = site.Licence;
        site.Time.Advance(_day);
        await node.RenewAsync();
        site.Time.Advance(_day);
        await node.LoseRecordsAsync();
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(RecordsLost);
        await using (var db = site.Database.CreateDbContext())
        {
            await db.Licences.ExecuteDeleteAsync(Ct);
        }

        (await node.ImportAsync(first)).Error.Code.Value.ShouldBe(LicensingErrors.Superseded);
        (await node.ImportAsync(site.Licence)).IsSuccess.ShouldBeTrue();
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(RecordsLost);

        site.Time.Advance(_day);
        await node.RenewAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_199_A_licence_that_was_issued_before_the_one_that_is_here_closes_nothing()
    {
        var (site, node, _) = await WithOveruseAsync(5 * _day);
        using var _1 = site;
        var kept = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: "LIC-OTHER", quotasJson: """{"deviceUnits":10}""",
            issuedAt: site.Time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        await RunAsync(site, node, 5 * _day);
        await node.RenewAsync();
        (await RunAsync(site, node, 21 * _day)).State.ShouldBe(LicenceState.Restricted);

        (await node.ImportAsync(kept)).IsSuccess.ShouldBeTrue();

        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    [Fact]
    public async Task LIC_U_198_What_a_newer_version_keeps_survives_an_older_one()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await node.Records.UpdateAsync(
            r => r with
            {
                Findings = [new KeptFinding("SomethingNew", "", r.Time, r.Time + _day, null)],
                More = new() { ["later"] = System.Text.Json.JsonDocument.Parse("7").RootElement.Clone() },
            },
            Ct);
        node.Restart();

        (await RunAsync(site, node, 2 * _day)).State.ShouldBe(LicenceState.Licensed);
        var record = await OldVersion.ReadAsync(site.Database);

        record.Findings.ShouldHaveSingleItem().Kind.ShouldBe("SomethingNew");
        record.More!["later"].GetInt32().ShouldBe(7);
    }

    [Fact]
    public async Task LIC_U_207_The_file_of_another_node_is_no_copy_of_this_one()
    {
        var (site, first) = await LicensedSite.CreateAsync(Reason.Of(NodeNotLicensed));
        using var _ = site;
        var second = site.Nodes[1];
        (await second.EvaluateAsync()).Issues.ShouldBeEmpty();
        first.Clock.Ahead = -5 * _day;
        (await first.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(ClockRollback);

        // A machine made from the image of the other one, and a node that left and joined again under a new id.
        File.Copy(first.RecordFile, second.RecordFile, overwrite: true);
        second.Restart();

        second.Validator.LastKnown.ShouldBeNull();
        (await second.EvaluateAsync()).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
        second.Restart();
        second.Validator.LastKnown!.Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_208_Of_a_finding_that_is_there_for_the_site_and_for_the_node_the_first_to_restrict_counts()
    {
        var (site, node, _) = await WithOveruseAsync(_day);
        using var _1 = site;
        var now = site.Time.GetUtcNow();
        await node.Records.UpdateAsync(
            r => r with { Findings = [.. r.Findings, r.Findings[0] with { Node = "node-0", GraceUntil = now + (3 * _day) }, r.Findings[0] with { Node = "other", GraceUntil = now }] },
            Ct);

        var status = await node.EvaluateAsync();

        status.Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(now + (3 * _day));
        var kept = (await OldVersion.ReadAsync(site.Database)).Findings;
        kept.Select(f => (f.Node, f.GraceUntil)).ShouldBe([("other", now), ("", now + (3 * _day))], ignoreOrder: true);
        (await RunAsync(site, node, 4 * _day)).State.ShouldBe(LicenceState.Restricted);
        await site.UseAsync(LicensedSite.Units);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(20, 3)]
    [InlineData(2, 2)]
    public void LIC_U_209_A_licence_that_is_not_newly_issued_proves_the_site_only_at_the_day_it_was_issued(int? validatedDaysAgo, int expectedDaysAgo)
    {
        var now = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);
        var issued = now - (3 * _day);
        var old = LicenceDocument.Parse(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: "LIC-OTHER",
            issuedAt: issued.ToString("O", System.Globalization.CultureInfo.InvariantCulture))), LicenceDbFixtures.Trusted).Value.Payload;
        var record = new SiteRecord { Time = now, LastIssued = now - _day, Validated = validatedDaysAgo is { } days ? now - (days * _day) : null };

        record.Accept(old, now).Validated.ShouldBe(now - (expectedDaysAgo * _day));
        (record with { LastIssued = now - (40 * _day) }).Accept(old, now).Validated.ShouldBe(now);
    }
}
