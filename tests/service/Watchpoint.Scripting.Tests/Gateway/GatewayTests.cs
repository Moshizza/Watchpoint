using System.Text.Json;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The gateway that answers the API calls of scripts (spec SCR §7, tests SCR-U-031…042).</summary>
public sealed class GatewayTests
{
    [Theory(DisplayName = "SCR_U_031: arguments that do not fit the declarations are refused, with the place and the reason")]
    [InlineData("devices.get", "[]", "", "common.value.required")]
    [InlineData("devices.get", "[5]", "/0", "common.value.invalid_format")]
    [InlineData("devices.get", "[\"a\",1]", "", "common.value.too_long")]
    [InlineData("devices.get", "[{\"name\":\"a\"}]", "/0", "common.value.invalid_format")]
    [InlineData("devices.find", "[{\"colour\":\"red\"}]", "/0/colour", "common.value.not_allowed")]
    [InlineData("devices.find", "[{\"categories\":[\"doors\"]}]", "/0/categories/0", "common.value.not_allowed")]
    [InlineData("device.history", "[\"a\",\"b.c\",{\"from\":\"2026-12-24T10:00:00Z\",\"bucketSeconds\":0}]", "/2/bucketSeconds", "common.value.out_of_range")]
    [InlineData("device.history", "[\"a\",\"b.c\",{\"from\":\"2026-12-24T10:00:00Z\",\"bucketSeconds\":1.5}]", "/2/bucketSeconds", "common.value.invalid_format")]
    [InlineData("device.history", "[\"Main entrance\",\"b.c\",{\"from\":\"yesterday\"}]", "/2/from", "common.value.invalid_format")]
    [InlineData("device.history", "[\"Main entrance\",\"b.c\",{\"from\":\"2026-12-24T10:00:00\"}]", "/2/from", "common.value.invalid_format")]
    [InlineData("device.linked", "[\"a\",\"camera-for\"]", "/1", "common.value.not_allowed")]
    [InlineData("time.zoned", "[\"\"]", "/0", "common.value.too_short")]
    [InlineData("devices.find", "[{}]", "/0", "common.value.required")]
    [InlineData("devices.find", "[{\"locations\":[]}]", "/0/locations", "common.value.required")]
    public async Task SCR_U_031_arguments(string method, string arguments, string path, string code)
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");

        var answer = await site.CallAsync(method, arguments);

