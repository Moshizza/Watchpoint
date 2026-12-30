using System.Collections;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Configuration.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Xunit;

namespace Watchpoint.Configuration.Tests;

/// <summary>The check of a large draft grows with its changes, not with changes times objects (spec CFG §5, #904).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class LargeCheckTests
{
    private const string Kind = "test.object";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_U_176_The_references_of_the_site_are_gone_through_once_for_all_deletions()
    {
        // 40 objects: each of 1 to 39 refers to the one before it, twice.
        var type = new Chain(40);
        var one = await CheckAsync(type, 1);
        var once = type.Read;
        type.Read = 0;
        var twenty = await CheckAsync(type, 20);

        type.Read.ShouldBeLessThanOrEqualTo(once, "twenty deletions ask no more of the references than one");
        one.Select(p => (p.Object!.Value.Id, p.Code, p.Args["count"])).ShouldBe([(Id(0), ConfigurationErrors.ReferenceInUse, 1)]);

        // What refers to it and is deleted too is not in the way; named once, although it refers to it twice.
        twenty.Select(p => (p.Object!.Value.Id, p.Code, p.Args["count"])).ShouldBe([(Id(19), ConfigurationErrors.ReferenceInUse, 1)]);
    }

    [Fact]
    public void CFG_U_177_The_documents_of_the_tags_do_not_read_all_tags_for_each_one()
    {
        var registry = new DoorRegistry { Tags = [.. Enumerable.Range(0, 30).Select(i => new Tag(TagId.New(), TagFamilyId.New(), $"t{i}", LocalizedName.Of("T"), null, 1))] };

        RegistryDocuments.List(registry, "registry.tag").Count().ShouldBe(30);
        registry.TagLists.ShouldBeLessThanOrEqualTo(1);

        registry.TagLists = 0;
        RegistryDocuments.Load(registry, "registry.tag", registry.Tags[7].Id.Value)!.Content.GetProperty("key").GetString().ShouldBe("t7");
        RegistryDocuments.Load(registry, "registry.tag", Guid.NewGuid()).ShouldBeNull();
        registry.TagLists.ShouldBe(0);
    }

    private static async Task<IReadOnlyList<Problem>> CheckAsync(Chain type, int deletions)
    {
        var entries = Enumerable.Range(0, deletions).Select(i => new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(Kind, Id(i)), EntryOperation.Delete, 1, null, default)).ToList();
        var types = new ObjectTypeRegistry();
        types.Register(type);
        return await new DraftValidator(types, null).ValidateAsync(new DraftView(types, entries), entries, Ct);
    }

    private static Guid Id(int n) => new(n + 1, 0, 0, new byte[8]);

    private sealed class Chain(int count) : IConfigurableObjectType
    {
        /// <summary>How many times the references of an object were gone through.</summary>
        public int Read { get; set; }

        public string Type => Kind;

        public string Module => "Test";

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.publish");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult<ConfigDocument?>(Document(id));

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var i in Enumerable.Range(0, count))
            {
                yield return Document(Id(i));
            }
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => content.GetProperty("n").GetInt32() is > 0 and var n
            ? new Counted(this, [new ConfigObjectRef(Kind, Id(n - 1)), new ConfigObjectRef(Kind, Id(n - 1))])
            : [];

        private static ConfigDocument Document(Guid id) =>
            new(new ConfigObjectRef(Kind, id), 1, JsonSerializer.SerializeToElement(new { n = BitConverter.ToInt32(id.ToByteArray(), 0) - 1 }));
    }

    private sealed class Counted(Chain type, ConfigObjectRef[] references) : IReadOnlyList<ConfigObjectRef>
    {
        public int Count => references.Length;

        public ConfigObjectRef this[int index] => references[index];

        public IEnumerator<ConfigObjectRef> GetEnumerator()
        {
            type.Read++;
            return references.AsEnumerable().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
