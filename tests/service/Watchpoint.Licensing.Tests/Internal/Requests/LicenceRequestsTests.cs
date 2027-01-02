using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Requests;

public sealed class LicenceRequestsTests : IDisposable
{
    private static readonly UserId _user = UserId.From(Guid.CreateVersion7());

    private readonly ImportHarness _node = new();
    private readonly FakeSecretVault _vault = new();
    private readonly RecordingAudit _audit = new();
    private readonly UsageCalculator _usage;
    private readonly LicenceRequests _requests;
    private readonly FakeRemoteHostsSource _hosts = new();
    private readonly FakeFeatureUsageSource _features = new("sso");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public LicenceRequestsTests()
    {
        _usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), _hosts, _features, _node.Time);
        _requests = Requests(_vault);
    }

    private LicenceRequests Requests(FakeSecretVault vault, string node = "node-a", IClusterMembership? cluster = null) => new(_node.Database,
        Footprints(node), _usage,
        new InstallationIdProvider(ImportHarness.Site, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))),
        new FakeRegistryReader(), new InstallationKey(_node.Database, vault, _audit), _audit, _node.Time, cluster);

    private NodeFootprints Footprints(string node, string? key = null)
    {
        var hardware = new FakeFootprintCollector();
        return new(_node.Database, hardware, _node.Time, new LicensingOptions { NodeId = node },
            new ChipKeys(new FakeChip { Key = key }, hardware, _node.Time, NullLogger<ChipKeys>.Instance));
    }

    public void Dispose()
    {
        _usage.Dispose();
        _node.Dispose();
    }

    private static RequestForm Form(RequestKind kind = RequestKind.Activation, string? code = "ORDER-42", string? message = "Hello",
        string? country = "MA") => new(kind, code, message, country);

    private async Task<PreparedRequest> PrepareAsync(RequestForm? form = null)
    {
        var prepared = await _requests.PrepareAsync(form ?? Form(), _user, Ct);
        prepared.IsSuccess.ShouldBeTrue();
        return prepared.Value;
    }

    private static IEnumerable<string> Paths(JsonElement element, string path) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p =>
            path.EndsWith("components", StringComparison.Ordinal) ? [path + ".*"] : Paths(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(e => Paths(e, path + "[]")),
        _ => [path],
    };

    [Fact]
    public async Task LIC_U_046_The_request_holds_the_fields_the_specification_names_and_no_others()
    {
        var prepared = await PrepareAsync();

        using var document = JsonDocument.Parse(prepared.Document);
        Paths(document.RootElement, string.Empty).Distinct().Order(StringComparer.Ordinal).ShouldBe(("activationCode createdAt currentLicenceId format kind " +
            "message nodes[].footprint.components.* nodes[].footprint.v nodes[].nodeId requestId site.country site.installationId " +
            "site.name site.timezone usage.desktopSeats usage.deviceUnits usage.features[] usage.mobileUsers usage.nodes usage.remoteHosts usage.webSeats watchpointVersion").Split(' ').Order(StringComparer.Ordinal));
        prepared.Document.ShouldNotContain(_user.Value.ToString("D"));
        document.RootElement.GetProperty("kind").GetString().ShouldBe("activation");
        document.RootElement.GetProperty("site").GetProperty("name").GetString().ShouldBe("Main site");
        document.RootElement.GetProperty("site").GetProperty("installationId").GetString().ShouldBe(ImportHarness.Site.ToString("D"));
    }

    [Fact]
    public async Task LIC_U_330_What_is_not_known_yet_is_left_out_of_the_request_and_never_sent_as_none()
    {
        (_hosts.Count, _features.Now) = (null, new FeaturesInUse(new HashSet<string> { "int.salto" }, Known: false));

        using var document = JsonDocument.Parse((await PrepareAsync()).Document);

        document.RootElement.GetProperty("usage").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            .ShouldBe(["desktopSeats", "deviceUnits", "mobileUsers", "nodes", "webSeats"]);
        var read = LicenceRequestFile.Read(document.RootElement.GetRawText()).Usage;
        (read.RemoteHosts, read.Features).ShouldBe((null, null));
    }

    [Theory]
    [InlineData(RequestKind.Modification)]
    [InlineData(RequestKind.Rehost)]
    [InlineData(RequestKind.Renewal)]
    public async Task LIC_U_046_Every_kind_names_the_licence_the_site_has(RequestKind kind)
    {
        (await _node.Importer.ImportAsync(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson()), _user, Ct))
            .IsSuccess.ShouldBeTrue();

        using var document = JsonDocument.Parse((await PrepareAsync(Form(kind, code: null, message: null))).Document);

        document.RootElement.GetProperty("currentLicenceId").GetString().ShouldNotBeNullOrEmpty();
        document.RootElement.GetProperty("kind").GetString().ShouldBe(JsonNamingPolicy.CamelCase.ConvertName(kind.ToString()));
    }

    [Theory]
    [InlineData("activationCode")]
    [InlineData("message")]
    [InlineData("country")]
    [InlineData("kind")]
    public async Task LIC_U_130_A_field_that_is_too_long_or_not_text_is_refused_and_nothing_is_kept(string field)
    {
        var form = field switch
        {
            "activationCode" => Form(code: new string('a', LicenceRequests.MaxCode + 1)),
            "message" => Form(message: new string('a', LicenceRequests.MaxMessage + 1)),
            "country" => Form(country: "Morocco"),
            _ => Form((RequestKind)99),
        };

        var refused = await _requests.PrepareAsync(form, _user, Ct);

        refused.IsSuccess.ShouldBeFalse();
        refused.Error.Code.Value.ShouldBe(LicensingErrors.RequestInvalid);
        refused.Error.Args!["field"].ShouldBe(field);
        (await _requests.ListAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_049_The_request_file_carries_the_very_text_the_preview_showed_signed_by_the_installation_key()
    {
        var prepared = await PrepareAsync();
        _node.Time.Advance(TimeSpan.FromHours(1));

        var file = await _requests.SaveFileAsync(prepared.Id, _user, Ct);

        file.IsSuccess.ShouldBeTrue();
        var verified = LicenceRequestFile.Verify(file.Value);
        verified.IsSuccess.ShouldBeTrue();
        verified.Value.Document.ShouldBe(prepared.Document);
        file.Value.ShouldContain("\"request\":" + prepared.Document + ",");
        prepared.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(prepared.Document))));
        LicenceRequestFile.Verify(file.Value.Replace("ORDER-42", "ORDER-43", StringComparison.Ordinal)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_129_The_cluster_has_one_installation_key_even_when_two_nodes_make_it_at_once()
    {
        var other = Requests(_vault);
        var prepared = await PrepareAsync();
        string? theirs = null;
        _vault.AfterCreate = async () => theirs = (await other.SaveFileAsync(prepared.Id, _user, Ct)).Value;

        var mine = (await _requests.SaveFileAsync(prepared.Id, _user, Ct)).Value;

        LicenceRequestFile.Verify(mine).Value.PublicKey.ShouldBe(LicenceRequestFile.Verify(theirs!).Value.PublicKey);
        var key = _vault.Secrets.ShouldHaveSingleItem().Value;
        mine.ShouldNotContain(Convert.ToBase64String(key.Value));
        string.Join(' ', _audit.Records.Select(r => r.Details?.GetRawText())).ShouldNotContain(Convert.ToBase64String(key.Value));
        await using var db = _node.Database.CreateDbContext();
        (await db.InstallationKeys.SingleAsync(Ct)).PublicKey.ShouldNotBe(Convert.ToBase64String(key.Value));
    }

    [Fact]
    public async Task LIC_U_132_A_request_names_every_member_of_the_cluster_or_is_refused()
    {
        var cluster = new FakeMembership("node-1", "node-2");
        var (first, second) = (cluster.Ids[0], cluster.Ids[1]);
        var requests = Requests(_vault, first, cluster);

        var refused = await requests.PrepareAsync(Form(), _user, Ct);

        refused.IsSuccess.ShouldBeFalse();
        refused.Error.Code.Value.ShouldBe(LicensingErrors.RequestNodeUnknown);
        refused.Error.Args!["nodes"].ShouldBe("node-2");
        (await requests.ListAsync(Ct)).ShouldBeEmpty();

        await Footprints(second).RecordAsync(Ct);
        using var document = JsonDocument.Parse((await requests.PrepareAsync(Form(), _user, Ct)).Value.Document);

        document.RootElement.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("nodeId").GetString())
            .ShouldBe(new[] { first, second }.Order(StringComparer.Ordinal), ignoreOrder: true);
    }

    [Fact]
    public async Task LIC_U_233_A_request_names_the_key_of_each_node_that_has_one_now()
    {
        var cluster = new FakeMembership("node-1", "node-2");
        var (first, second) = (cluster.Ids[0], cluster.Ids[1]);
        var requests = Requests(_vault, first, cluster);
        await Footprints(second, FakeChip.NewKey("before")).RecordAsync(Ct);
        await Footprints(second, FakeChip.NewKey("after")).RecordAsync(Ct);

        using var document = JsonDocument.Parse((await requests.PrepareAsync(Form(), _user, Ct)).Value.Document);

        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("nodeId").GetString()!);
        nodes[second].GetProperty("chipKey").GetString().ShouldBe(FakeChip.NewKey("after"));
        nodes[first].TryGetProperty("chipKey", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_133_A_key_the_vault_no_longer_has_is_replaced_and_audited()
    {
        var first = await PrepareAsync();
        var before = LicenceRequestFile.Verify((await _requests.SaveFileAsync(first.Id, _user, Ct)).Value).Value.PublicKey;
        _vault.Secrets.Clear();

        var after = await _requests.SaveFileAsync(first.Id, _user, Ct);

        after.IsSuccess.ShouldBeTrue();
        var key = LicenceRequestFile.Verify(after.Value).Value.PublicKey;
        key.SequenceEqual(before).ShouldBeFalse();
        _audit.Records.Select(r => r.Action.Value).ShouldContain("licence.installationKeyReplaced");
        _vault.Secrets.Count.ShouldBe(1);
        LicenceRequestFile.Verify((await _requests.SaveFileAsync(first.Id, _user, Ct)).Value).Value.PublicKey.ShouldBe(key);
    }

    [Fact]
    public async Task LIC_U_134_A_vault_that_cannot_give_the_key_is_a_coded_refusal_and_keeps_the_key()
    {
        var first = await PrepareAsync();
        (await _requests.SaveFileAsync(first.Id, _user, Ct)).IsSuccess.ShouldBeTrue();
        _vault.ReadFailure = "secrets.integrity.failed";

        var refused = await _requests.SaveFileAsync(first.Id, _user, Ct);

        refused.IsSuccess.ShouldBeFalse();
        refused.Error.Code.Value.ShouldBe(LicensingErrors.RequestKeyUnavailable);
        _vault.Secrets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_050_Requests_are_kept_with_who_and_when_and_saving_one_is_audited()
    {
        await PrepareAsync(Form(code: "LEFT-BEHIND"));
        var first = await PrepareAsync();
        (await _requests.SaveFileAsync(first.Id, _user, Ct)).IsSuccess.ShouldBeTrue();
        _node.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await PrepareAsync(Form(RequestKind.Renewal));

        var list = await _requests.ListAsync(Ct);

        // A preview that was never saved or sent is not history: the next one of the same person replaces it.
        list.Select(r => (r.Id, r.Status, r.Kind, r.CreatedBy)).ShouldBe(
        [
            (second.Id, "prepared", RequestKind.Renewal, _user.Value),
            (first.Id, "saved", RequestKind.Activation, _user.Value),
        ]);
        var audit = _audit.Records.ShouldHaveSingleItem();
        audit.Action.Value.ShouldBe("licence.requested");
        audit.Details!.Value.GetProperty("requestId").GetGuid().ShouldBe(first.Id);
        audit.Details!.Value.GetProperty("sha256").GetString().ShouldBe(first.Sha256);
        (await _requests.SaveFileAsync(Guid.CreateVersion7(), _user, Ct)).Error.Code.Value.ShouldBe(LicensingErrors.RequestNotFound);
    }
}

/// <summary>Members of a cluster as their heartbeats describe them.</summary>
internal sealed class FakeMembership(params string[] names) : IClusterMembership
{
    public List<string> Ids => [.. Members.Select(m => m.Id.ToString())];

    public NodeId Self => Members[0].Id;

    public IReadOnlyList<NodeInfo> Members { get; } = [.. names.Select(name => new NodeInfo(NodeId.From(Guid.CreateVersion7()), name,
        new HashSet<NodeRole>(), NodeState.Active, "1.0.0", [], "linux", DateTimeOffset.UnixEpoch, default!))];

    public bool HasQuorum => true;

    public event Action<MembershipChange>? Changed
    {
        add { }
        remove { }
    }

    public event Action<bool>? QuorumChanged
    {
        add { }
        remove { }
    }
}
