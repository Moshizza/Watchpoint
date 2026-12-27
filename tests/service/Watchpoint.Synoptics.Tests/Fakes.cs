using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Synoptics.Internal.Reading;
using Watchpoint.Synoptics.Internal.Storage;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Synoptics.Tests;

internal sealed class FakeRegistry : IRegistryReader
{
    public Dictionary<LocationId, Location> Locations { get; } = [];

    public Dictionary<DeviceId, Device> Devices { get; } = [];

    public long Revision => 1;

    public Site Site => throw new NotSupportedException();

    /// <summary>Gets how often a device was read.</summary>
    public int DeviceReads { get; private set; }

    public event EventHandler<RegistryChangedEventArgs>? Changed;

    public void Remove(DeviceId device) => Devices.Remove(device);

    public void RaiseChanged() => Changed?.Invoke(this, new RegistryChangedEventArgs(new RegistryChangeBatch([]), new ChangeContext(null, "test")));

    public LocationId AddLocation(long n, LocationId? parent = null)
    {
        var id = Watchpoint.Testing.Ids.TestIds.Location(n);
        var names = LocalizedName.Of("Place " + n);
        Locations[id] = new Location(id, parent, names, LocationKind.Building, "/" + n, 0, null, null, null, 0, 1);
        return id;
    }

    public DeviceId AddDevice(long n, TypeRef type, LocationId location)
    {
        var id = Watchpoint.Testing.Ids.TestIds.Device(n);
        Devices[id] = new Device(id, type, Watchpoint.Testing.Ids.TestIds.Server(1), null, "d" + n, null, "Device " + n, location, [],
            new Dictionary<string, Watchpoint.Kernel.Values.WpValue>(), new Dictionary<CustomFieldId, Watchpoint.Kernel.Values.WpValue>(),
            new HashSet<CapabilityId>(), null, true, false, false, DateTimeOffset.UnixEpoch, 1);
        return id;
    }

    public Result<Location> GetLocation(LocationId id) => Locations.TryGetValue(id, out var l) ? l : Error.NotFound("registry.location.not_found");

    public IReadOnlyList<Location> GetAncestors(LocationId id)
    {
        List<Location> ancestors = [];
        for (var parent = Locations.GetValueOrDefault(id)?.ParentId; parent is { } p; parent = Locations.GetValueOrDefault(p)?.ParentId)
        {
            ancestors.Insert(0, Locations[p]);
        }

        return ancestors;
    }

    public Result<Device> GetDevice(DeviceId id)
    {
        DeviceReads++;
        return Devices.TryGetValue(id, out var d) ? d : Error.NotFound("registry.device.not_found");
    }

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page) => new(
        [.. Devices.Values.Where(d => (query.LocationsSubtree is not { } within || within.Any(l => d.LocationId == l || GetAncestors(d.LocationId).Any(a => a.Id == l)))
            && (query.Types is not { } wanted || wanted.Contains(d.Type.Id)))], null);

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();
}

/// <summary>One type, <c>test.door</c>: the property <c>doorPosition.position</c> (an enum) and the command <c>lock.unlock</c> with a <c>seconds</c> number.</summary>
internal sealed class FakeTypes : ITypeCatalog
{
    public static readonly TypeRef Door = new(TypeId.FromTrusted("test.door"), new SemVersion(1, 0, 0));

    private readonly DeviceTypeDefinition _door = Build();

    public long Revision => 1;

    public event EventHandler<CatalogChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public Result<DeviceTypeDefinition> Get(TypeRef type) => type.Id == Door.Id ? _door : Error.NotFound("model.type.not_found");

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [_door];

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();

    private static DeviceTypeDefinition Build()
    {
        static ParameterSchema Schema(string json) => new(JsonDocument.Parse(json).RootElement.Clone());
        var position = PropertyPath.FromTrusted("doorPosition.position");
        var unlock = CommandPath.FromTrusted("lock.unlock");
        var none = Schema("""{"type":"object","properties":{}}""");
        return new DeviceTypeDefinition
        {
            Ref = Door,
            Role = TypeRole.Device,
            Category = Category.AccessControl,
            Source = "standard",
            Lineage = [Door],
            Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>(),
            Properties = new Dictionary<PropertyPath, PropertyDefinition>
            {
                [position] = new(position, "enum", [new EnumValueDefinition("open", Severity.Normal), new EnumValueDefinition("closed", Severity.Normal)], null, null,
                    null, null, null, null, false, new HistoryPolicy("onChange"), null, null, null),
            },
            Commands = new Dictionary<CommandPath, CommandDefinition>
            {
                [unlock] = new(unlock, Schema("""{"type":"object","properties":{"seconds":{"type":"integer","minimum":1,"maximum":60}},"additionalProperties":false}"""),
                    Risk.Normal, new Dictionary<string, IReadOnlyDictionary<string, Risk>>(), TimeSpan.FromSeconds(5), false, false, null),
            },
            Events = new Dictionary<EventPath, EventDefinition>(),
            Attributes = none,
            AllowedChildTypes = [],
            LicenceClass = LicenceClass.Full,
            Display = new TypeDisplay("door", "test.door", "health.connectivity"),
            StateOverrides = [],
            DefaultAlarmRules = [],
            DefaultLinks = [],
        };
    }
}

