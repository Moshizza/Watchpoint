using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Activation;

public sealed class LicenceImporterTests : IDisposable
{
    private readonly ImportHarness _node = new();
    private readonly UserId _user = UserId.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _node.Dispose();

    private static string Licence(string id = "LIC-1", int version = 1, string issuedAt = "2026-01-02T10:00:00Z", string model = """{"kind":"perpetual"}""",
        string nodes = """[{"nodeId":"node-1","footprint":{"v":1,"components":{"board":"aaaa","cpu":"bbbb","os":"cccc","disk":"dddd","nic":"eeee"}}}]""") =>
        LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: id, issuedAt: issuedAt, modelJson: model, nodesJson: nodes)
            .Replace("\"version\": 1", "\"version\": " + version.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

    private async Task<List<(string Id, bool Current)>> RowsAsync()
    {
        await using var db = _node.Database.CreateDbContext();
        return [.. (await db.Licences.ToListAsync(Ct)).OrderBy(l => l.Id).Select(l => (l.LicenceId, l.Current))];
    }

    // Another node whose clock is ahead long enough to count.
    private async Task ClockAheadAsync()
    {
        var time = TestTime.CreateProvider(_node.Time.GetUtcNow().AddDays(400));
        using var ahead = LicenceDbFixtures.Records(_node.Database, Path.Combine(Path.GetTempPath(), "wp-lic-ahead-" + Guid.NewGuid().ToString("N")), time, _node.Vault,
            node: "ahead", site: ImportHarness.Site, machine: new FakeMachine(time));
        await ahead.CheckAsync(Ct);
        time.Advance(LicenceClock.Hold);
        await ahead.CheckAsync(Ct);
    }

    [Fact]
    public async Task LIC_U_051_An_import_replaces_the_current_licence_keeps_the_history_and_is_audited()
    {
        (await _node.Importer.ImportAsync(Licence("LIC-1"), _user, Ct)).ShouldBeSuccess();
        (await _node.Importer.ImportAsync(Licence("LIC-2"), _user, Ct)).ShouldBeSuccess();

        (await RowsAsync()).ShouldBe([("LIC-1", false), ("LIC-2", true)]);
        _node.Validator.Cached!.Licence!.LicenceId.ShouldBe("LIC-2");
        _node.Audit.Records.Select(r => r.Action.Value).ShouldBe(["licence.activated", "licence.activated"]);
        _node.Audit.Records[0].Actor.Id.ShouldBe(_user.Value);
    }

    public static TheoryData<string, string> Refusals => new()
    {
        { "not a licence", LicenceFormatErrors.InvalidSignature },
        { Licence().Replace("LIC-1", "LIC-9", StringComparison.Ordinal), LicenceFormatErrors.InvalidSignature },
        { Licence(nodes: """[{"nodeId":"node-9","footprint":{"v":1,"components":{"board":"aaaa","cpu":"bbbb","os":"x","disk":"y","nic":"z"}}}]"""), LicensingErrors.FootprintMismatch },
        { Licence(model: """{"kind":"subscription","termEnd":"2020-01-01T00:00:00Z"}"""), LicensingErrors.Expired },
        { LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(type: "onlineValidated", installationId: "another")), LicensingErrors.InstallationMismatch },
    };

    [Theory]
    [MemberData(nameof(Refusals), DisableDiscoveryEnumeration = true)]
    public async Task LIC_U_052_Each_refusal_has_its_reason_and_never_replaces_the_valid_licence(string content, string code)
    {
        (await _node.Importer.ImportAsync(Licence("LIC-1"), _user, Ct)).ShouldBeSuccess();

        var result = await _node.Importer.ImportAsync(content, _user, Ct);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(code);
        (await RowsAsync()).ShouldBe([("LIC-1", true)]);
        _node.Audit.Records[^1].Action.Value.ShouldBe("licence.importRefused");
    }

    [Fact]
    public async Task LIC_U_053_A_footprint_refusal_names_the_node_and_how_many_components_match()
    {
        var result = await _node.Importer.ImportAsync(
            Licence(nodes: """[{"nodeId":"node-9","footprint":{"v":1,"components":{"board":"aaaa","cpu":"bbbb","os":"x","disk":"y","nic":"z"}}}]"""), _user, Ct);

        result.Error.Args["node"].ShouldBe("node-9");
        result.Error.Args["matched"].ShouldBe(2);
    }

    [Fact]
    public async Task LIC_U_054_An_earlier_version_of_the_current_licence_is_refused()
    {
        (await _node.Importer.ImportAsync(Licence("LIC-1", version: 3), _user, Ct)).ShouldBeSuccess();

        var result = await _node.Importer.ImportAsync(Licence("LIC-1", version: 2), _user, Ct);

        result.Error.Code.Value.ShouldBe(LicensingErrors.Superseded);
    }

    [Fact]
    public async Task LIC_U_105_An_earlier_version_does_not_come_back_after_another_licence()
    {
        (await _node.Importer.ImportAsync(Licence("LIC-A", version: 3), _user, Ct)).ShouldBeSuccess();
        (await _node.Importer.ImportAsync(Licence("LIC-B"), _user, Ct)).ShouldBeSuccess();

        var earlier = await _node.Importer.ImportAsync(Licence("LIC-A", version: 2), _user, Ct);

        earlier.Error.Code.Value.ShouldBe(LicensingErrors.Superseded);
        earlier.Error.Args["version"].ShouldBe(3);
        (await _node.Importer.ImportAsync(Licence("LIC-A", version: 3), _user, Ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task LIC_U_322_A_replaced_licence_is_refused_and_the_newest_one_never()
    {
        static string Issued(string id, int day, int version = 1, params string[] replaces) => LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(
            licenceId: id, version: version, issuedAt: $"2026-01-0{day}T10:00:00Z", replaces: replaces));
        Task<Result<ImportedLicence>> ImportAsync(string licence) => _node.Importer.ImportAsync(licence, _user, Ct);
        async Task RefusedAsync(string licence, string by)
        {
            var refused = await ImportAsync(licence);
            refused.IsSuccess.ShouldBeFalse();
            (refused.Error.Code.Value, refused.Error.Args["by"]).ShouldBe((LicensingErrors.Replaced, by));
        }

        _node.Time.Advance(TimeSpan.FromDays(10));
        var (first, second, third) = (Issued("LIC-A", 2), Issued("LIC-B", 3, 1, "LIC-A"), Issued("LIC-C", 4, 1, "LIC-B", "LIC-C"));
        (await ImportAsync(first)).ShouldBeSuccess();
        (await ImportAsync(second)).ShouldBeSuccess();
        await RefusedAsync(first, "LIC-B");
        (await ImportAsync(second)).ShouldBeSuccess();

        // Over two renewals, of which the last one names only the one before.
        (await ImportAsync(third)).ShouldBeSuccess();
        await RefusedAsync(first, "LIC-B");
        await RefusedAsync(second, "LIC-C");
        (await ImportAsync(third)).ShouldBeSuccess();

        // The licences are gone from the database: the record of the site still knows.
        await using (var db = _node.Database.CreateDbContext())
        {
            await db.Licences.ExecuteDeleteAsync(Ct);
        }

        await RefusedAsync(first, "LIC-B");
        await RefusedAsync(second, "LIC-C");
        (await ImportAsync(third)).ShouldBeSuccess();

        // A number that is used again, for a licence issued later, is the newest one.
        (await ImportAsync(Issued("LIC-A", 5, 2, "LIC-C"))).ShouldBeSuccess();
        await RefusedAsync(third, "LIC-A");
    }

    [Fact]
    public async Task LIC_U_323_What_the_last_licence_replaces_is_also_known_when_an_older_version_imported_it()
    {
        // That version stored the licence, and did not read the field.
        (await _node.Importer.ImportAsync(Licence("LIC-B", issuedAt: "2026-01-03T10:00:00Z"), _user, Ct)).ShouldBeSuccess();
        await using (var db = _node.Database.CreateDbContext())
        {
            var row = await db.Licences.AsTracking().SingleAsync(Ct);
            row.Document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: "LIC-B", issuedAt: "2026-01-03T10:00:00Z", replaces: ["LIC-A"]));
            await db.SaveChangesAsync(Ct);
        }

        var refused = await _node.Importer.ImportAsync(Licence("LIC-A"), _user, Ct);

        refused.Error.Code.Value.ShouldBe(LicensingErrors.Replaced);
    }

    [Fact]
    public void LIC_U_324_Two_copies_of_the_record_keep_what_either_says_was_replaced()
    {
        var day = new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var a = new SiteRecord { Count = 2, Replaced = { ["LIC-A"] = new Replacement("LIC-B", day) } };
        var b = new SiteRecord { Count = 1, Replaced = { ["LIC-A"] = new Replacement("LIC-C", day.AddDays(1)), ["LIC-D"] = new Replacement("LIC-C", day) } };

        foreach (var merged in new[] { SiteRecord.Merge(a, b), SiteRecord.Merge(b, a) })
        {
            merged.Replaced.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Key, r.Value.By)).ShouldBe([("LIC-A", "LIC-C"), ("LIC-D", "LIC-C")]);
        }
    }

    [Fact]
    public async Task LIC_U_055_A_licence_issued_after_the_last_one_ends_a_clock_rollback_on_every_node()
    {
        using var other = new ImportHarness(_node);
        (await _node.Importer.ImportAsync(Licence("LIC-1", issuedAt: "2026-01-02T00:00:00Z"), _user, Ct)).ShouldBeSuccess();
        await ClockAheadAsync();
        await other.Guard.CheckAsync(Ct);
        other.Guard.Clock.Behind.ShouldNotBeNull();

        // One issued no later than the last proves nothing.
        var same = await _node.Importer.ImportAsync(Licence("LIC-2", issuedAt: "2026-01-02T00:00:00Z"), _user, Ct);
        same.Value.ClockReset.ShouldBeFalse();
        var newer = await _node.Importer.ImportAsync(Licence("LIC-3", issuedAt: "2026-01-04T00:00:00Z"), _user, Ct);

        newer.Value.ClockReset.ShouldBeTrue();
        _node.Validator.Cached!.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.ClockRollback);
        var onOther = await other.Guard.CheckAsync(Ct);
        other.Guard.Clock.Behind.ShouldBeNull();
        onOther.Findings.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_101_A_node_that_was_off_during_a_clock_reset_does_not_bring_the_old_time_back()
    {
        using var off = new ImportHarness(_node);
        (await _node.Importer.ImportAsync(Licence("LIC-1", issuedAt: "2026-01-02T00:00:00Z"), _user, Ct)).ShouldBeSuccess();
        await ClockAheadAsync();

        // The second node has the later time in its own file, and is then off.
        await off.Guard.CheckAsync(Ct);
        off.Guard.Clock.Behind.ShouldNotBeNull();
        (await _node.Importer.ImportAsync(Licence("LIC-2", issuedAt: "2026-01-04T00:00:00Z"), _user, Ct)).Value.ClockReset.ShouldBeTrue();
        _node.Time.Advance(TimeSpan.FromHours(1));
        await _node.Guard.CheckAsync(Ct);

        var back = await off.Guard.CheckAsync(Ct);
        var after = await _node.Guard.CheckAsync(Ct);

        off.Guard.Clock.Behind.ShouldBeNull();
        back.Findings.ShouldBeEmpty();
        _node.Guard.Clock.Behind.ShouldBeNull();
        after.Time.ShouldBe(_node.Time.GetUtcNow());
    }

    [Fact]
    public async Task LIC_U_102_A_check_that_read_before_a_reset_does_not_write_the_old_time_back()
    {
        using var other = new ImportHarness(_node);
        await ClockAheadAsync();
        other.Guard.BeforeWrite = async () =>
        {
            other.Guard.BeforeWrite = null;
            (await _node.Importer.ImportAsync(Licence("LIC-1", issuedAt: "2026-01-02T00:00:00Z"), _user, Ct)).Value.ClockReset.ShouldBeTrue();
        };

        await other.Guard.CheckAsync(Ct);

        other.Guard.Clock.Behind.ShouldBeNull();
        await _node.Guard.CheckAsync(Ct);
        _node.Guard.Clock.Behind.ShouldBeNull();
    }

    [Fact]
    public async Task LIC_U_103_A_caller_that_leaves_after_the_licence_is_stored_does_not_lose_its_audit()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _node.Importer.AfterStore = caller.Cancel;

        (await _node.Importer.ImportAsync(Licence("LIC-1"), _user, caller.Token)).ShouldBeSuccess();

        _node.Audit.Records.ShouldHaveSingleItem().Action.Value.ShouldBe("licence.activated");
        _node.Validator.Cached!.Licence!.LicenceId.ShouldBe("LIC-1");
    }

    [Fact]
    public async Task LIC_U_104_A_failure_to_store_is_not_reported_as_an_import_at_the_same_moment()
    {
        _node.Importer.BeforeStore = () => throw new DbUpdateException("The disk is full.");

        await Should.ThrowAsync<DbUpdateException>(() => _node.Importer.ImportAsync(Licence("LIC-1"), _user, Ct));
    }

    [Fact]
    public async Task LIC_U_099_Another_node_evaluates_a_licence_imported_here()
    {
        using var other = new ImportHarness(_node);
        await other.Validator.ValidateAsync(Ct);
        using var scheduler = new ValidationScheduler(other.Validator, new LicensingOptions(), _node.Time, NullLogger<ValidationScheduler>.Instance);
        using var watch = new LicenceWatch(_node.Database, other.Validator, scheduler, new LicensingOptions(), _node.Time, NullLogger<LicenceWatch>.Instance);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.LoopRan += () => ran.TrySetResult();
        await scheduler.StartAsync(Ct);
        (await _node.Importer.ImportAsync(Licence("LIC-7"), _user, Ct)).ShouldBeSuccess();

        await watch.CheckAsync(Ct);
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await scheduler.StopAsync(Ct);

        other.Validator.Cached!.Licence!.LicenceId.ShouldBe("LIC-7");
    }
}
