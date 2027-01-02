using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Watchpoint.Licensing.Tests.Internal.Requests;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>
/// One reason for which a site is restricted when it lasts (the table of spec LIC §10): how it begins, how it is repaired and
/// how long its time of grace is.
/// </summary>
internal sealed record Reason(LicenceIssueKind Kind, int Days, Func<SiteNode, Task> BeginAsync, Func<SiteNode, Task> RepairAsync)
{
    /// <summary>The finding is about one node, not about the site.</summary>
    public bool OfNode { get; init; }

    /// <summary>The licence is a subscription, or checked online: only then the reason exists.</summary>
    public bool Subscription { get; init; }

    public bool Online { get; init; }

    public bool Cluster { get; init; }

    public static readonly IReadOnlyList<Reason> All =
    [
        new(LicenceIssueKind.TemporaryOveruse, 30, n => n.Site.UseAsync(LicensedSite.Units + 1), n => n.Site.UseAsync(LicensedSite.Units)),
        new(LicenceIssueKind.TermExpired, 30, n => n.Site.PassAsync(n.Site.TermEnd - n.Site.Time.GetUtcNow() + TimeSpan.FromSeconds(1)), n => n.RenewAsync()) { Subscription = true },

        // Counted from the last check-in: announced on day 23, restricted after day 30.
        new(LicenceIssueKind.OnlineValidationOverdue, 7, n => n.Site.PassAsync(n.Site.LastCheckIn.AddDays(23) - n.Site.Time.GetUtcNow()), n => n.Site.CheckInAsync()) { Online = true },
        new(LicenceIssueKind.FootprintMismatch, 14, n => n.MoveAsync(FakeFootprintCollector.NonMatchingFootprint), n => n.MoveAsync(FakeFootprintCollector.MatchingFootprint)) { OfNode = true },
        new(LicenceIssueKind.NodeNotLicensed, 14, n => n.MoveAsync(FakeFootprintCollector.NonMatchingFootprint), n => n.MoveAsync(FakeFootprintCollector.MatchingFootprint)) { OfNode = true, Cluster = true },
        new(LicenceIssueKind.Tampered, 7, n => n.Site.ReplaceInLicenceAsync("watchpoint-licence/1", ""), n => n.RenewAsync()),
        new(LicenceIssueKind.RecordsLost, 14, n => n.LoseRecordsAsync(), n => n.RenewAsync()),
        new(LicenceIssueKind.LicenceOutdated, 14, n => n.Site.LoseLicencesAsync(), async n => (await n.ImportAsync(n.Site.Licence)).ShouldBeSuccess()),
        new(LicenceIssueKind.Unverifiable, 14, n => n.Site.ReplaceInLicenceAsync(LicenceDbFixtures.KeyId, "lic-other"), n => n.Site.ReplaceInLicenceAsync("lic-other", LicenceDbFixtures.KeyId)),
    ];

    public static Reason Of(LicenceIssueKind kind) => All.Single(r => r.Kind == kind);
}

/// <summary>A licensed site: what its nodes share, and a true time that the clock of a node may differ from.</summary>
internal sealed class LicensedSite : IDisposable
{
    public const int Units = 10;

