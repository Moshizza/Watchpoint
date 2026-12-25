using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Reading;
using Watchpoint.Synoptics.Internal.Storage;
using TestIds = Watchpoint.Testing.Ids.TestIds;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Synoptics.Tests;

/// <summary>Synoptics with the real configuration drafts, validator and expression compiler, on a fake registry, types, files and store.</summary>
internal sealed class Harness : IDisposable
{
    public static readonly UserId Alice = TestIds.User(1);
    public static readonly UserId Bob = TestIds.User(2);
    public static readonly Guid PlanId = TestIds.Uuid(100);
    public static readonly Guid Layer = TestIds.Uuid(200);

    private readonly ServiceProvider _services;

    public Harness(SynopticsSettings? settings = null, Action<IServiceCollection>? configure = null)
    {
        BuildingA = Registry.AddLocation(1);
        Floor = Registry.AddLocation(2, BuildingA);
        BuildingB = Registry.AddLocation(3);
        Door = Registry.AddDevice(1, FakeTypes.Door, Floor);
        DoorB = Registry.AddDevice(2, FakeTypes.Door, BuildingB);

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        services.AddSingleton<ISecretVault>(new NoVault());
        services.AddSingleton<ISynopticStore>(Store);
        services.AddSingleton<IFileStore>(Files);
        services.AddSingleton<IFileReferences>(Files);
        services.AddSingleton<IConfigurationAuthorizer>(new AllowAll());
        services.AddSingleton<ISights>(Sights);
        services.AddWatchpointConfiguration();
        services.AddWatchpointModel();
        services.AddSingleton<IRegistryReader>(Registry);
        services.AddSingleton<ITypeCatalog>(new FakeTypes());
        services.AddSingleton<ITypeResources>(new FakeResources());
        services.AddWatchpointExpressions();
        services.AddWatchpointSynoptics(settings);
        configure?.Invoke(services);
        _services = services.BuildServiceProvider();
        SynopticsModule.RegisterSynopticTypes(_services);
    }

    public FakeRegistry Registry { get; } = new();

    public FakeFiles Files { get; } = new();

    public FakeSights Sights { get; } = new();

    public FakeStore Store { get; } = new();

    public LogCollector Logs { get; } = new();

    public LocationId BuildingA { get; }

    public LocationId Floor { get; }

    public LocationId BuildingB { get; }

    public DeviceId Door { get; }

    public DeviceId DoorB { get; }

    public IDraftService Drafts => _services.GetRequiredService<IDraftService>();

    public T Get<T>()
        where T : notnull => _services.GetRequiredService<T>();

    public IConfigurableObjectType Type(string name = "synoptics.document") => Get<IConfigObjectTypeRegistry>().Find(name)!;

    public IConfigApplier Applier => _services.GetServices<IConfigApplier>().Single(a => a.Module == "Synoptics");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A plan with one layer and the given elements.</summary>
    public static JsonObject Plan(params JsonObject[] elements) => new()
    {
        ["schemaVersion"] = 1,
        ["id"] = PlanId.ToString(),
        ["kind"] = "plan",
        ["name"] = new JsonObject { ["en"] = "Ground floor" },
        ["canvas"] = new JsonObject { ["width"] = 1920, ["height"] = 1080 },
        ["layers"] = new JsonArray(new JsonObject { ["id"] = Layer.ToString(), ["name"] = new JsonObject { ["en"] = "Devices" } }),
        ["elements"] = new JsonArray([.. elements]),
    };

    public static JsonObject Element(string type, long n, params (string Name, JsonNode? Value)[] fields)
    {
        var element = new JsonObject { ["id"] = TestIds.Uuid(1000 + n).ToString(), ["type"] = type, ["layer"] = Layer.ToString() };
        foreach (var (name, value) in fields)
        {
            element[name] = value;
        }

        return element;
    }

    public JsonObject DoorElement(long n = 1, DeviceId? device = null, double x = 100, params (string Name, JsonNode? Value)[] more) =>
        Element("device", n, [("device", (device ?? Door).Value.ToString()), ("x", x), ("y", 100), .. more]);

    public static JsonElement Json(JsonNode node) => JsonSerializer.SerializeToElement(node);

    /// <summary>Puts a document in a new draft of Alice and returns the problems of its entry.</summary>
    public async Task<IReadOnlyList<Problem>> ProblemsAsync(JsonObject document, EntryOperation operation = EntryOperation.Create, string type = "synoptics.document", Guid? id = null)
    {
        var draft = (await Drafts.CreateAsync(LocalizedName.Of("d"), Alice, Ct)).ShouldBeSuccess();
        var entry = new EntryRequest(new ConfigObjectRef(type, id ?? PlanId), operation, operation == EntryOperation.Create ? null : 1, Json(document));
        return (await Drafts.SetEntryAsync(draft.Id, Alice, draft.Version, entry, Ct)).ShouldBeSuccess().Problems;
    }

    /// <summary>Publishes entries the way the orchestrator applies them, without a database: the fake store takes no transaction.</summary>
    public async Task<IReadOnlyList<AppliedEntry>> ApplyAsync(long version, params DraftEntry[] entries)
    {
        var context = new ConfigApplyContext(Alice, ChangeSetId.From(TestIds.Uuid(5000 + version)), version, null);
        var applied = (await Applier.PrepareApplyAsync(entries, null!, null!, context, Ct)).ShouldBeSuccess();
        await Applier.CompleteApplyAsync(applied, context, Ct);
        return applied;
    }

    public static DraftEntry Entry(JsonObject? document, EntryOperation operation = EntryOperation.Create, Guid? id = null, string type = "synoptics.document") =>
        new(Guid.NewGuid(), new ConfigObjectRef(type, id ?? PlanId), operation, null, document is null ? null : Json(document), DateTimeOffset.UnixEpoch);

    public void Publish(JsonObject document, long version = 1) =>
        Store.Documents[("synoptics.document", PlanId)] = new StoredDocument("synoptics.document", PlanId, version, document.ToJsonString());

    public void Dispose() => _services.Dispose();
}
