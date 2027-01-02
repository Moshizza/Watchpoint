using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Scripting.Tests.Gateway;
using Watchpoint.Secrets.Contracts;
using Xunit;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>The addresses that scripts may send requests to, and their secrets (spec SCR §9, tests SCR-U-110…112).</summary>
public sealed class HttpEndpointTests
{
    private readonly FakeScripts _store = new();
    private readonly FakeVault _vault = new();
    private readonly EndpointSecrets _secrets;
    private readonly ScriptDocuments _documents;
    private readonly Guid _id = Guid.NewGuid();
    private readonly DraftId _draft = DraftId.New();

    public HttpEndpointTests()
    {
        _secrets = new EndpointSecrets(_vault);
        _documents = new ScriptDocuments(_store, new FakeUsers(), new FakeDelegation(), _secrets, new FakeTimeProvider(), new FakeLicence());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory(DisplayName = "SCR_U_110: an entry has a plain https address, headers that can be sent, no credential among the ordinary ones, and a readable certificate")]
    [InlineData("""{"baseUrl":"https://api.example.com/v1"}""", "")]
    [InlineData("""{"baseUrl":"https://api.example.com","headers":{"Accept":"text/plain","X-Site":"1"},"tls":{"mode":"system"}}""", "")]
    [InlineData("""{"baseUrl":"http://api.example.com"}""", "scr.endpoint.address /baseUrl")]
    [InlineData("""{"baseUrl":"api.example.com"}""", "scr.endpoint.address /baseUrl")]
    [InlineData("""{"baseUrl":"https://u:p@api.example.com"}""", "scr.endpoint.address /baseUrl")]
    [InlineData("""{"baseUrl":"https://api.example.com/?a=1"}""", "scr.endpoint.address /baseUrl")]
    [InlineData("""{"baseUrl":"https://api.example.com/#a"}""", "scr.endpoint.address /baseUrl")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"Authorization":"x"}}""", "scr.endpoint.header_secret /headers/Authorization")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"cookie":"x"}}""", "scr.endpoint.header_secret /headers/cookie")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X-Api-Key":"x"}}""", "scr.endpoint.header_secret /headers/X-Api-Key")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X-MyToken":"x"}}""", "scr.endpoint.header_secret /headers/X-MyToken")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"Client-Secret":"x"}}""", "scr.endpoint.header_secret /headers/Client-Secret")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"Host":"x"}}""", "scr.endpoint.header /headers/Host")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"Accept-Encoding":"gzip"}}""", "scr.endpoint.header /headers/Accept-Encoding")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X-HTTP-Method-Override":"PUT"}}""", "")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X A":"x"}}""", "scr.endpoint.header /headers/X A")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X-A":"a\r\nX-B: b"}}""", "scr.endpoint.header /headers/X-A")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X-A":"1","x-a":"2"}}""", "scr.endpoint.header /headers/x-a")]
    [InlineData("""{"baseUrl":"https://a.b","headers":{"X-A":"1"},"secretHeaders":{"x-a":{"$secretRequired":true}}}""", "scr.endpoint.header /secretHeaders/x-a")]
    [InlineData("""{"baseUrl":"https://a.b","tls":{"mode":"ca","caPem":"nonsense"}}""", "scr.endpoint.tls /tls")]
    [InlineData("""{"baseUrl":"https://a.b","tls":{"mode":"ca"}}""", "scr.endpoint.tls /tls")]
    [InlineData("""{"baseUrl":"https://a.b","tls":{"mode":"pin","pinSha256":"abc"}}""", "scr.endpoint.tls /tls")]
    public async Task SCR_U_110_rules(string document, string problem)
    {
        var entry = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(HttpEndpoint.Type, _id), EntryOperation.Create, null, JsonDocument.Parse(document).RootElement, DateTimeOffset.UnixEpoch);
        string.Join(", ", (await _documents.ValidateAsync(entry, new View(null, entry), Ct)).Select(p => p.Code + " " + p.Path)).ShouldBe(problem);
    }

    [Fact(DisplayName = "SCR_U_110: the key is that of one entry, also within a draft; a script may have the same")]
    public async Task SCR_U_110_key()
    {
        _store.Put(Guid.NewGuid(), "site", 1, "");
        (await ProblemsAsync(Entry())).ShouldBeEmpty();
        _store.Endpoints.Add(Record(Guid.NewGuid(), Entry()));
        (await ProblemsAsync(Entry())).ShouldBe(["scr.key.duplicate /key"]);
    }

    [Fact(DisplayName = "SCR_U_111: a secret goes from the draft into the vault of the entry, stays while the entry leads to the same place, and must be given again for another address or certificate")]
    public async Task SCR_U_111_secret()
    {
        // What the draft holds is its own; the entry gets a secret of its own.
        var given = DraftSecret("token-one-1");
        (await ProblemsAsync(Entry(secret: given))).ShouldBeEmpty();
        var first = await PublishAsync(Entry(secret: given), EntryOperation.Create);
        var kept = HttpEndpoint.Read(first).SecretHeaders["Authorization"];
        kept.ShouldNotBe(given);
        _vault.Secrets[kept].ShouldBe((HttpEndpoint.OwnerOf(_id), "token-one-1"));

        // Another name, other methods or headers: it goes on.
        (await ProblemsAsync(Entry(secret: kept, name: "Other", methods: ["POST"]))).ShouldBeEmpty();
        HttpEndpoint.Read(await PublishAsync(Entry(secret: kept, name: "Other", methods: ["POST"]), EntryOperation.Update)).SecretHeaders["Authorization"].ShouldBe(kept);
        _vault.Secrets.Keys.ShouldContain(kept);

        // Another address or certificate, a secret of another entry or one that is gone: it must be given.
        var others = _vault.Put(HttpEndpoint.OwnerOf(Guid.NewGuid()), "of-another");
        foreach (var refused in new[]
        {
            Entry(secret: kept, url: "https://other.example.com"), Entry(secret: kept, tls: new { mode = "pin", pinSha256 = new string('a', 64) }), Entry(secret: others), Entry(secret: SecretId.New()),
        })
        {
            (await ProblemsAsync(refused)).ShouldBe([ConfigurationErrors.SecretRequired + " /secretHeaders/Authorization"]);
            (await TryPublishAsync(refused, EntryOperation.Update)).Error.Code.Value.ShouldBe(ConfigurationErrors.SecretRequired);
        }

        // A new one replaces the old one, which goes; a deleted entry keeps none.
        var moved = await PublishAsync(Entry(secret: DraftSecret("token-two-2"), url: "https://other.example.com"), EntryOperation.Update);
        _vault.Secrets.Keys.ShouldNotContain(kept);
        _vault.Secrets[HttpEndpoint.Read(moved).SecretHeaders["Authorization"]].Value.ShouldBe("token-two-2");
        await PublishAsync(null, EntryOperation.Delete);
        _vault.Secrets.Values.ShouldNotContain(s => s.Owner == HttpEndpoint.OwnerOf(_id));
    }

    [Fact(DisplayName = "SCR_U_111: the secrets of a publish are settled, also when the events of a script in it cannot be taken")]
    public async Task SCR_U_111_events()
    {
        var old = HttpEndpoint.Read(await PublishAsync(Entry(secret: DraftSecret("token-one-1")), EntryOperation.Create)).SecretHeaders["Authorization"];
        var context = Context();
        var applier = Applier();
        var applied = (await applier.PrepareApplyAsync([Change(Entry(secret: DraftSecret("token-two-2")), EntryOperation.Update)], null!, null!, context, Ct)).Value;
        var broken = new AppliedEntry(new ConfigObjectRef(ScriptDocuments.Type, Guid.NewGuid()), EntryOperation.Create, 1, null,
            JsonSerializer.SerializeToElement(new { key = "broken", eventTypes = new { full = new { severity = "loud" } } }));

        await Should.ThrowAsync<Exception>(async () => await applier.CompleteApplyAsync([broken, .. applied], context, Ct));

        _vault.Secrets.Keys.ShouldNotContain(old, "the entry does not use it any more");
    }

    [Theory(DisplayName = "SCR_U_111: a publish that does not happen leaves no secret behind")]
    [InlineData("short")]
    [InlineData("line\r\nbreak")]
    [InlineData("sécret-é-à")]
    [InlineData("good-secret")]
    public async Task SCR_U_111_refused(string secret)
    {
        _store.WriteFault = new InvalidOperationException("planned");
        var entry = Entry(secret: DraftSecret("first-good-one"), second: DraftSecret(secret));
        if (secret == "good-secret")
        {
            await Should.ThrowAsync<InvalidOperationException>(() => TryPublishAsync(entry, EntryOperation.Create));
        }
        else
        {
            (await TryPublishAsync(entry, EntryOperation.Create)).Error.Code.Value.ShouldBe(ScriptErrors.EndpointSecretUnusable);
        }

        _vault.Secrets.Values.ShouldNotContain(s => s.Owner == HttpEndpoint.OwnerOf(_id));

        // Prepared, but the publish failed elsewhere.
        _store.WriteFault = null;
        var context = Context();
        var applier = Applier();
        (await applier.PrepareApplyAsync([Change(Entry(secret: DraftSecret("first-good-one")), EntryOperation.Create)], null!, null!, context, Ct)).IsSuccess.ShouldBeTrue();
        _vault.Secrets.Values.ShouldContain(s => s.Owner == HttpEndpoint.OwnerOf(_id));
        await applier.AbortApplyAsync(context, Ct);
        _vault.Secrets.Values.ShouldNotContain(s => s.Owner == HttpEndpoint.OwnerOf(_id));
    }

    [Fact(DisplayName = "SCR_U_112: a change of where requests and secrets go needs a proof, a new name does not")]
    public async Task SCR_U_112_proof()
    {
        (await ProofAsync(Entry(), EntryOperation.Create)).ShouldBeTrue();
        _store.Endpoints.Add(Record(_id, Entry()));
        (await ProofAsync(Entry(name: "Other"), EntryOperation.Update)).ShouldBeFalse();
        (await ProofAsync(null, EntryOperation.Delete)).ShouldBeFalse();
        foreach (var change in new[]
        {
            Entry(url: "https://other.example.com"), Entry(methods: ["GET", "POST"]), Entry(headers: new() { ["Accept"] = "a" }), Entry(secret: SecretId.New()), Entry(tls: new { mode = "pin", pinSha256 = new string('a', 64) }),
        })
        {
            (await ProofAsync(change, EntryOperation.Update)).ShouldBeTrue(change.ToString());
        }
    }

    private static JsonElement Entry(string name = "Site", string url = "https://api.example.com", string[]? methods = null, Dictionary<string, string>? headers = null, SecretId? secret = null, SecretId? second = null, object? tls = null)
    {
        var document = new Dictionary<string, object> { ["key"] = "site", ["name"] = new { @default = name }, ["baseUrl"] = url, ["methods"] = methods ?? ["GET"] };
        if (headers is not null)
        {
            document["headers"] = headers;
        }

        var secrets = new[] { ("Authorization", secret), ("X-Key", second) }.Where(s => s.Item2 is not null).ToDictionary(s => s.Item1, s => new Dictionary<string, string> { ["$secretRef"] = s.Item2.ToString()! });
        if (secrets.Count > 0)
        {
            document["secretHeaders"] = secrets;
        }

        if (tls is not null)
        {
            document["tls"] = tls;
        }

        return JsonSerializer.SerializeToElement(document);
    }

    private static EndpointRecord Record(Guid id, JsonElement document) => new() { Id = id, Key = "site", Version = 1, Document = document.GetRawText() };

    private SecretId DraftSecret(string value) => _vault.Put(new SecretOwner("Configuration", _draft.Value), value);

    private DraftEntry Change(JsonElement? document, EntryOperation operation) => new(Guid.NewGuid(), new ConfigObjectRef(HttpEndpoint.Type, _id), operation, null, document, DateTimeOffset.UnixEpoch);

    private ConfigApplyContext Context() => new(UserId.New(), ChangeSetId.New(), 1, null, _draft);

    /// <summary>The runner is only told that something changed; it does not run here.</summary>
    private ScriptApplier Applier() => new(_store, new ScriptRunner(_store, null!, null!, [], new FakeTimeProvider(), NullLoggerFactory.Instance), _secrets, new ScriptEventTypes(_store, new FakeEventCatalogue()), new FakeTimeProvider());

    private Task<Result<IReadOnlyList<AppliedEntry>>> TryPublishAsync(JsonElement document, EntryOperation operation) => Applier().PrepareApplyAsync([Change(document, operation)], null!, null!, Context(), Ct);

    private async Task<EndpointRecord> PublishAsync(JsonElement? document, EntryOperation operation)
    {
        var context = Context();
        var applier = Applier();
        var applied = (await applier.PrepareApplyAsync([Change(document, operation)], null!, null!, context, Ct)).Value;
        _store.Endpoints.Clear();
        _store.Endpoints.AddRange(_store.Written!.Written.Cast<EndpointRecord>());
        await applier.CompleteApplyAsync(applied, context, Ct);
        return _store.Endpoints.FirstOrDefault()!;
    }

    private async Task<IReadOnlyList<string>> ProblemsAsync(JsonElement document)
    {
        var entry = Change(document, EntryOperation.Update);
        return [.. (await _documents.ValidateAsync(entry, new View(null, entry), Ct)).Select(p => p.Code + " " + p.Path)];
    }

    private async Task<bool> ProofAsync(JsonElement? document, EntryOperation operation) => await _documents.RequiresStepUpAsync(Change(document, operation), new View(null), Ct);
}