    private static readonly TypeRef _door = new(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0));

    private readonly List<SiteNode> _nodes = [];
    private int _version;

    /// <summary>The licence that was made last.</summary>
    public string Licence { get; private set; } = "";

    public IReadOnlyList<SiteNode> Nodes => _nodes;

    private LicensedSite(bool subscription, bool online, bool cluster)
    {
        (Subscription, Online) = (subscription, online);
        Database = new TestLicensingDbContextFactory(Time);
        Classes.Classes[_door] = LicenceClass.Full;
        Members = cluster ? new FakeMembership("a", "b") : null;
        TermEnd = Time.GetUtcNow().AddDays(60);
    }

    public FakeTimeProvider Time { get; } = TestTime.CreateProvider();

    public TestLicensingDbContextFactory Database { get; }

    public FakeSecretVault Vault { get; } = new();

    public FakeRegistryReader Registry { get; } = new();

    public FakeDeviceCounts Stored => field ??= new FakeDeviceCounts(Registry, _door);

    public FakeLicenceClassResolver Classes { get; } = new();

    public FakeMembership? Members { get; }

    public FakeSessionRegistry Sessions { get; } = new();

    public FakeMobileUserSightings Mobile { get; } = new();

    public FakeUserDirectory Users { get; } = new();

    public FakeRemoteHostsSource RemoteHosts { get; } = new();

    public FakeFeatureUsageSource Features { get; } = new();

    /// <summary>The day of the commit of the version that runs; none when the build does not know it.</summary>
    public DateOnly? ReleasedOn { get; set; } = new(2026, 1, 1);

    /// <summary>The last day of support of the next perpetual licence; none without an end.</summary>
    public DateOnly? Perpetual { get; set; }

    private string PerpetualJson => Perpetual is { } until ? $$"""{"kind":"perpetual","supportUntil":"{{until:yyyy-MM-dd}}"}""" : """{"kind":"perpetual"}""";

    /// <summary>The edition of the next licence.</summary>
    public string Edition { get; set; } = "professional";

    /// <summary>What the next licence includes besides its edition.</summary>
    public string[] LicensedFeatures { get; set; } = [];

    /// <summary>What the licence says besides its device units and nodes, as members of its quotas.</summary>
    public string MoreQuotas { get; set; } = "";

    public DateTimeOffset TermEnd { get; private set; }

    /// <summary>The last check-in, or the import of the licence.</summary>
    public DateTimeOffset LastCheckIn { get; private set; }

    private bool Subscription { get; }

    public bool NamesKeys { get; set; }

    /// <summary>The installation that the next licence names.</summary>
    public Guid LicensedInstallation { get; set; } = ImportHarness.Site;

    private bool Online { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A site in which each of the reasons can happen, with its first node; nothing is wrong yet.</summary>
    public static async Task<(LicensedSite Site, SiteNode Node)> CreateAsync(params Reason[] reasons)
    {
        var site = new LicensedSite(reasons.Any(r => r.Subscription), reasons.Any(r => r.Online), reasons.Any(r => r.Cluster));
        await site.UseAsync(Units);
        var node = await site.AddNodeAsync(0);
        await node.RenewAsync();
        if (site.Members is not null)
        {
            await site.AddNodeAsync(1);
        }

        (await node.EvaluateAsync()).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
        return (site, node);
    }

    /// <summary>A site whose licence names the key in the chip of each node, as the request for it did.</summary>
    public static async Task<(LicensedSite Site, SiteNode Node)> CreateWithKeysAsync(params string[] keys)
    {
        var site = new LicensedSite(subscription: false, online: false, cluster: keys.Length > 1) { NamesKeys = true };
        await site.UseAsync(Units);
        foreach (var (index, key) in keys.Index())
        {
            var node = await site.AddNodeAsync(index);
            node.Chip.Key = key;
            await node.MoveAsync(FakeFootprintCollector.MatchingFootprint);
        }

        await site.Nodes[0].RenewAsync();
        (await site.Nodes[0].EvaluateAsync()).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
        return (site, site.Nodes[0]);
    }

    public async Task<SiteNode> AddNodeAsync(int index)
    {
        var node = new SiteNode(this, Members?.Ids[index] ?? "node-" + index.ToString(CultureInfo.InvariantCulture));
        _nodes.Add(node);
        await node.MoveAsync(FakeFootprintCollector.MatchingFootprint);
        return node;
    }

    /// <summary>A second machine that runs as the first node.</summary>
    public async Task<SiteNode> AddTwinAsync()
    {
        var twin = new SiteNode(this, _nodes[0].Id);
        _nodes.Add(twin);
        await twin.MoveAsync(FakeFootprintCollector.MatchingFootprint);
        return twin;
    }

    public Task PassAsync(TimeSpan time)
    {
        Time.Advance(time);
        return Task.CompletedTask;
    }

    /// <summary>The site has so many device units.</summary>
    public Task UseAsync(int units)
    {
        Registry.Devices.Clear();
        Registry.Devices.AddRange(Enumerable.Range(0, units).Select(_ => FakeRegistryReader.MakeDevice(type: _door)));
        return Task.CompletedTask;
    }

    /// <summary>The next version of the licence, issued now; a subscription has a new term.</summary>
    public string NextLicence()
    {
        static string Text(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        if (TermEnd < Time.GetUtcNow())
        {
            TermEnd = Time.GetUtcNow().AddDays(60);
        }

        LastCheckIn = Time.GetUtcNow();
        return Licence = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(
            issuedAt: Text(Time.GetUtcNow()),
            type: Online ? "onlineValidated" : "hardwareBound",
            installationId: LicensedInstallation.ToString(),
            edition: Edition,
            featuresJson: JsonSerializer.Serialize(LicensedFeatures),
            modelJson: Subscription ? $$"""{"kind":"subscription","termEnd":"{{Text(TermEnd)}}"}""" : PerpetualJson,
            quotasJson: $$"""{"deviceUnits":{{Units}},"nodes":2{{MoreQuotas}}}""",
            version: ++_version,
            nodesJson: NamesKeys ? JsonSerializer.Serialize(_nodes.Select(n => n.Named), JsonSerializerOptions.Web) : null));
    }

    public async Task ReplaceInLicenceAsync(string from, string to)
    {
        await using var db = Database.CreateDbContext();
        var row = await db.Licences.AsTracking().SingleAsync(l => l.Current, Ct);
        row.Document.ShouldContain(from);
        row.Document = row.Document.Replace(from, to, StringComparison.Ordinal);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The licences of the database are those of an earlier day.</summary>
    /// <param name="kept">How many there were.</param>
    public async Task LoseLicencesAsync(int kept = 0)
    {
        await using var db = Database.CreateDbContext();
        var rows = (await db.Licences.AsTracking().ToListAsync(Ct)).OrderBy(l => l.ImportedAt).ThenBy(l => l.Id).ToList();
        db.Licences.RemoveRange(rows.Skip(kept));
        await db.SaveChangesAsync(Ct);
        foreach (var row in rows.Take(kept))
        {
            row.Current = row == rows[kept - 1];
        }

        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The first node checks in, and the portal accepts it.</summary>
    public async Task CheckInAsync()
    {
        LastCheckIn = await _nodes[0].Records.CheckedInAsync(Ct);
        await using var db = Database.CreateDbContext();
        var row = await db.CheckIns.AsTracking().SingleOrDefaultAsync(Ct);
        if (row is null)
        {
            row = new CheckInRecord { Id = 1, LicenceId = "LIC-2026-000123" };
            db.CheckIns.Add(row);
        }

        row.LastSuccessAt = LastCheckIn;
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The site as an older version would have it: only its rows, its files and no key.</summary>
    /// <param name="knowsEnd">Whether that version kept when a time of grace ends.</param>
    public async Task GoBackToOldVersionAsync(bool knowsEnd = true)
    {
        var record = await OldVersion.ReadAsync(Database);
        await OldVersion.WriteRowsAsync(Database, record, knowsEnd);
        Vault.Secrets.Clear();
        foreach (var node in _nodes)
        {
            node.GoBackToOldVersion(record);
        }
    }

    public void Dispose()
    {
        foreach (var node in _nodes)
        {
            node.Dispose();
        }

        Database.Dispose();
    }
}

/// <summary>A node of a <see cref="LicensedSite"/>: its hardware, its clock, its files and what it knows since its start.</summary>
internal sealed class SiteNode : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-lic-site-" + Guid.NewGuid().ToString("N"));
    private readonly string _id;
    private readonly Hardware _hardware = new();
    private readonly NodeFootprints _footprints;
    private readonly ChipKeys _keys;
    private LicenceImporter _importer = null!;

    public SiteNode(LicensedSite site, string id)
    {
        (Site, _id, Clock, Machine) = (site, id, new NodeClock(site.Time), new FakeMachine(site.Time));
        Directory.CreateDirectory(_folder);
        _keys = new ChipKeys(Chip, _hardware, Clock, NullLogger<ChipKeys>.Instance);
        _footprints = new NodeFootprints(site.Database, _hardware, Clock, new LicensingOptions { NodeId = id }, _keys);
        Restart();
    }

    public LicensedSite Site { get; }

    public string Id => _id;

    public FakeChip Chip { get; } = new();

    /// <summary>The entry of this node in a licence that is made now.</summary>
    public NodeFootprint Named => new(_id, _hardware.Now, Chip.Fault is null ? Chip.Key : null);

    public NodeClock Clock { get; }

    public FakeMachine Machine { get; }

    /// <summary>What the node keeps without the database; empty for a new server.</summary>
    public FakeBootstrapStore Store { get; } = new();

    public RecordingAudit Audit { get; } = new();

    public LicenceRecords Records { get; private set; } = null!;

    public string RecordFile => Path.Combine(_folder, "licensing", "record.json");

    public LicenceClock Time => Records.Clock;

    public LicenceValidator Validator { get; private set; } = null!;

    public LicenceGuard Guard { get; private set; } = null!;

    public UsageCalculator Usage { get; private set; } = null!;

    public SeatGuard Seats { get; private set; } = null!;

    /// <summary>Makes the next import stop right after its row is stored.</summary>
    public void StopNextImport() => _importer.AfterStore = () =>
    {
        _importer.AfterStore = null;
        throw new InvalidOperationException("The service stops.");
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The node stops and starts: only its files and the database are left.</summary>
    public void Restart(IDbContextFactory<LicensingDbContext>? database = null)
    {
        Stop();
        database ??= Site.Database;
        Records = LicenceDbFixtures.Records(database, _folder, Clock, Site.Vault, Store, _id, ImportHarness.Site, Machine, Audit);
        Usage = new UsageCalculator(Site.Registry, Site.Classes, Site.Sessions, Site.Mobile, Site.RemoteHosts,
            Site.Features, Clock, cluster: Site.Members, users: Site.Users, records: Records);
        Validator = new LicenceValidator(database, _hardware, Records, Usage, new InstallationIdProvider(ImportHarness.Site, Path.Combine(_folder, "installation-id")),
            new Release(Site), Clock, NullLogger<LicenceValidator>.Instance, LicenceDbFixtures.Trusted, trial: false, options: new LicensingOptions { NodeId = _id }, footprints: _footprints, cluster: Site.Members,
            second: new SecondCount(Site.Stored, Site.Classes), chip: _keys, clients: new ClientAddresses(Site.Sessions, Clock));
        Guard = new LicenceGuard(Validator, LicenceDbFixtures.Trusted);
        Seats = new SeatGuard(Guard, () => Site.Sessions, () => Usage);
        _importer = new LicenceImporter(database, Validator, Records, LicenceDbFixtures.Trusted, new RecordingAudit(), Clock, NullLogger<LicenceImporter>.Instance);
    }

    /// <summary>What the licence does while the node starts.</summary>
    public Task StartAsync() => new ValidationScheduler(Validator, new LicensingOptions { NodeId = _id }, Clock, NullLogger<ValidationScheduler>.Instance, _footprints, Site.Members).RunAtStartAsync(Ct);

    public Task<LicenceStatus> EvaluateAsync() => Validator.ValidateAsync(Ct);

    /// <summary>The row of the record is an earlier one, as after a restore.</summary>
    public async Task PutBackAsync(SiteRecord record)
    {
        await using var db = Site.Database.CreateDbContext();
        var row = await db.Records.AsTracking().SingleAsync(Ct);
        var key = RecordKey.Of(Site.Vault.Secrets.Single().Value.Value);
        (row.Count, row.Document) = (record.Count, JsonSerializer.Serialize(
            SignedText.Sign(key, "site", JsonSerializer.Serialize(record, LicensingJsonContext.Default.SiteRecord)), LicensingJsonContext.Default.SignedText));
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The node runs for some time without the database, and tries to evaluate every two hours.</summary>
    public async Task<LicenceStatus> RunAwayAsync(TimeSpan time)
    {
        for (var left = time; left > TimeSpan.Zero; left -= TimeSpan.FromHours(2))
        {
            await Should.ThrowAsync<InvalidOperationException>(EvaluateAsync);
            Site.Time.Advance(left < TimeSpan.FromHours(2) ? left : TimeSpan.FromHours(2));
        }

        await Should.ThrowAsync<InvalidOperationException>(EvaluateAsync);
        return new LicenceGate(Validator, Clock).Status;
    }

    /// <summary>The node has other hardware and says so to the others, as it does before each evaluation.</summary>
    public Task MoveAsync(Footprint hardware, FootprintReading? reading = null)
    {
        _hardware.Now = hardware;
        _hardware.Reading = reading;
        return _footprints.RecordAsync(Ct);
    }

    /// <summary>The disk that a request names for this node.</summary>
    public async Task<string?> NamedDiskAsync() => (await _footprints.ReadAsync([_id], Ct))[_id].Footprint.Get(FootprintComponentKind.Disk);

    /// <summary>The clock was ahead by so much for a day, so that it counted, and is right again.</summary>
    public async Task WrongClockAsync(TimeSpan ahead)
    {
        Clock.Ahead = ahead;
        await EvaluateAsync();
        Site.Time.Advance(LicenceClock.Hold);
        await EvaluateAsync();
        Clock.Ahead = TimeSpan.Zero;
    }

    public void GoBackToOldVersion(SiteRecord record)
    {
        Store.Values.Clear();
        if (!File.Exists(RecordFile))
        {
            return;
        }

        var node = JsonNode.Parse((string)JsonNode.Parse(File.ReadAllText(RecordFile))!["text"]!)!;
        OldVersion.WriteFiles(_folder, record, JsonSerializer.Deserialize(node["status"]!.ToJsonString(), LicensingJsonContext.Default.StoredStatus));
    }

    /// <summary>Every copy of the record is gone; the key and the rest stay.</summary>
    public async Task LoseRecordsAsync()
    {
        await using var db = Site.Database.CreateDbContext();
        (await db.Records.ExecuteDeleteAsync(Ct)).ShouldBe(1);
        File.Delete(RecordFile);
        Store.Values.TryRemove(RecordKeys.LocalRecord, out _).ShouldBeTrue();
    }

    /// <summary>Another server takes the place of this one: nothing of its disk is left.</summary>
    public void LoseDisk()
    {
        Directory.Delete(_folder, recursive: true);
        Directory.CreateDirectory(_folder);
        Store.Values.Clear();
        Machine.Start();
        Restart();
    }

    /// <summary>The server is switched off for some time and starts again.</summary>
    public void Off(TimeSpan time, IDbContextFactory<LicensingDbContext>? database = null)
    {
        Site.Time.Advance(time);
        Machine.Start();
        Restart(database);
    }

    public Task<Result<ImportedLicence>> ImportAsync(string licence) => _importer.ImportAsync(licence, UserId.New(), Ct);

    public async Task RenewAsync() => (await ImportAsync(Site.NextLicence())).ShouldBeSuccess();

    public void Dispose()
    {
        Stop();
        Directory.Delete(_folder, recursive: true);
    }

    private void Stop()
    {
        _importer?.Dispose();
        Validator?.Dispose();
        Records?.Dispose();
    }

    private sealed class Hardware : IFootprintCollector
    {
        public Footprint Now { get; set; } = FakeFootprintCollector.MatchingFootprint;

        public FootprintReading? Reading { get; set; }

        public Result<FootprintReading> Collect() => Reading ?? FootprintReading.Of(Now);

        public VirtualisationKind Virtualisation() => VirtualisationKind.None;
    }

    private sealed class Release(LicensedSite site) : IReleaseDateProvider
    {
        public DateOnly? GetReleaseDate() => site.ReleasedOn;
    }
}

/// <summary>The devices of the database: those of the registry, and some more.</summary>
internal sealed class FakeDeviceCounts(FakeRegistryReader registry, TypeRef door) : IRegistryDeviceCounts
{
    public int More { get; set; }

    public bool Away { get; set; }

    public Task<IReadOnlyDictionary<TypeRef, int>> CountEnabledAsync(CancellationToken ct) => Away
        ? throw new InvalidOperationException("The registry is away.")
        : Task.FromResult<IReadOnlyDictionary<TypeRef, int>>(new Dictionary<TypeRef, int> { [door] = registry.Devices.Count + More });
}

/// <summary>A database that does not answer.</summary>
internal sealed class Away : IDbContextFactory<LicensingDbContext>
{
    public LicensingDbContext CreateDbContext() => throw new InvalidOperationException("The database is away.");
}

/// <summary>The clock of one node: the true time, or ahead of it.</summary>
internal sealed class NodeClock(TimeProvider time) : TimeProvider
{
    public TimeSpan Ahead { get; set; }

    public override DateTimeOffset GetUtcNow() => time.GetUtcNow() + Ahead;

    public override long GetTimestamp() => time.GetTimestamp();

    public override long TimestampFrequency => time.TimestampFrequency;
}

/// <summary>The machine of a node: it runs on while the service restarts.</summary>
internal sealed class FakeMachine(TimeProvider time) : IMachineRun
{
    private int _boot = 1;
    private long _start = time.GetTimestamp();

    /// <summary>Whether the system says which start it is.</summary>
    public bool Known { get; set; } = true;

    public bool Certain { get; set; } = true;

    public string? Boot => Known ? _boot.ToString(CultureInfo.InvariantCulture) : null;

    public TimeSpan Uptime => time.GetElapsedTime(_start);

    /// <summary>It starts again; where that is not certain, the system says the same number as before.</summary>
    public void Start() => (_boot, _start) = (Certain ? _boot + 1 : _boot, time.GetTimestamp());
}
