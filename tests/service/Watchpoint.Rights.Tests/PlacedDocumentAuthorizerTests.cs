using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Shouldly;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>Documents that say where they are (CFG §4 <c>LocationProperty</c>): grants limited to locations apply to them.</summary>
public sealed class PlacedDocumentAuthorizerTests : IDisposable
{
    private const string Type = "test.plan";

    private static readonly PermissionCode _edit = PermissionCode.FromTrusted("config.synoptics.edit");

    private readonly Harness _h = new();
    private readonly PlacedType _type = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RGT_U_134_A_grant_for_a_building_covers_the_documents_placed_in_it_only()
    {
        var authorizer = new ConfigurationAuthorizer(_h.Evaluator, _h.Catalogue, _h.Registry, _h.Time, new Types(_type));
        var user = _h.NewUser();
        await _h.Give(user, Harness.Grant(user, _edit.Value, new GrantScope(LocationsSubtree: [_h.BuildingA])));
        Guid inA = Guid.NewGuid(), inB = Guid.NewGuid(), nowhere = Guid.NewGuid(), added = Guid.NewGuid();
        _type.Live[inA] = At(_h.Floor1);
        _type.Live[inB] = At(_h.BuildingB);
        _type.Live[nowhere] = JsonSerializer.SerializeToElement(new { });

        (await authorizer.IsAllowedAsync(user, _edit, new ConfigObjectRef(Type, inA), Ct)).ShouldBeTrue();
        (await authorizer.IsAllowedAsync(user, _edit, new ConfigObjectRef(Type, inB), Ct)).ShouldBeFalse();
        (await authorizer.IsAllowedAsync(user, _edit, new ConfigObjectRef(Type, nowhere), Ct)).ShouldBeFalse("a document with no place is the site's");

        (await May(inA, At(_h.BuildingA), EntryOperation.Update)).ShouldBeTrue("moved within the building");
        (await May(inA, At(_h.BuildingB), EntryOperation.Update)).ShouldBeFalse("moved out");
        (await May(inB, At(_h.BuildingA), EntryOperation.Update)).ShouldBeFalse("taken from elsewhere");
        (await May(added, At(_h.Floor1), EntryOperation.Create)).ShouldBeTrue();
        (await May(added, At(_h.BuildingB), EntryOperation.Create)).ShouldBeFalse();
        (await May(added, JsonSerializer.SerializeToElement(new { }), EntryOperation.Create)).ShouldBeFalse();
        (await May(inA, null, EntryOperation.Delete)).ShouldBeTrue();
        (await May(inB, null, EntryOperation.Delete)).ShouldBeFalse();

        ValueTask<bool> May(Guid id, JsonElement? content, EntryOperation operation)
        {
            var entry = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(Type, id), operation, null, content, _h.Now);
            return authorizer.MayChangeAsync(user, _edit, entry, new View(), Ct);
        }
    }

    [Fact]
    public async Task RGT_U_139_A_document_that_is_read_already_is_checked_where_it_is_and_not_read_again()
    {
        var authorizer = new ConfigurationAuthorizer(_h.Evaluator, _h.Catalogue, _h.Registry, _h.Time, new Types(_type));
        var (local, everywhere, nobody) = (_h.NewUser(), _h.NewUser(), _h.NewUser());
        await _h.Give(local, Harness.Grant(local, _edit.Value, new GrantScope(LocationsSubtree: [_h.BuildingA])));
        await _h.Give(everywhere, Harness.Grant(everywhere, _edit.Value));
        var reference = new ConfigObjectRef(Type, Guid.NewGuid());
        ConfigDocument In(LocationId location) => new(reference, 1, At(location));

        // The type knows no live document: the answers come from what is handed over.
        (await authorizer.IsAllowedAsync(local, _edit, reference, In(_h.Floor1), Ct)).ShouldBeTrue();
        (await authorizer.IsAllowedAsync(local, _edit, reference, In(_h.BuildingB), Ct)).ShouldBeFalse();
        (await authorizer.IsAllowedAsync(local, _edit, reference, null, Ct)).ShouldBeFalse("what is gone counts for the whole site");
        (await authorizer.IsAllowedAsync(everywhere, _edit, reference, null, Ct)).ShouldBeTrue();
        (await authorizer.IsAllowedAsync(nobody, _edit, reference, In(_h.Floor1), Ct)).ShouldBeFalse();
    }

    private static JsonElement At(LocationId location) => JsonSerializer.SerializeToElement(new { location = location.Value });

    private sealed class View : IDraftView
    {
        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) =>
            ValueTask.FromResult(new DraftObjectState(DraftObjectSource.Missing, null, null));
    }

    private sealed class Types(IConfigurableObjectType type) : IConfigObjectTypeRegistry
    {
        public IReadOnlyList<IConfigurableObjectType> All => [type];

        public IConfigurableObjectType? Find(string name) => name == type.Type ? type : null;

        public void Register(IConfigurableObjectType added) => throw new NotSupportedException();
    }

    private sealed class PlacedType : IConfigurableObjectType
    {
        public Dictionary<Guid, JsonElement> Live { get; } = [];

        public string Type => PlacedDocumentAuthorizerTests.Type;

        public string Module => "Test";

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public JsonElement? Schema => null;

        public string? LocationProperty => "location";

        public PermissionCode PermissionFor(ConfigAccess access) => _edit;

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Live.TryGetValue(id, out var content) ? new ConfigDocument(new ConfigObjectRef(Type, id), 1, content) : null);

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];
    }
}
