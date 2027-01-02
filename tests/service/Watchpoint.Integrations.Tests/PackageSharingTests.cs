using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Packages;
using Watchpoint.Integrations.Testing;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>The same packages on every node of a site (spec IRT §4.6, T9.02s).</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class PackageSharingTests
{
    private const string File1 = "vendor.acme-1.0.0.wpkg";
    private static readonly PackageId _acme = PackageId.FromTrusted("vendor.acme");
    private static readonly SemVersion _v1 = new(1, 0, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TestPackage Acme() => new TestPackage().WithConnector();

    [Fact]
    public async Task IRT_U_130_A_package_installed_and_disabled_on_one_node_reaches_the_other()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        await first.InstallAsync(Acme());

        await second.Catalog.SyncAsync(Ct);

        var fetched = second.Catalog.Get(_acme, _v1).Value;
        fetched.State.ShouldBe(PackageState.Active, string.Join("; ", fetched.Problems));
        second.Types.IsRegistered(_acme, _v1).ShouldBeTrue();
        second.Catalog.GetLoadable(_acme, _v1).IsSuccess.ShouldBeTrue();

        (await first.Catalog.SetEnabledAsync(_acme, _v1, false, RuntimeHarness.Actor, Ct)).IsSuccess.ShouldBeTrue();
        await second.Catalog.SyncAsync(Ct);
        second.Catalog.Get(_acme, _v1).Value.State.ShouldBe(PackageState.Disabled);
        second.Connections.Stopped.ShouldHaveSingleItem().Reason.ShouldBe("packageDisabled");

        // A node that joins afterwards learns both at once.
        await using var third = new RuntimeHarness(otherNodeOf: first);
        await third.Catalog.ScanAsync(Ct);
        await third.Catalog.SyncAsync(Ct);
        third.Catalog.Get(_acme, _v1).Value.State.ShouldBe(PackageState.Disabled);
    }

    [Fact]
    public async Task IRT_U_203_A_package_found_in_the_folder_is_one_entry_for_the_site()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        var file = Acme().ToWpkg(first.ReleaseKey);
        File.WriteAllBytes(first.UserFile(File1), file);
        File.WriteAllBytes(second.UserFile(File1), file);

        await Task.WhenAll(first.Catalog.ScanAsync(Ct), second.Catalog.ScanAsync(Ct));
        await first.Catalog.SyncAsync(Ct);
        await second.Catalog.SyncAsync(Ct);
        await first.Catalog.ScanAsync(Ct);

        // What is uploaded is written by who takes the upload, with the person.
        await first.InstallAsync(new TestPackage("vendor.uploaded").WithConnector());
        await second.Catalog.SyncAsync(Ct);
        File.WriteAllBytes(first.UserFile("last.wpkg"), new TestPackage("vendor.last").WithConnector().ToWpkg(first.ReleaseKey));
        await first.Catalog.ScanAsync(Ct);

        IReadOnlyList<AuditRecord> Records() => [.. first.Audit.Records, .. second.Audit.Records];
        await Eventually.UntilAsync(() => Records().Any(r => r.Details!.Value.GetRawText().Contains("vendor.last", StringComparison.Ordinal)), because: "the last one is written", ct: Ct);
        Records().Select(r => r.Details!.Value.GetProperty("package").GetString()).ShouldBe(["vendor.acme", "vendor.last"], ignoreOrder: true);
        Records().ShouldAllBe(r => r.Action.Value == "integrations.packageInstalled" && r.Actor.Kind == ActorKind.System && r.Severity == AuditSeverity.Sensitive
            && r.Details!.Value.GetProperty("source").GetString() == "folder");
    }

    [Fact]
    public async Task IRT_U_206_Who_switches_a_package_off_and_on_is_in_the_audit_when_it_changed()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        var package = await first.InstallAsync(Acme());
        await second.Catalog.SyncAsync(Ct);
        var by = UserId.New();

        foreach (var enabled in new[] { true, false, false, true })
        {
            (await first.Catalog.SetEnabledAsync(package.Id, package.Version, enabled, by, Ct)).IsSuccess.ShouldBeTrue();
            await second.Catalog.SyncAsync(Ct);
        }

        await Eventually.UntilAsync(() => first.Audit.Records.Count >= 2, because: "the entries are written", ct: Ct);
        first.Audit.Records.Select(r => (r.Action.Value, r.Severity)).ShouldBe(
            [("integrations.packageDisabled", AuditSeverity.Sensitive), ("integrations.packageEnabled", AuditSeverity.Normal)]);
        first.Audit.Records.ShouldAllBe(r => r.Actor.Id == by.Value && r.Details!.Value.GetProperty("package").GetString() == "vendor.acme");
        second.Audit.Records.ShouldBeEmpty("a node that follows does nothing by hand");
    }

    [Fact]
    public async Task IRT_U_131_A_deleted_file_is_put_back_and_never_removes_the_package()
    {
        await using var h = new RuntimeHarness();
        await h.InstallAsync(Acme());
        File.Delete(h.UserFile(File1));

        await h.Catalog.ScanAsync(Ct);
        h.Catalog.GetLoadable(_acme, _v1).IsSuccess.ShouldBeTrue("its connections load it from the cache meanwhile");
        await h.Catalog.SyncAsync(Ct);

        File.Exists(h.UserFile(File1)).ShouldBeTrue();
        var package = h.Catalog.Get(_acme, _v1).Value;
        package.State.ShouldBe(PackageState.Active);
        package.Problems.ShouldBeEmpty();
        h.Catalog.RecentlyRestored.ShouldBe(["vendor.acme 1.0.0"]);
        h.Logs.WithEventId(1905).ShouldHaveSingleItem();
        h.Logs.WithEventId(1806).ShouldBeEmpty("nothing was removed");
    }

    [Fact]
    public async Task IRT_U_132_Removal_is_refused_while_in_use_and_reaches_every_node()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        await first.InstallAsync(Acme());
        await second.Catalog.SyncAsync(Ct);

        first.Connections.Use("vendor.acme", "1.0.0");
        (await first.Catalog.RemoveAsync(_acme, _v1, RuntimeHarness.Actor, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.PackageInUse);
        first.Connections.Release("vendor.acme", "1.0.0");

        (await first.Catalog.RemoveAsync(_acme, _v1, RuntimeHarness.Actor, Ct)).IsSuccess.ShouldBeTrue();
        await second.Catalog.SyncAsync(Ct);

        first.Catalog.List().ShouldBeEmpty();
        second.Catalog.List().ShouldBeEmpty();
        File.Exists(second.UserFile(File1)).ShouldBeFalse();
        second.Types.IsRegistered(_acme, _v1).ShouldBeTrue("types stay");

        // A file of a removed version does not bring it back; an upload does.
        new TestPackage().WithConnector().WriteWpkg(second.UserFile("again.wpkg"), second.ReleaseKey);
        await second.Catalog.ScanAsync(Ct);
        second.Catalog.List().ShouldNotContain(p => p.State == PackageState.Active);
        (await first.InstallAsync(Acme())).State.ShouldBe(PackageState.Active);
        await second.Catalog.SyncAsync(Ct);
        second.Catalog.Get(_acme, _v1).Value.State.ShouldBe(PackageState.Active);
    }

    [Fact]
    public async Task IRT_U_133_Two_nodes_that_install_one_version_end_with_one_result()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        await first.InstallAsync(Acme());

        // The same content: both succeed. Other content: refused, and the first one is what every node has.
        (await second.InstallAsync(Acme())).State.ShouldBe(PackageState.Active);
        await using var third = new RuntimeHarness(otherNodeOf: first);
        var other = await third.InstallAsync(new TestPackage().WithConnector().WithFile("docs/readme.md", "other"));
        other.State.ShouldBe(PackageState.Invalid);
        RuntimeHarness.ErrorCodes(other).ShouldBe([IntegrationErrors.PackageVersionConflict]);

        await third.Catalog.SyncAsync(Ct);
        third.Catalog.Get(_acme, _v1).Value.State.ShouldBe(PackageState.Active);
        (await first.Store.ListSharedAsync(Ct)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task IRT_U_134_A_node_verifies_what_it_fetches_and_refuses_on_its_own()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(trustReleaseKey: false, otherNodeOf: first);
        await first.InstallAsync(Acme());

        await second.Catalog.SyncAsync(Ct);
        await second.Catalog.SyncAsync(Ct);

        var refused = second.Catalog.List().ShouldHaveSingleItem();
        refused.State.ShouldBe(PackageState.Invalid);
        RuntimeHarness.ErrorCodes(refused).ShouldBe([IntegrationErrors.PackageUntrustedKey]);
        second.Types.IsRegistered(_acme, _v1).ShouldBeFalse();
        second.Logs.WithEventId(1902).ShouldHaveSingleItem("not fetched again and again");
        first.Catalog.Get(_acme, _v1).Value.State.ShouldBe(PackageState.Active);
    }

    [Fact]
    public async Task IRT_U_135_Without_the_store_a_node_keeps_what_it_has_and_refuses_an_upload()
    {
        await using var h = new RuntimeHarness();
        await h.InstallAsync(Acme());
        h.Store.Unreachable = true;

        await h.Catalog.SyncAsync(Ct);
        using var upload = new MemoryStream(new TestPackage("vendor.later").WithConnector().ToWpkg(h.ReleaseKey));
        var result = await h.Catalog.InstallAsync(upload, "vendor.later-1.0.0.wpkg", RuntimeHarness.Actor, Ct);

        result.Error.Code.Value.ShouldBe(IntegrationErrors.PackageNotStored);
        h.Catalog.GetLoadable(_acme, _v1).IsSuccess.ShouldBeTrue();

        // Stored as soon as the store is back.
        h.Store.Unreachable = false;
        await h.Catalog.SyncAsync(Ct);
        (await h.Store.ListSharedAsync(Ct)).Select(r => r.Id).Order().ShouldBe(["vendor.acme", "vendor.later"]);
    }

    [Fact]
    public async Task IRT_U_136_The_content_of_a_removed_version_goes_after_30_days()
    {
        await using var h = new RuntimeHarness();
        await h.InstallAsync(Acme());
        (await h.Catalog.RemoveAsync(_acme, _v1, RuntimeHarness.Actor, Ct)).IsSuccess.ShouldBeTrue();

        h.Clock.Advance(PackageCatalog.RemovedRetention - TimeSpan.FromMinutes(1));
        await h.Catalog.SyncAsync(Ct);
        (await h.Store.ListSharedAsync(Ct)).ShouldHaveSingleItem().ContentSha256.ShouldNotBeNull();

        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await h.Catalog.SyncAsync(Ct);
        var row = (await h.Store.ListSharedAsync(Ct)).ShouldHaveSingleItem();
        row.ContentSha256.ShouldBeNull();
        row.RemovedAt.ShouldNotBeNull("the row stays, so that an old node does not bring the version back");
    }

    [Fact]
    public async Task IRT_U_137_A_node_that_refused_a_package_does_not_copy_it_again()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(trustReleaseKey: false, otherNodeOf: first);
        await first.InstallAsync(Acme());

        for (var run = 0; run < 3; run++)
        {
            await second.Catalog.SyncAsync(Ct);
        }

        first.Store.Copies.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_138_A_fetch_that_fails_waits_longer_each_time_and_is_logged_once()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        await first.InstallAsync(Acme());
        first.Store.FailCopies = true;

        // Every 2 s for a minute: tried after 0, 2, 6, 14 and 30 s.
        for (var run = 0; run < 30; run++)
        {
            await second.Catalog.SyncAsync(Ct);
            second.Clock.Advance(TimeSpan.FromSeconds(2));
        }

        first.Store.Copies.ShouldBe(5);
        second.Logs.WithEventId(1901).ShouldHaveSingleItem();

        // Never more than 5 minutes apart, and fetched as soon as it works.
        first.Store.FailCopies = false;
        second.Clock.Advance(TimeSpan.FromMinutes(5));
        await second.Catalog.SyncAsync(Ct);
        second.Catalog.GetLoadable(_acme, _v1).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IRT_U_139_A_connection_made_during_a_removal_wins()
    {
        await using var h = new RuntimeHarness();
        await h.InstallAsync(Acme());
        h.Connections.AfterListUsers = () => h.Connections.Use("vendor.acme", "1.0.0");

        var result = await h.Catalog.RemoveAsync(_acme, _v1, RuntimeHarness.Actor, Ct);

        result.Error.Code.Value.ShouldBe(IntegrationErrors.PackageInUse);
        (await h.Store.ListSharedAsync(Ct)).ShouldHaveSingleItem().RemovedAt.ShouldBeNull();
        h.Catalog.GetLoadable(_acme, _v1).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IRT_U_140_A_removed_version_that_is_used_after_all_is_kept()
    {
        await using var h = new RuntimeHarness();
        await h.InstallAsync(Acme());
        (await h.Catalog.RemoveAsync(_acme, _v1, RuntimeHarness.Actor, Ct)).IsSuccess.ShouldBeTrue();

        // Another node made a connection before it had learned of the removal.
        h.Connections.Use("vendor.acme", "1.0.0");
        h.Clock.Advance(PackageCatalog.RemovedRetention + TimeSpan.FromDays(1));
        await h.Catalog.SyncAsync(Ct);

        var row = (await h.Store.ListSharedAsync(Ct)).ShouldHaveSingleItem();
        row.ContentSha256.ShouldNotBeNull();
        row.RemovedAt.ShouldBeNull();
        h.Catalog.GetLoadable(_acme, _v1).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IRT_U_143_The_catalogue_says_why_a_version_is_not_usable_here()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        await using var distrusting = new RuntimeHarness(trustReleaseKey: false, otherNodeOf: first);
        await first.InstallAsync(Acme());
        first.Store.FailCopies = true;

        second.Catalog.WhyNotActive(_acme, _v1).ShouldBe(new PackageAbsence(PackageAbsence.Missing));
        await second.Catalog.SyncAsync(Ct);
        second.Catalog.WhyNotActive(_acme, _v1).ShouldBe(new PackageAbsence(PackageAbsence.Fetching));

        first.Store.FailCopies = false;
        await distrusting.Catalog.SyncAsync(Ct);
        distrusting.Catalog.WhyNotActive(_acme, _v1).ShouldBe(new PackageAbsence(PackageAbsence.Refused, IntegrationErrors.PackageUntrustedKey));

        first.Catalog.WhyNotActive(_acme, _v1).ShouldBeNull();
        (await first.Catalog.SetEnabledAsync(_acme, _v1, false, RuntimeHarness.Actor, Ct)).IsSuccess.ShouldBeTrue();
        first.Catalog.WhyNotActive(_acme, _v1).ShouldBe(new PackageAbsence(PackageAbsence.Disabled));
    }

    [Fact]
    public async Task IRT_U_144_A_publish_brings_a_node_up_to_date_first()
    {
        await using var first = new RuntimeHarness();
        await using var second = new RuntimeHarness(otherNodeOf: first);
        await first.InstallAsync(Acme());
        var part = new PackagesPart(second.Catalog);
        var before = part.Revision;

        await part.CatchUpAsync(Ct);

        second.Types.IsRegistered(_acme, _v1).ShouldBeTrue();
        part.Revision.ShouldBeGreaterThan(before, "what was checked before must be checked again");

        // Without the store: the publish is told, and health after a minute.
        first.Store.Unreachable = true;
        await Should.ThrowAsync<IOException>(() => part.CatchUpAsync(Ct));
        part.IsBehind.ShouldBeFalse();
        second.Clock.Advance(TimeSpan.FromSeconds(61));
        part.IsBehind.ShouldBeTrue();
    }
}