internal sealed class FakeFiles : IFileStore, IFileReferences
{
    private readonly Dictionary<Guid, (string Category, string ContentType)> _files = [];

    public Dictionary<(string Module, string Type, Guid Entity), IReadOnlyList<FileRef>> References { get; } = [];

    public Dictionary<Guid, UserId> Senders { get; } = [];

    public Dictionary<Guid, byte[]> Contents { get; } = [];

    public Dictionary<Guid, string> Names { get; } = [];

    /// <summary>Files whose content cannot be opened: the store throws.</summary>
    public HashSet<Guid> Failing { get; } = [];

    public int Opens { get; set; }

    /// <summary>Gets how often the facts of a file were read.</summary>
    public int InfoReads { get; private set; }

    public Guid Put(byte[] content, string contentType, string category = "synoptic.plan", UserId? by = null, string name = "f")
    {
        var id = Add(category, contentType, by);
        Contents[id] = content;
        Names[id] = name;
        return id;
    }

    public Guid Add(string category = "synoptic.plan", string contentType = "image/png", UserId? by = null)
    {
        var id = Guid.CreateVersion7();
        if (by is { } sender)
        {
            Senders[id] = sender;
        }

        _files[id] = (category, contentType);
        return id;
    }

    public void Remove(Guid id) => _files.Remove(id);

    public IReadOnlyList<Guid> Of(string type, Guid entity) => [.. References.GetValueOrDefault(("synoptics", type, entity), []).Select(r => r.File.Value)];

    public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct)
    {
        InfoReads++;
        return Task.FromResult(_files.TryGetValue(id.Value, out var file)
            ? (Result<FileInfo>)new FileInfo(id, Names.GetValueOrDefault(id.Value, "f"), file.ContentType, Contents.TryGetValue(id.Value, out var bytes) ? bytes.Length : 1, new string('0', 64), new FileCategory(file.Category, "synoptics", 1, new HashSet<string>()),
                Senders.TryGetValue(id.Value, out var sender) ? sender : null, "test", DateTimeOffset.UnixEpoch, null, new Dictionary<string, string>(), FileState.Available)
            : Error.NotFound("files.file.not_found"));
    }

    public Task<Result> ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references,
        DbConnection? connection, DbTransaction? transaction, CancellationToken ct)
    {
        References[(ownerModule, entityType, entityId)] = references;
        return Task.FromResult(Result.Success());
    }

    public Task<Result> AddAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> RemoveAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<Watchpoint.Files.Contracts.FileInfo>> FilesOfAsync(string ownerModule, string entityType, Guid entityId, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct) => Task.FromResult<IReadOnlyList<FileRef>>([.. References.Values.SelectMany(r => r).Where(r => r.File == file)]);

    public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        var id = Put(copy.ToArray(), file.ContentType!, file.Category, file.CreatedBy, file.Name);
        return (await GetInfoAsync(FileId.From(id), ct)).Value;
    }

    public async Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct)
    {
        Opens++;
        if (Failing.Contains(id.Value))
        {
            throw new IOException("The disk gave up.");
        }

        if (!Contents.TryGetValue(id.Value, out var bytes))
        {
            return Error.NotFound("files.file.not_found");
        }

        var info = (await GetInfoAsync(id, ct)).Value;
        // As the real store: the range asked for, on a stream that cannot seek.
        var offset = (int)(range?.Offset ?? 0);
        var length = (int)Math.Min(range?.Length ?? bytes.Length - offset, bytes.Length - offset);
        return offset > bytes.Length ? Error.NotFound("files.content.range_invalid") : new FileContent(info, new Unseekable(bytes, offset, length), offset, length);
    }

    public async Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct)
    {
        List<FileInfo> found = [];
        foreach (var id in _files.Where(f => f.Value.Category == category).Select(f => f.Key))
        {
            found.Add((await GetInfoAsync(FileId.From(id), ct)).Value);
        }

        return found;
    }

    public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The published documents in memory; the connection and transaction of a publish are not used.</summary>
internal sealed class FakeStore : ISynopticStore
{
    public Dictionary<(string Type, Guid Id), StoredDocument> Documents { get; } = [];

