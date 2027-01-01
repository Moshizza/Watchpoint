using Shouldly;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>What a script keeps, as it asks for it (spec SCR §7, §8, tests SCR-U-063…066).</summary>
public sealed class StorageTests
{
    [Fact(DisplayName = "SCR_U_063: a script reads what it wrote, finds its keys and removes them")]
    public async Task SCR_U_063_keeps()
    {
        using var site = new SiteHarness();

        (await site.AnswerAsync("storage.get", "count")).GetRawText().ShouldBe("null");
        await site.AnswerAsync("storage.set", "count", new { n = 1, text = "é" });
        await site.AnswerAsync("storage.set", "door/b", 2);
        await site.AnswerAsync("storage.set", "door/a", null);
        (await site.AnswerAsync("storage.get", "count")).GetProperty("text").GetString().ShouldBe("é");
        (await site.AnswerAsync("storage.get", "door/b")).GetInt32().ShouldBe(2);

        (await site.AnswerAsync("storage.list")).GetRawText().ShouldBe("""["count","door/a","door/b"]""");
        (await site.AnswerAsync("storage.list", "door/")).GetRawText().ShouldBe("""["door/a","door/b"]""");
        (await site.AnswerAsync("storage.list", "door/", new { after = "door/a" })).GetRawText().ShouldBe("""["door/b"]""");

        await site.AnswerAsync("storage.delete", "count");
        await site.AnswerAsync("storage.delete", "count");
        (await site.AnswerAsync("storage.get", "count")).GetRawText().ShouldBe("null");
    }

    [Fact(DisplayName = "SCR_U_064: a value that is too large, or has no room any more, is refused with the limit and not written")]
    public async Task SCR_U_064_limits()
    {
        using var site = new SiteHarness();

        // With the quotes it is exactly as large as it may be.
        var largest = new string('x', StorageArea.MaxValueBytes - 2);
        await site.AnswerAsync("storage.set", "a", largest);
        var large = await site.RefusalAsync("storage.set", "b", largest + "x");
        (large.Code.Value, large.Args["kilobytes"]).ShouldBe((ScriptErrors.LimitStorageValue, 256));

        site.Storage.Full = true;
        var full = await site.RefusalAsync("storage.set", "b", 1);
        (full.Code.Value, full.Args["megabytes"]).ShouldBe((ScriptErrors.LimitStorage, 10L));
        site.Storage.Values.Keys.ShouldHaveSingleItem().Key.ShouldBe("a");
    }

    [Fact(DisplayName = "SCR_U_065: a script has its own keys, and a new version finds those of the one before")]
    public async Task SCR_U_065_own()
    {
        using var site = new SiteHarness();
        await site.AnswerAsync("storage.set", "k", "mine");

        (await site.DispatchAsync(new ScriptApiCall(Guid.NewGuid(), "other", 1, site.Robot, "1", "storage.get", "[\"k\"]"))).Value.ShouldBe("null");
        (await site.DispatchAsync(new ScriptApiCall(Guid.NewGuid(), "other", 1, site.Robot, "1", "storage.list", "[]"))).Value.ShouldBe("[]");
        (await site.DispatchAsync(new ScriptApiCall(site.Script, "doors", 2, site.Robot, "1", "storage.get", "[\"k\"]"))).Value.ShouldBe("\"mine\"");
    }

    [Fact(DisplayName = "SCR_U_066: a key that cannot be kept is refused wherever it stands")]
    public async Task SCR_U_066_keys()
    {
        using var site = new SiteHarness();

        foreach (var (method, arguments) in new (string, object?[])[]
        {
            ("storage.get", ["a\0b"]), ("storage.set", ["a\0b", 1]), ("storage.delete", ["a\0b"]), ("storage.list", ["a\0b"]), ("storage.list", ["a", new { after = "a\0b" }]),
            ("storage.get", [""]), ("storage.set", [new string('k', 201), 1]), ("storage.set", ["k"]),
        })
        {
            (await site.RefusalAsync(method, arguments)).Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments, method);
        }

        site.Storage.Values.ShouldBeEmpty();
    }
}
