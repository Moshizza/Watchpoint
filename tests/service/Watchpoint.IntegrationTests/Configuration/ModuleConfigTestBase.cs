using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Containers;
using Xunit;

using Watchpoint.Kernel.Values;
using Watchpoint.Synoptics.Internal.Reading;
namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>What the tests of the live documents and appliers share: a node with the modules a test names, users, and drafts that are published, refused or rolled back.</summary>
public abstract class ModuleConfigTestBase(PostgresContainerFixture postgres)
{
    private protected static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected const string UserPassword = "ValidPassword123!";

    private protected static async Task<UserId> UserAsync(ConnectionNode node, string login, bool administrator) =>
        (await node.Services.GetRequiredService<IUserDirectory>().CreateAsync(new NewUser(login, login, Administrator: administrator), UserPassword, new Watchpoint.Identity.Contracts.ChangeContext(null, "test"), Ct)).Value;

    private protected static Task<Result<SignInOutcome>> SignInAsync(ConnectionNode node, string login, ClientKind client = ClientKind.Web) => node.Services.GetRequiredService<IAuthenticationService>()
        .SignInLocalAsync(new SignInRequest(login, UserPassword, new ClientContext(client, login)), Ct);

    private protected Task<ConnectionNode> StartAsync(string name, params Watchpoint.Hosting.IWatchpointModule[] modules) => StartAsync(name, [], null, modules);

    private protected Task<ConnectionNode> StartAsync(string name, Dictionary<string, string?> settings, Action<IServiceCollection>? configure, params Watchpoint.Hosting.IWatchpointModule[] modules) =>
        ConnectionNode.StartAsync(postgres, "cfgmod-" + name, new NodeOptions([.. modules, new ConfigurationModule()], settings, services =>
        {
            services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>();
            services.AddSingleton<IConfigApplier, RefusingApplier>();
            configure?.Invoke(services);
        }, services =>
        {
            if (services.FirstOrDefault(d => d.ServiceType == typeof(ManualScheduler))?.ImplementationInstance is ManualScheduler manual)
            {
                services.AddSingleton<IConfigScheduler>(manual); // after the host's own
            }

            if (modules.Any(m => m is IdentityModule))
            {
                // The test API's stand-ins have no sessions: these nodes sign users in and end their sessions.
                services.AddSingleton<ISessionRegistry>(sp => sp.GetRequiredService<Watchpoint.Identity.Internal.Sessions.SessionRegistry>());
                services.AddSingleton<ITokenService, Watchpoint.Identity.Internal.Tokens.JwtTokenService>();
            }
        }), Ct);

    private protected static Task<Draft> DraftAsync(ConnectionNode node, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        DraftAsync(node, _alice, entries);

    private protected static async Task<Draft> DraftAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries)
    {
        var drafts = node.Services.GetRequiredService<IDraftService>();
        var types = node.Services.GetRequiredService<IConfigObjectTypeRegistry>();
        var draft = (await drafts.CreateAsync(LocalizedName.Of("Test"), owner, Ct)).Value;
        foreach (var (type, id, operation, json) in entries)
        {
            var live = operation == EntryOperation.Create ? null : await types.Find(type)!.LoadAsync(id, Ct);
            var content = json is null ? (JsonElement?)null : JsonDocument.Parse(json).RootElement.Clone();
            var result = await drafts.SetEntryAsync(draft.Id, owner, draft.Version, new EntryRequest(new ConfigObjectRef(type, id), operation, live?.Version, content), Ct);
            result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
            draft = result.Value.Draft;
        }

        return draft;
    }

    private protected static Task<Result<PublishOutcome>> TryPublishAsync(ConnectionNode node, Draft draft) =>
        node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, draft.Owner, draft.Version, null, null, Ct);

    private protected static Task PublishAsync(ConnectionNode node, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        PublishAsync(node, _alice, entries);

    private protected static async Task PublishAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries)
    {
        var draft = await DraftAsync(node, owner, entries);
        var result = await TryPublishAsync(node, draft);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + " " + string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)) + Environment.NewLine + node.Problems());
    }

    private protected static Task RollbackAsync(ConnectionNode node, long version) => RollbackAsync(node, _alice, version);

    private protected static async Task RollbackAsync(ConnectionNode node, UserId owner, long version)
    {
        var id = (await node.Services.GetRequiredService<IVersionService>().CreateRollbackDraftAsync(version, owner, restore: false, Ct)).Value;
        var draft = (await node.Services.GetRequiredService<IDraftService>().GetAsync(id, owner, Ct)).Value;
        var result = await TryPublishAsync(node, draft);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + Environment.NewLine + node.Problems());
    }

    private protected static Task RefuseLaterAsync(ConnectionNode node, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        RefuseLaterAsync(node, _alice, entries);

    /// <summary>Publishes the entries with one of a module that applies after every other one and refuses.</summary>
    private protected static async Task RefuseLaterAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries)
    {
        var types = node.Services.GetRequiredService<IConfigObjectTypeRegistry>();
        if (types.Find(RefusingType.Name) is null)
        {
            types.Register(new RefusingType());
        }

        var versions = await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct);
        var draft = await DraftAsync(node, owner, [.. entries, (RefusingType.Name, Guid.CreateVersion7(), EntryOperation.Create, "{}")]);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();

        var result = await TryPublishAsync(node, draft);

        result.Error.Code.Value.ShouldBe(ConfigurationErrors.EntryInvalid);
        (await node.Services.GetRequiredService<IDraftService>().GetAsync(draft.Id, owner, Ct)).Value.Status.ShouldBe(DraftStatus.Open);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(versions);
    }

    private protected static async Task<DeviceId> DoorAsync(ConnectionNode node, ConnectionId? connection = null)
    {
        var server = ServerId.New();
        var door = DeviceId.New();
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), connection ?? ConnectionId.New(), null, "srv-1", null, "Server",
                node.Root, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(new Device(door, new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), server, null, "door-1", null, "Door 1", node.Root, [],
                new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0)),
        ]), new Watchpoint.Registry.Contracts.ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        return door;
    }

    private protected static byte[] OnePixel()
    {
        using var bitmap = new SkiaSharp.SKBitmap(1, 1);
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
    }

    /// <summary>Scheduled publishes whose time comes when the test says so, not while the node restarts.</summary>
    private protected sealed class ManualScheduler : IConfigScheduler
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<CancellationToken, ValueTask>> _pending = new(StringComparer.Ordinal);

        public IDisposable At(string key, DateTimeOffset instant, Func<CancellationToken, ValueTask> callback)
        {
            _pending[key] = callback;
            return new Handle();
        }

        public ValueTask FireAsync(CancellationToken ct) => _pending.Values.Single()(ct);

        private sealed class Handle : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class RefusingType : IConfigurableObjectType
    {
        public const string Name = "test.refusing";

        public string Type => Name;

        public string Module => "Test";

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.publish");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult<ConfigDocument?>(null);

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];
    }

    private sealed class RefusingApplier : IConfigApplier
    {
        public string Module => "Test";

        public Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
            ConfigApplyContext context, CancellationToken ct) =>
            Task.FromResult<Result<IReadOnlyList<AppliedEntry>>>(Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "refused")));

        public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => ValueTask.CompletedTask;
    }

    private protected sealed class SeesAll : ISights
    {
        public ISight Of(UserId user, Watchpoint.Identity.Contracts.ClientKind? client = null, bool administrator = false) =>
            new RightsSights(null!, TimeProvider.System).Of(user, administrator: true);
    }
}