    /// <summary>Makes every read of a document fail, as a database that does not answer.</summary>
    public bool Down { get; set; }

    /// <summary>Holds the reads of documents until it completes.</summary>
    public Task Gate { get; set; } = Task.CompletedTask;

    private int _loads;

    public int Loads => Volatile.Read(ref _loads);

    public Task<IReadOnlyList<StoredDocument>> LoadManyAsync(string type, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoredDocument>>([.. ids.Select(id => Documents.GetValueOrDefault((type, id))).OfType<StoredDocument>()]);

    public async Task<StoredDocument?> LoadAsync(string type, Guid id, CancellationToken ct)
    {
        Interlocked.Increment(ref _loads);
        await Gate;
        return Down ? throw new TimeoutException("down") : Documents.GetValueOrDefault((type, id));
    }

    public async IAsyncEnumerable<StoredDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var document in Documents.Values.Where(d => d.Type == type).OrderBy(d => d.Id))
        {
            yield return document;
        }
    }

    public Task<IReadOnlyList<StoredSummary>> SummariesAsync(IReadOnlyCollection<Guid>? ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<StoredSummary>>(
        [.. Documents.Values.Where(d => d.Summary is not null && (ids is null || ids.Contains(d.Id))).OrderBy(d => d.Id).Select(d => new StoredSummary(d.Id, d.Version, d.Summary!))]);

    public Task<IReadOnlyList<StoredStamp>> StampsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<StoredStamp>>(
        [.. Documents.Values.Where(d => d.Summary is not null).Select(d => new StoredStamp(d.Id, d.Version, DateTimeOffset.UnixEpoch))]);

    public Task<byte[]?> ThumbnailAsync(Guid id, CancellationToken ct) => Task.FromResult(Documents.GetValueOrDefault(("synoptics.document", id))?.Thumbnail);

    public Task WriteAsync(IReadOnlyList<StoredDocument> upserts, IReadOnlyList<(string Type, Guid Id)> deletes, DbConnection connection, DbTransaction transaction,
        CancellationToken ct)
    {
        foreach (var key in deletes)
        {
            Documents.Remove(key);
        }

        foreach (var document in upserts)
        {
            Documents[(document.Type, document.Id)] = document;
        }

        return Task.CompletedTask;
    }
}

internal sealed class AllowAll : IConfigurationAuthorizer
{
    public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
}

/// <summary>Plans hold no secrets: the vault is never asked.</summary>
internal sealed class NoVault : ISecretVault
{
    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>What a user sees: everything until a test narrows it.</summary>
internal sealed class FakeSight : ISight
{
    public HashSet<DeviceId>? Devices { get; set; }

    public HashSet<LocationId>? Locations { get; set; }

    public HashSet<LocationId?>? Covered { get; set; }

    public HashSet<DeviceId>? Commandable { get; set; }

    public bool Automations { get; set; } = true;

    public bool Looking { get; set; } = true;

    public bool Browses() => Looking;

    public HashSet<LocationId?>? Configured { get; set; }

    public bool Sees(DeviceId device) => Devices?.Contains(device) ?? true;

    public bool SeesLocation(LocationId location) => Locations?.Contains(location) ?? true;

    public bool Covers(LocationId? location) => Covered?.Contains(location) ?? true;

    public bool MayCommand(DeviceId device, string command) => Commandable?.Contains(device) ?? true;

    public bool MayRunAutomations() => Automations;

    public bool Configures(LocationId? location, bool change) => Configured?.Contains(location) ?? true;

    public bool KnowsAsEditor(DeviceId device) => Sees(device);

    public bool KnowsLocationAsEditor(LocationId location) => SeesLocation(location);
}

internal sealed class FakeSights : ISights
{
    public Dictionary<UserId, FakeSight> Users { get; } = [];

    public FakeSight For(UserId user) => Users.TryGetValue(user, out var sight) ? sight : Users[user] = new FakeSight();

    public ISight Of(UserId user, Watchpoint.Identity.Contracts.ClientKind? client = null, bool administrator = false) => For(user);
}

internal sealed class FakeResources : ITypeResources
{
    public ReadOnlyMemory<byte> GetTranslationBundle(string culture, out string etag) => throw new NotSupportedException();

    public Result<ReadOnlyMemory<byte>> GetSymbol(string symbolId, OverallState state) => throw new NotSupportedException();

    public IReadOnlyList<string> ListSymbols() => ["ac.door"];
}

internal sealed class Unseekable(byte[] bytes, int offset, int length) : MemoryStream(bytes, offset, length, writable: false)
{
    public override bool CanSeek => false;

    public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();

    public override long Position { get => base.Position; set => throw new NotSupportedException(); }
}
