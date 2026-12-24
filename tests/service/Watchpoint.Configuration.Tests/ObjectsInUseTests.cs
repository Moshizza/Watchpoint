using System.Net;
using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Api;
using Watchpoint.Configuration.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ApiHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>An object that others use cannot go: who uses it, who may see that, and what a publish answers (spec CFG §5, §7.1; T3.02f).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class ObjectsInUseTests
{
    private const string Calendar = "scheduling.calendar";
    private const string InUse = "test.calendar.in_use";
    private static readonly Guid _rule = ConfigHarness.Id(11);
    private static readonly Guid _guard = ConfigHarness.Id(12);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_U_100_Each_reader_of_a_draft_sees_the_users_they_may_see_and_how_many_more_there_are()
    {
        await using var h = await StartAsync(null, new UsedType());
        h.Config.Authorizer.Denied.Add((ConfigHarness.Alice, "config.rights.view"));
        h.Config.Authorizer.Denied.Add((ConfigHarness.Bob, "config.alarms.view"));
        h.Config.Authorizer.Denied.Add((ConfigHarness.Bob, "config.rights.view"));
        var alice = h.Client();
        var id = (await ReadAsync(await SendAsync(alice, HttpMethod.Post, "/api/v1/drafts", null, new { name = "Clean up" }))).GetProperty("id").GetGuid();

        // Alice sees the rule, and that there is one more; never the permission or the hidden object.
        var set = await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{id}/entries", 0, new { @ref = new { type = UsedType.Name, id = ConfigHarness.Id(1) }, operation = "delete", baseVersion = 1 });
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync(Ct));
        var result = await ReadAsync(set);
        foreach (var args in new[] { ArgsOf(result.GetProperty("problems")), ArgsOf(result.GetProperty("draft").GetProperty("problems")) })
        {
            args.GetRawText().ShouldBe($$"""{"calendar":"night","count":2,"references":[{"kind":"alarms.rule","id":"{{_rule}}","name":"Forced door"}],"more":1}""");
        }

        // The publish answers 409 with the same list.
        var refused = await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{id}/publish", ETag(set), new { });
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var body = await ReadAsync(refused);
        body.GetProperty("code").GetString().ShouldBe(InUse);
        body.GetProperty("args").GetProperty("count").GetInt32().ShouldBe(2);
        ArgsOf(body.GetProperty("problems")).GetProperty("references").GetArrayLength().ShouldBe(1);
        body.GetRawText().ShouldNotContain(_guard.ToString());
        body.GetRawText().ShouldNotContain("permission");

        // Bob works on the same draft and may see neither.
        var shared = await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{id}/collaborators", ETag(set), new { user = ConfigHarness.Bob.Value });
        shared.StatusCode.ShouldBe(HttpStatusCode.OK, await shared.Content.ReadAsStringAsync(Ct));
        var bobs = await ReadAsync(await h.Client(ConfigHarness.Bob).GetAsync($"/api/v1/drafts/{id}", Ct));
        ArgsOf(bobs.GetProperty("problems")).GetRawText().ShouldBe("""{"calendar":"night","count":2,"references":[],"more":2}""");
    }

    [Fact]
    public async Task CFG_U_100_A_stored_problem_keeps_the_users_and_one_nobody_checked_shows_none()
    {
        var problem = UsedType.Problem();
        var stored = problem with { Args = ConfigJson.Args(ConfigJson.Write(problem.Args)) };
        stored.ShouldBe(problem);

        var visible = await VisibleProblems.ForAsync([stored], ConfigHarness.Alice, new FakeAuthorizer(), Ct);
        ((IEnumerable<object?>)ProblemDto.Of(visible[0]).Args["references"]!).Count().ShouldBe(2);
        ProblemDto.Of(visible[0]).Args["more"].ShouldBe(0);

        var forgotten = ProblemDto.Of(stored);
        ((IEnumerable<object?>)forgotten.Args["references"]!).ShouldBeEmpty();
        forgotten.Args["more"].ShouldBe(2);

        // A long list is cut, never the count.
        var many = ObjectsInUse.Problem(InUse, null, [.. Enumerable.Range(0, 150).Select(i => new ObjectUse("alarms.rule", ConfigHarness.Id(100 + i), "Rule", "config.alarms.view"))]);
        ProblemDto.Of((await VisibleProblems.ForAsync([many], ConfigHarness.Alice, new FakeAuthorizer(), Ct))[0]).Args["more"].ShouldBe(150 - ObjectsInUse.MaxListed);
    }

    [Fact]
    public async Task CFG_U_101_A_conflict_while_applying_opens_the_draft_again()
    {
        using var h = new PublishHarness();
        var draft = await h.DraftAsync(("registry.location", 1, EntryOperation.Create, PublishHarness.LocationJson("Lobby"), null),
            (Calendar, 2, EntryOperation.Create, """{"key":"office-hours","name":{"default":"Office hours"}}""", null));
        h.Appliers["Scheduling"].RefuseWith = InUse;
        h.Appliers["Scheduling"].RefuseKind = ErrorKind.Conflict;

        var error = (await h.PublishAsync(draft)).ShouldFailWith(InUse);

        error.Kind.ShouldBe(ErrorKind.Conflict);
        h.Store.Commits.ShouldBe(0);
        h.Store.Rollbacks.ShouldBe(1);
        h.Appliers["Registry"].Aborted.ShouldBe(1);
        var open = await h.ReloadAsync(draft);
        open.Status.ShouldBe(DraftStatus.Open);
        open.Problems.ShouldHaveSingleItem().Code.ShouldBe(InUse);

        // What was in the way is gone: the same draft is published. Its appliers saw the whole change set.
        (await h.PublishAsync(open)).IsSuccess.ShouldBeTrue();
        h.Appliers["Scheduling"].Contexts.ShouldAllBe(c => c.Entries.Count == 2);
    }

    private static JsonElement ArgsOf(JsonElement problems) => problems.EnumerateArray().Single(p => p.GetProperty("code").GetString() == InUse).GetProperty("args");

    /// <summary>A type whose one object an alarm rule and a user's grants use.</summary>
    private sealed class UsedType : IConfigurableObjectType
    {
        public const string Name = "test.calendar";

        public string Type => Name;

        public string Module => "Test";

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public static Problem Problem() => ObjectsInUse.Problem(InUse, null,
            [new ObjectUse("alarms.rule", _rule, "Forced door", "config.alarms.view"), new ObjectUse("rights.grants", _guard, "Night guard", "config.rights.view")], ("calendar", "night"));

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.publish");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<ConfigDocument?>(new ConfigDocument(new ConfigObjectRef(Name, id), 1, ConfigHarness.Doc("{}")));

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<Problem>>(entry.Operation == EntryOperation.Delete ? [Problem()] : []);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];
    }
}
