using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Tests.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>What a script must be before it is published (spec SCR §6, tests SCR-U-106, 107).</summary>
public sealed class ScriptDocumentsTests
{
    private readonly FakeScripts _store = new();
    private readonly FakeUsers _users = new();
    private readonly FakeDelegation _delegation = new();
    private readonly FakeLicence _licence = new();
    private readonly ScriptDocuments _documents;
    private readonly UserId _publisher = UserId.New();
    private readonly UserId _robot;

    public ScriptDocumentsTests()
    {
        _robot = _users.Add(UserKind.Script);
        _delegation.Trusted.Add(_publisher);
        _documents = new ScriptDocuments(_store, _users, _delegation, new EndpointSecrets(), new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)), _licence);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(DisplayName = "SCR_U_106: the files of a script are JavaScript, have names that an import can name, and the entry is one of them")]
    public async Task SCR_U_106_files()
    {
        (await ProblemsAsync(Files("main.js", ("main.js", "x"), ("lib/util-1.js", "y")))).ShouldBeEmpty();
        (await ProblemsAsync(Files("main.ts", ("main.ts", "x")))).ShouldBe(["scr.document.typescript /files/main.ts"]);
        (await ProblemsAsync(Files("main.js", ("main.js", ""), ("../a.js", ""), ("/a.js", ""), ("a//b.js", ""), ("é.js", ""), ("a.txt", ""))))
            .ShouldBe(["scr.document.file_name /files/..~1a.js", "scr.document.file_name /files/~1a.js", "scr.document.file_name /files/a.txt", "scr.document.file_name /files/a~1~1b.js", "scr.document.file_name /files/é.js"],
                ignoreOrder: true);
        (await ProblemsAsync(Files("other.js", ("main.js", "x")))).ShouldBe(["scr.document.entry_missing /entry"]);
        (await ProblemsAsync(Files("main.js", ("main.js", new string('x', ScriptReader.MaxBytes))))).ShouldBeEmpty();
        (await ProblemsAsync(Files("main.js", ("main.js", new string('x', ScriptReader.MaxBytes)), ("b.js", "x")))).ShouldBe(["scr.document.too_large /files"]);
        (await ProblemsAsync(Files("0.js", [.. Enumerable.Range(0, ScriptReader.MaxFiles + 1).Select(i => (i + ".js", ""))]))).ShouldBe(["scr.document.too_large /files"]);
    }

    [Fact(DisplayName = "SCR_U_106: the key is that of one script, also within a draft")]
    public async Task SCR_U_106_key()
    {
        var other = Guid.NewGuid();
        _store.Put(other, "doors", 1, "");
        (await ProblemsAsync(Files("main.js", ("main.js", "")))).ShouldBe(["scr.key.duplicate /key"]);

        // The other one goes, or takes another key, in the same draft.
        var gone = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(ScriptDocuments.Type, other), EntryOperation.Delete, 1, null, DateTimeOffset.UnixEpoch);
        (await ProblemsAsync(Files("main.js", ("main.js", "")), gone)).ShouldBeEmpty();
        _store.Remove(other);
        (await ProblemsAsync(Files("main.js", ("main.js", "")), View.Entry(other, Files("main.js", ("main.js", ""))))).ShouldBe(["scr.key.duplicate /key"]);
    }

    [Theory(DisplayName = "SCR_U_107: a script acts as a script user that people made and that is valid now")]
    [InlineData("not_found")]
    [InlineData("not_script")]
    [InlineData("reserved")]
    [InlineData("disabled")]
    [InlineData("disabled", true)]
    public async Task SCR_U_107_identity(string reason, bool expired = false)
    {
        var identity = reason == "not_found" ? UserId.New() : _users.Add(reason == "not_script" ? UserKind.Person : UserKind.Script);
        if (reason is "disabled" or "reserved")
        {
            _users.Change(identity, u => reason == "reserved" ? u with { Login = BuiltInUsers.AlarmActions } : expired ? u with { ValidUntil = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero) } : u with { Enabled = false });
        }

        var entry = View.Entry(Guid.NewGuid(), Files("main.js", ("main.js", "")) with { identity = identity.Value });
        var problem = (await _documents.ValidateAsync(entry, new View(_publisher, entry), Ct)).ShouldHaveSingleItem();
        problem.Code.ShouldBe(ScriptErrors.IdentityUnusable);
        problem.Args["reason"].ShouldBe(reason);
        problem.Severity.ShouldBe(ProblemSeverity.Error);
    }

    [Fact(DisplayName = "SCR_U_107: who publishes has every right of the identity, the site has the licence, and a script that runs needs a proof; switching one off needs none of it")]
    public async Task SCR_U_107_publisher()
    {
        var document = Files("main.js", ("main.js", ""));
        var on = View.Entry(Guid.NewGuid(), document);
        var off = View.Entry(Guid.NewGuid(), document with { enabled = false });
        foreach (var publisher in new UserId?[] { UserId.New(), null })
        {
            var problem = (await _documents.ValidateAsync(on, new View(publisher, on), Ct)).ShouldHaveSingleItem();
            (problem.Code, problem.Severity).ShouldBe((ScriptErrors.IdentityDelegation, ProblemSeverity.Error));
            (await _documents.ValidateAsync(off, new View(publisher, off), Ct)).ShouldHaveSingleItem().Severity.ShouldBe(ProblemSeverity.Warning);
        }

        _licence.IsScriptingLicensed = false;
        (await _documents.ValidateAsync(on, new View(_publisher, on), Ct)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(p => p.Code.ShouldBe(ScriptErrors.LicenceMissing), p => p.Severity.ShouldBe(ProblemSeverity.Error));
        (await _documents.ValidateAsync(off, new View(_publisher, off), Ct)).ShouldHaveSingleItem().Severity.ShouldBe(ProblemSeverity.Warning);

        (await _documents.RequiresStepUpAsync(on, new View(_publisher, on), Ct)).ShouldBeTrue();
        (await _documents.RequiresStepUpAsync(off, new View(_publisher, off), Ct)).ShouldBeFalse();
        (await _documents.RequiresStepUpAsync(on with { Operation = EntryOperation.Delete, Content = null }, new View(_publisher), Ct)).ShouldBeFalse();
    }

    [Fact(DisplayName = "SCR_U_106: a document is read with its limits, and the standard ones where it has none")]
    public void SCR_U_106_read()
    {
        var id = Guid.NewGuid();
        var identity = UserId.New();
        var script = ScriptReader.Read(id, 3, JsonSerializer.SerializeToElement(new
        {
            key = "doors",
            identity = identity.Value,
            entry = "main.js",
            files = new Dictionary<string, string> { ["main.js"] = "x" },
            skipStaleAfter = 60,
            limits = new { heapMb = 128, cpuMs = 500, timers = 5 },
        }));

        (script.ScriptId, script.Key, script.Version, script.Entry, script.Identity, script.Enabled, script.SkipStaleAfter).ShouldBe((id, "doors", 3, "main.js", identity, true, TimeSpan.FromMinutes(1)));
        script.Modules.ShouldBe([new ScriptModuleSource("main.js", "x")]);
        script.Limits.ShouldBe(ScriptLimits.Default with { HeapBytes = 128 * 1024 * 1024, CpuPerInvocation = TimeSpan.FromMilliseconds(500), MaxTimers = 5 });
    }

    private Document Files(string entry, params (string Name, string Code)[] files) => new("doors", _robot.Value, entry, files.ToDictionary(f => f.Name, f => f.Code), true);

    private async Task<IReadOnlyList<string>> ProblemsAsync(Document document, params DraftEntry[] others)
    {
        var entry = View.Entry(Guid.NewGuid(), document);
        return [.. (await _documents.ValidateAsync(entry, new View(_publisher, [entry, .. others]), Ct)).Select(p => p.Code + " " + p.Path)];
    }

#pragma warning disable IDE1006, SA1300 // The names of the document.
    private sealed record Document(string key, Guid identity, string entry, Dictionary<string, string> files, bool enabled);
#pragma warning restore IDE1006, SA1300
}