        answer.IsSuccess.ShouldBeFalse();
        answer.Error.Code.Value.ShouldBe("scr.api.invalid_arguments");
        answer.Error.FieldErrors.Select(f => (f.Path, f.Code.Value)).ShouldContain((path, code));
        answer.Error.DeveloperDetail!.ShouldContain(path + ": " + code);
    }

    [Theory(DisplayName = "SCR_U_031: what is no list of arguments is refused")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[")]
    public async Task SCR_U_031_not_a_list(string arguments)
    {
        using var site = new SiteHarness();

        (await site.CallAsync("devices.get", arguments)).Error.Code.Value.ShouldBe("scr.api.invalid_arguments");
    }

    [Fact(DisplayName = "SCR_U_032: the gateway answers only what the declarations have, and refuses every other name")]
    public async Task SCR_U_032_methods()
    {
        using var site = new SiteHarness();

        // Each goes away with the part of T8.04 that brings it.
        string[] later = ["alarms.", "automations.", "commands.", "events.", "http.", "messages.", "notify.", "storage.", "virtual."];
        var declared = new ScriptSchemas().Methods.Where(m => !later.Any(l => m.StartsWith(l, StringComparison.Ordinal)));

        site.Gateway.Methods.ShouldBe(declared, ignoreOrder: true);
        (await site.RefusalAsync("devices.delete", "Main entrance")).Code.Value.ShouldBe("scr.api.unknown_method");
    }

    [Fact(DisplayName = "SCR_U_033: a device the identity may not see is answered like one that does not exist")]
    public async Task SCR_U_033_unseen()
    {
        using var site = new SiteHarness();
        site.Rights.See(site.Robot, site.DoorA);
        object?[][] hidden = [[site.DoorB.ToString()], ["Back door"], [new { id = site.DoorB.ToString() }]];
        foreach (var method in Of("devices.get", "device.state"))
        {
            foreach (var arguments in hidden)
            {
                var refused = await site.RefusalAsync(method, arguments);
                refused.Code.Value.ShouldBe("scr.api.not_found");
                refused.Args.Keys.ShouldBe(["name"]);
            }
        }

        (await site.RefusalAsync("device.prop", "Back door", "doorPosition.position")).Code.Value.ShouldBe("scr.api.not_found");
        (await site.RefusalAsync("device.history", "Back door", "doorPosition.position", new { from = "2026-12-24T10:00:00Z" })).Code.Value.ShouldBe("scr.api.not_found");
        site.History.Asked.ShouldBeEmpty();
        (await site.RefusalAsync("device.linked", "Back door", "cameraViews")).Code.Value.ShouldBe("scr.api.not_found");

        // What is linked with a device it sees, and what a search finds, is checked too.
        (await site.AnswerAsync("device.linked", "Main entrance", "cameraViews")).GetArrayLength().ShouldBe(0);
        (await site.AnswerAsync("devices.find", new { text = "o" })).EnumerateArray().Select(d => d.GetProperty("name").GetString()).ShouldBeEmpty();
        (await site.AnswerAsync("devices.find", new { types = Of("ac.door") })).EnumerateArray().Select(d => d.GetProperty("name").GetString()).ShouldBe(["Main entrance"]);
    }

    [Fact(DisplayName = "SCR_U_033: a right that is taken away holds for the next call")]
    public async Task SCR_U_033_now()
    {
        using var site = new SiteHarness();
        site.Rights.See(site.Robot, site.DoorA);
        await site.AnswerAsync("devices.get", "Main entrance");

        site.Rights.See(site.Robot);

        (await site.RefusalAsync("devices.get", "Main entrance")).Code.Value.ShouldBe("scr.api.not_found");
    }

    [Fact(DisplayName = "SCR_U_034: a name of two devices is refused, unless the identity sees only one of them")]
    public async Task SCR_U_034_names()
    {
        using var site = new SiteHarness();
        var twin = site.Registry.Add("ac.door", "Main entrance", site.FloorB);
        site.Rights.See(site.Robot, site.DoorA);
        (await site.AnswerAsync("devices.get", "Main entrance")).GetProperty("id").GetGuid().ShouldBe(site.DoorA.Value);

        site.Rights.See(site.Robot, site.DoorA, twin);
        (await site.RefusalAsync("devices.get", "Main entrance")).Code.Value.ShouldBe("scr.api.ambiguous_name");
        (await site.AnswerAsync("devices.get", twin.ToString())).GetProperty("id").GetGuid().ShouldBe(twin.Value);

        // A part of a name is no name.
        (await site.RefusalAsync("devices.get", "Main")).Code.Value.ShouldBe("scr.api.not_found");
    }

    [Fact(DisplayName = "SCR_U_034: the devices are gone through once for all names, as long as the registry stays the same")]
    public async Task SCR_U_034_kept()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        await site.AnswerAsync("devices.get", "Main entrance");
        await site.AnswerAsync("devices.get", "Main entrance");
        await site.AnswerAsync("devices.get", "Back door");
        await site.RefusalAsync("devices.get", "Side door");
        site.Registry.Queries.ShouldBe(1);

        site.Registry.Change(site.DoorA, d => d with { DisplayName = Kernel.Text.LocalizedName.Of("Front door") });

        (await site.RefusalAsync("devices.get", "Main entrance")).Code.Value.ShouldBe("scr.api.not_found");
        (await site.AnswerAsync("devices.get", "Front door")).GetProperty("id").GetGuid().ShouldBe(site.DoorA.Value);
    }

    [Fact(DisplayName = "SCR_U_035: a selector finds what fits all its members; a place with the same name as another goes with those around it")]
    public async Task SCR_U_035_selector()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        site.Registry.Change(site.DoorB, d => d with { Tags = [site.Registry.Tags[0].Id] });

        (await Names(new { locations = Of("Building A") })).ShouldBe(["Camera 1", "Main entrance"]);
        (await Names(new { locations = Of("Building A/Floor 1", "Building B") })).ShouldBe(["Back door", "Camera 1", "Main entrance"]);
        (await Names(new { locations = new[] { site.FloorB.ToString() } })).ShouldBe(["Back door"]);
        (await Names(new { locations = Of("Building A"), types = Of("ac.door") })).ShouldBe(["Main entrance"]);
        (await Names(new { categories = Of("video") })).ShouldBe(["Camera 1"]);
        (await Names(new { tagsAll = Of("fire") })).ShouldBe(["Back door"]);
        (await Names(new { devices = new object[] { "Camera 1", new { id = site.DoorB.ToString() } } })).ShouldBe(["Back door", "Camera 1"]);

        (await site.RefusalAsync("devices.find", new { locations = Of("Floor 1") })).Code.Value.ShouldBe("scr.api.ambiguous_name");
        foreach (var unknown in new object[] { new { locations = Of("Building C") }, new { types = Of("ac.gate") }, new { tagsAny = Of("water") }, new { devices = Of("Side door") } })
        {
            (await site.RefusalAsync("devices.find", unknown)).Code.Value.ShouldBe("scr.api.not_found");
        }

        async Task<IEnumerable<string?>> Names(object query) => (await site.AnswerAsync("devices.find", query)).EnumerateArray().Select(d => d.GetProperty("name").GetString());
    }

    [Fact(DisplayName = "SCR_U_035: a place counts when the identity sees it or one in it")]
    public async Task SCR_U_035_places()
    {
        using var site = new SiteHarness();
        site.Rights.Scopes[(site.Robot, "operate.devices.view")] = new FakeRights.Some(new HashSet<DeviceId> { site.DoorA }, new HashSet<LocationId> { site.FloorA });

        (await site.AnswerAsync("devices.find", new { locations = Of("Building A") })).GetArrayLength().ShouldBe(1);
        (await site.AnswerAsync("devices.find", new { locations = Of("Floor 1") })).GetArrayLength().ShouldBe(1);
        (await site.RefusalAsync("devices.find", new { locations = Of("Building B") })).Code.Value.ShouldBe("scr.api.not_found");
    }

    [Fact(DisplayName = "SCR_U_035: more devices than one call gives out are refused, not cut off")]
    public async Task SCR_U_035_too_many()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        foreach (var i in Enumerable.Range(0, DevicesArea.MaxDevices - 2))
        {
            site.Registry.Add("ac.door", "Door " + i, site.FloorA);
        }

        (await site.AnswerAsync("devices.find", new { types = Of("ac.door") })).GetArrayLength().ShouldBe(DevicesArea.MaxDevices);
        site.Registry.Add("ac.door", "One more", site.FloorA);
        var refused = await site.RefusalAsync("devices.find", new { types = Of("ac.door") });
        (refused.Code.Value, refused.Args["max"]).ShouldBe(("scr.api.too_many_results", DevicesArea.MaxDevices));
    }

    [Fact(DisplayName = "SCR_U_036: without a usable script user every call is refused, also one that needs no right")]
    public async Task SCR_U_036_identity()
    {
        using var site = new SiteHarness();
        site.Calendars.Active["night"] = true;
        var person = site.Users.Add(UserKind.Person);
        site.Rights.GrantAll(person, "operate.devices.view");
        foreach (var unusable in new[] { default, UserId.New(), person })
        {
            (await site.CallAsync("time.inSchedule", "[\"night\"]", unusable)).Error.Code.Value.ShouldBe("scr.api.identity_unusable");
        }

        (await site.AnswerAsync("time.inSchedule", "night")).GetBoolean().ShouldBeTrue();
        foreach (var change in new Func<User, User>[]
            { u => u with { Enabled = false }, u => u with { Enabled = true, ValidUntil = site.Time.GetUtcNow() }, u => u with { ValidUntil = null, ValidFrom = site.Time.GetUtcNow().AddSeconds(1) } })
        {
            site.Users.Change(site.Robot, change);
            (await site.RefusalAsync("time.inSchedule", "night")).Code.Value.ShouldBe("scr.api.identity_unusable");
        }
    }

    [Fact(DisplayName = "SCR_U_037: the node counts the calls itself: so many pending, so many in a time; another script is not touched")]
    public async Task SCR_U_037_limits()
    {
        var slow = new SlowArea();
        using var site = new SiteHarness(slow);
        var waiting = Enumerable.Range(0, 3).Select(_ => Slow(site.Script)).ToList();
        (await Slow(site.Script)).Error.Code.Value.ShouldBe("scr.limit.pending");
        var other = Slow(Guid.NewGuid());
        slow.Go.SetResult();
        (await Task.WhenAll(waiting)).ShouldAllBe(a => a.IsSuccess);
        (await other).IsSuccess.ShouldBeTrue();
        (await Slow(site.Script)).IsSuccess.ShouldBeTrue();

        var rates = new CallRates(site.Time);
        var script = Guid.NewGuid();
        foreach (var _ in Enumerable.Range(0, CallRates.Burst / 20))
        {
            Ended(rates.Begin(script, 20, 50)).ShouldBeNull();
        }

        Ended(rates.Begin(script, 1, 50)).ShouldBe("scr.limit.calls");
        Ended(rates.Begin(Guid.NewGuid(), 1, 50)).ShouldBeNull();
        site.Time.Advance(TimeSpan.FromMilliseconds(100));
        Ended(rates.Begin(script, CallRates.PerSecond / 10, 50)).ShouldBeNull();
        Ended(rates.Begin(script, 1, 50)).ShouldBe("scr.limit.calls");

        Task<Result<string>> Slow(Guid of) =>
            site.Gateway.DispatchAsync(new ScriptApiCall(of, "doors", 1, site.Robot, "1", "storage.get", "[\"a\"]") { MaxPending = 3 }, SiteHarness.Ct);

        static string? Ended(Result<IDisposable> begun)
        {
            if (begun.TryGetValue(out var pending, out var error))
            {
                pending.Dispose();
                return null;
            }

            return error.Code.Value;
        }
    }

    [Fact(DisplayName = "SCR_U_037: a script that made no call long enough is not kept, one that waits or has not its whole budget again is")]
    public void SCR_U_037_idle()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var rates = new CallRates(time);
        var (waiting, busy) = (Guid.NewGuid(), Guid.NewGuid());
        var pending = rates.Begin(waiting, 1, 50).Value;
        foreach (var _ in Enumerable.Range(0, CallRates.Kept - 2))
        {
            rates.Begin(Guid.NewGuid(), 1, 50).Value.Dispose();
        }

        time.Advance(TimeSpan.FromSeconds((double)CallRates.Burst / CallRates.PerSecond));
        rates.Begin(busy, CallRates.Burst, 50).Value.Dispose();
        rates.Count.ShouldBe(CallRates.Kept);

        rates.Begin(Guid.NewGuid(), 1, 50).Value.Dispose();

        rates.Count.ShouldBe(3);
        rates.Begin(busy, 1, 50).Error.Code.Value.ShouldBe("scr.limit.calls");
        rates.Begin(waiting, 1, maxPending: 1).Error.Code.Value.ShouldBe("scr.limit.pending");
        pending.Dispose();
        rates.Begin(waiting, 1, maxPending: 1).IsSuccess.ShouldBeTrue();
    }

    [Theory(DisplayName = "SCR_U_038: an error says what the UI says, in the language of the identity")]
    [InlineData("en", "was not found")]
    [InlineData("fr", "est introuvable")]
    [InlineData("ar", "لم يُعثر")]
    [InlineData("fr-CA", "est introuvable")]
    [InlineData("xx", "was not found")]
    public async Task SCR_U_038_language(string language, string part)
    {
        using var site = new SiteHarness();
        site.Users.Change(site.Robot, u => u with { Language = language });

        var refused = await site.RefusalAsync("devices.get", "Side {name} door");

        refused.DeveloperDetail!.ShouldContain(part);
        refused.DeveloperDetail!.ShouldContain("Side {name} door");
    }

    [Fact(DisplayName = "SCR_U_038: a time in an error is ISO 8601 in UTC, in the text and in the details")]
    public void SCR_U_038_time()
    {
        var error = Error.Create(ErrorKind.TooManyRequests, "scr.limit.calls", ("max", new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.FromHours(1))));

        new ScriptErrorTexts().Of(error, "en").ShouldContain("2026-12-24T10:00:00.000Z");
        Watchpoint.Scripting.Internal.Host.ScriptResults.DetailsOf(error).ShouldBe("""{"max":"2026-12-24T10:00:00.000Z"}""");
    }

    [Fact(DisplayName = "SCR_U_038: what a module says for developers, and what goes wrong in the node, stays in the node")]
    public async Task SCR_U_038_nothing_inside()
    {
        using var site = new SiteHarness(new FailingArea());

        var told = await site.RefusalAsync("storage.get", "a");
        (told.Code.Value, told.DeveloperDetail).ShouldBe(("storage.broken", "storage.broken"));

        var thrown = await site.RefusalAsync("storage.delete", "a");
        thrown.Code.Value.ShouldBe("common.internal");
        thrown.DeveloperDetail.ShouldBe("An unexpected error occurred.");
    }

    [Fact(DisplayName = "SCR_U_041: a device, its state and its links")]
    public async Task SCR_U_041_devices()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        site.States.Set(site.DoorA, "doorPosition.position", WpValue.Enum("open"));

        var door = await site.AnswerAsync("devices.get", "Main entrance");
        door.GetRawText().ShouldBe(JsonSerializer.Serialize(new
        {
            id = site.DoorA.ToString(),
            name = "Main entrance",
            type = "ac.door",
            category = "accessControl",
            location = site.FloorA.ToString(),
            locationPath = Of("Site", "Building A", "Floor 1"),
            tags = Array.Empty<string>(),
            enabled = true,
            maintenance = false,
        }));

        var state = await site.AnswerAsync("device.state", door);
        (state.GetProperty("overall").GetString(), state.GetProperty("connectivity").GetString()).ShouldBe(("normalActive", "online"));
        state.GetProperty("properties").GetProperty("doorPosition.position").GetRawText().ShouldBe("""{"value":"open","quality":"good","time":"2026-12-24T11:00:00.000Z"}""");

        // From both ends.
        (await site.AnswerAsync("device.linked", "Main entrance", "cameraViews"))[0].GetProperty("name").GetString().ShouldBe("Camera 1");
        (await site.AnswerAsync("device.linked", "Camera 1", "cameraViews"))[0].GetProperty("name").GetString().ShouldBe("Main entrance");
        (await site.AnswerAsync("device.linked", "Main entrance", "controls")).GetArrayLength().ShouldBe(0);
    }

    [Fact(DisplayName = "SCR_U_041: a value that cannot be relied on is null, and keeps its quality in the state")]
    public async Task SCR_U_041_quality()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        (await Position()).ValueKind.ShouldBe(JsonValueKind.Null);
        foreach (var (quality, known) in new[] { (Quality.Good, true), (Quality.Uncertain, true), (Quality.Bad, false), (Quality.Stale, false) })
        {
            site.States.Set(site.DoorA, "doorPosition.position", WpValue.Enum("closed"), quality);
            (await Position()).ValueKind.ShouldBe(known ? JsonValueKind.String : JsonValueKind.Null);
        }

        site.States.Set(site.DoorA, "doorPosition.position", WpValue.Enum("closed"));
        site.States.ServerUnavailable = true;
        (await Position()).ValueKind.ShouldBe(JsonValueKind.Null);
        var kept = (await site.AnswerAsync("device.state", "Main entrance")).GetProperty("properties").GetProperty("doorPosition.position");
        (kept.GetProperty("value").GetString(), kept.GetProperty("quality").GetString()).ShouldBe(("closed", "stale"));

        (await site.RefusalAsync("device.prop", "Main entrance", "measurement.value")).Code.Value.ShouldBe("scr.api.not_found");

        Task<JsonElement> Position() => site.AnswerAsync("device.prop", "Main entrance", "doorPosition.position");
    }

    [Fact(DisplayName = "SCR_U_041: values are plain JSON, without the kind the product keeps them with")]
    public void SCR_U_041_values()
    {
        var at = new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.FromHours(1));
        var all = WpValue.List([WpValue.Bool(true), WpValue.Int(5), WpValue.Decimal(21.5m), WpValue.Enum("open"), WpValue.String("é"), WpValue.Timestamp(at), WpValue.Duration(TimeSpan.FromSeconds(90)),
            WpValue.Geo(48.5, 2.25), WpValue.Object(JsonDocument.Parse("""{"a":[1]}""").RootElement), WpValue.Null]);

        ScriptJson.Plain(all)!.ToJsonString().ShouldBe("""[true,5,21.5,"open","\u00E9","2026-12-24T10:00:00.000Z",90,{"lat":48.5,"lon":2.25},{"a":[1]},null]""");
        ScriptJson.Plain(null).ShouldBeNull();
    }

    [Fact(DisplayName = "SCR_U_041: a personal value is not known to a script whose identity may not see it")]
    public async Task SCR_U_041_personal()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        site.Rights.Grant(site.Robot, "operate.personalData.view", site.DoorB);
        foreach (var door in new[] { site.DoorA, site.DoorB })
        {
            site.States.Set(door, WithHolder.Holder.Value, WpValue.String("Somebody"));
            site.States.Set(door, "doorPosition.position", WpValue.Enum("open"));
        }

        (await Known("Main entrance")).ShouldBe((null, null, "open"));
        (await Known("Back door")).ShouldBe(("Somebody", "Somebody", "open"));

        async Task<(string? State, string? Value, string? Position)> Known(string door)
        {
            var properties = (await site.AnswerAsync("device.state", door)).GetProperty("properties");
            return (properties.GetProperty(WithHolder.Holder.Value).GetProperty("value").GetString(), (await site.AnswerAsync("device.prop", door, WithHolder.Holder.Value)).GetString(),
                properties.GetProperty("doorPosition.position").GetProperty("value").GetString());
        }
    }

    [Fact(DisplayName = "SCR_U_041: history is read as the identity; its refusals come through")]
    public async Task SCR_U_041_history()
    {
        using var site = new SiteHarness();
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        var at = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        site.History.Answer = new SeriesPoint[] { new(at, null, 1, 2.5m, 4, 3) };

        var points = await site.AnswerAsync("device.history", "Main entrance", "doorPosition.position", new { from = "2026-12-24T11:00:00+01:00", bucketSeconds = 60 });

        points.GetRawText().ShouldBe("""[{"time":"2026-12-24T10:00:00.000Z","value":null,"min":1,"avg":2.5,"max":4,"count":3}]""");
        site.History.Asked.Single().ShouldBe((site.Robot, new SeriesQuery(site.DoorA, PropertyPath.FromTrusted("doorPosition.position"), at, site.Time.GetUtcNow(), TimeSpan.FromMinutes(1))));

        site.History.Answer = HistoryErrors.TooManyPoints(5_000);
        var refused = await site.RefusalAsync("device.history", "Main entrance", "doorPosition.position", new { from = "2026-12-24T10:00:00Z", to = "2026-12-24T11:00:00Z" });
        refused.Code.Value.ShouldBe("history.query.too_many_points");
        site.History.Asked[^1].Query.Bucket.ShouldBeNull();
    }

    [Fact(DisplayName = "SCR_U_042: calendars by key, and the clock on the wall of the site or of another zone")]
    public async Task SCR_U_042_time()
    {
        using var site = new SiteHarness();
        site.Calendars.Active["night"] = false;
        (await site.AnswerAsync("time.inSchedule", "night")).GetBoolean().ShouldBeFalse();
        (await site.RefusalAsync("time.inSchedule", "nacht")).Code.Value.ShouldBe("scr.api.not_found");

        (await site.AnswerAsync("time.zoned")).GetRawText().ShouldBe(
            """{"zone":"Europe/Paris","year":2026,"month":12,"day":24,"hour":13,"minute":0,"second":0,"weekday":4,"offsetMinutes":60}""");
        var sunday = await site.AnswerAsync("time.zoned", "America/New_York", "2026-07-05T03:30:00Z");
        (sunday.GetProperty("day").GetInt32(), sunday.GetProperty("hour").GetInt32(), sunday.GetProperty("weekday").GetInt32(), sunday.GetProperty("offsetMinutes").GetInt32()).ShouldBe((4, 23, 6, -240));
        (await site.AnswerAsync("time.zoned", null, "2026-12-27T12:00:00Z")).GetProperty("weekday").GetInt32().ShouldBe(7);
        (await site.RefusalAsync("time.zoned", "Europe/Atlantis")).Code.Value.ShouldBe("scr.api.not_found");
    }

    private static string[] Of(params string[] values) => values;

    private sealed class SlowArea : IScriptApiArea
    {
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ScriptApiMethod> Methods =>
        [
            new("storage.get", async (_, ct) =>
            {
                await Go.Task.WaitAsync(ct);
                return "null";
            }),
        ];
    }

    private sealed class FailingArea : IScriptApiArea
    {
        public IReadOnlyList<ScriptApiMethod> Methods =>
        [
            new("storage.get", (_, _) => Task.FromResult<Result<string>>(Error.Conflict("storage.broken") with { DeveloperDetail = "table kv at 10.0.0.1" })),
            new("storage.delete", (_, _) => throw new InvalidOperationException("table kv at 10.0.0.1")),
        ];
    }
}
