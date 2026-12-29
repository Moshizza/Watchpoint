using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shouldly;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Templates;
using Watchpoint.Automations.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Xunit;

namespace Watchpoint.Automations.Tests;

public sealed partial class TemplateTests : IDisposable
{
    private static readonly string[] _languages = ["fr", "ar"];

    private readonly EngineSite _s = new();

    private Harness _h => _s.Harness;

    /// <summary>The capability each device was chosen for.</summary>
    private readonly Dictionary<string, string[]> _kinds = [];

    public void Dispose() => _s.Dispose();

    public static TheoryData<string> Keys => [.. AutomationTemplates.All.Select(t => t.Key)];

    private static AutomationTemplate Find(string key) => AutomationTemplates.All.Single(t => t.Key == key);

    /// <summary>An answer to each question, as the wizard gives it.</summary>
    private JsonNode Answer(TemplateAsk ask) => ask.Kind switch
    {
        "location" => _h.BuildingA.Value.ToString(),
        "devices" => new JsonArray([.. ask.Capabilities!.Select(DeviceWith)]),
        "people" or "audience" => new JsonObject { ["groups"] = new JsonArray(Guid.NewGuid().ToString()) },
        "timeOfDay" or "duration" => ask.Default.ShouldNotBeNull(),
        "number" => 120,
        "yesNo" => false,
        _ => throw new InvalidOperationException($"No answer to {ask.Kind}."),
    };

    private JsonNode DeviceWith(string capability)
    {
        var id = _h.Registry.Add(TypeWith(capability), _h.BuildingA).Value.ToString();
        _kinds[id] = [capability];
        return id;
    }

    private static string TypeWith(string capability) => capability switch
    {
        "binaryValue" => "generic.binary-input",
        "zoneInput" => "intrusion.zone",
        "armable" => "intrusion.area",
        "video" => "video.camera",
        "measurement" => "generic.analog-input",
        _ => throw new InvalidOperationException($"No type with {capability}."),
    };

    private JsonObject Fill(AutomationTemplate template, string? language = null, Action<Dictionary<string, JsonNode>>? change = null)
    {
        var answers = template.Asks.ToDictionary(a => a.Name, Answer);
        answers["identity"] = _h.Robot.Value.ToString();
        change?.Invoke(answers);
        var document = Fill(JsonNode.Parse(template.Document.GetRawText())!, answers, language).AsObject();
        document["key"] = template.Key;
        document["name"] = new JsonObject { ["default"] = template.Name.Default };
        document["enabled"] = true;
        return document;
    }

    private JsonNode Fill(JsonNode node, Dictionary<string, JsonNode> answers, string? language)
    {
        switch (node)
        {
            case JsonObject o when o.TryGetPropertyValue("$text", out var text):
                return Fill((language is null ? text!["default"] : text!["translations"]![language])!.DeepClone(), answers, language);
            case JsonObject o when o.TryGetPropertyValue("$kinds", out var kinds):
                var chosen = answers[(string)kinds!["of"]!].AsArray().SelectMany(d => _kinds[(string)d!]).ToHashSet();
                var parts = kinds["conditions"]!.AsObject().Where(c => chosen.Contains(c.Key)).Select(c => (Capability: c.Key, Condition: (string)c.Value!)).ToList();
                return parts.Count == 1 ? parts[0].Condition : string.Join(" || ", parts.Select(c => $"(has(device.{c.Capability}) && {c.Condition})"));
            case JsonObject o:
                return new JsonObject(o.Where(m => m.Key != "$if").Select(m => KeyValuePair.Create(m.Key, (JsonNode?)Fill(m.Value!, answers, language))));
            case JsonArray a:
                return new JsonArray([.. a.Where(i => IsThere(i!, answers)).Select(i => Fill(i!, answers, language))]);
            case JsonValue v when v.TryGetValue<string>(out var said):
                return Gap().Match(said) is { Success: true } whole && whole.Value == said
                    ? answers[whole.Groups[1].Value].DeepClone()
                    : Gap().Replace(said, m => answers[m.Groups[1].Value].ToString());
            default:
                return node.DeepClone();
        }
    }

    private static bool IsThere(JsonNode node, Dictionary<string, JsonNode> answers) =>
        node is not JsonObject o || (string?)o["$if"] is not { } name || (answers.TryGetValue(name, out var said) && said.ToJsonString() is not ("false" or "[]"));

    [GeneratedRegex(@"\$\{([a-z][a-zA-Z]*)\}")]
    private static partial Regex Gap();

    [Theory]
    [MemberData(nameof(Keys))]
    public void AUT_U_076_Every_template_becomes_an_automation_that_can_be_published(string key)
    {
        var template = Find(key);
        foreach (var language in (string?[])[null, .. _languages])
        {
            _h.Compile(Fill(template, language)).Problems.Lines().ShouldBeEmpty();
        }

        // Nothing is asked for in vain, and no gap is left that nobody is asked about.
        var gaps = Gap().Matches(template.Document.GetRawText()).Select(m => m.Groups[1].Value).Concat(Conditions().Matches(template.Document.GetRawText()).Select(m => m.Groups[1].Value)).Distinct();
        gaps.ShouldBe(["identity", .. template.Asks.Select(a => a.Name)], ignoreOrder: true);
    }

    [GeneratedRegex("\"\\$if\": \"([a-z][a-zA-Z]*)\"")]
    private static partial Regex Conditions();

    [Fact]
    public void AUT_U_224_Cameras_are_in_a_template_only_when_they_were_asked_for_and_hold_up_nothing()
    {
        IReadOnlyList<Flow> Ways(string key, Action<Dictionary<string, JsonNode>>? change = null)
        {
            var compiled = _h.Compile(Fill(Find(key), change: change));
            compiled.Problems.Lines().ShouldBeEmpty();
            return compiled.Compiled.ShouldNotBeNull().Automation.Steps.OfType<Step.Parallel>().ShouldHaveSingleItem().Ways;
        }

        Ways("fire-doors").Count.ShouldBe(3);
        Ways("fire-doors")[^1].Steps.ShouldHaveSingleItem().ShouldBeOfType<Step.ShowOnScreens>().ContinueOnFailure.ShouldBe(true);
        Ways("fire-doors", a => a["cameras"] = new JsonArray()).SelectMany(w => w.Steps).ShouldNotContain(s => s is Step.OnCameras);
        Ways("door-forced", a => a["picture"] = true)[0].Steps.ShouldHaveSingleItem().ShouldBeOfType<Step.Snapshot>().ContinueOnFailure.ShouldBe(true);
        Ways("door-forced", a => a["picture"] = false).SelectMany(w => w.Steps).ShouldNotContain(s => s is Step.OnCameras);
        foreach (var ask in AutomationTemplates.All.SelectMany(t => t.Asks.Where(a => a.When is not null).Select(a => (Template: t, Ask: a))))
        {
            ask.Template.Asks.Select(a => a.Name).ShouldContain(ask.Ask.When!);
        }
    }

    [Fact]
    public void AUT_U_076_The_texts_of_the_templates_are_there_in_every_language()
    {
        static IEnumerable<LocalizedName> Texts(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Object when node.TryGetProperty("translations", out _) => [node.Deserialize<LocalizedName>(JsonSerializerOptions.Web)!],
            JsonValueKind.Object => node.EnumerateObject().SelectMany(m => Texts(m.Value)),
            JsonValueKind.Array => node.EnumerateArray().SelectMany(Texts),
            _ => [],
        };

        static string[] Named(string text) => [.. Placeholder().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal)];

        AutomationTemplates.All.Select(t => t.Key).ShouldBe(["lockdown", "fire-doors", "door-forced", "evening-arming", "car-park-full"]);
        foreach (var template in AutomationTemplates.All)
        {
            LocalizedName[] texts = [template.Name, template.Description, .. template.Notes, .. template.Asks.Select(a => a.Label), .. template.Asks.Select(a => a.Hint).OfType<LocalizedName>(), .. Texts(template.Document)];
            foreach (var text in texts)
            {
                text.Default.ShouldNotBeNullOrWhiteSpace();
                foreach (var language in _languages)
                {
                    text.Translations.ShouldContainKey(language, text.Default);
                    text.Translations[language].ShouldNotBeNullOrWhiteSpace();
                    Named(text.Translations[language]).ShouldBe(Named(text.Default));
                }
            }
        }
    }

    [GeneratedRegex(@"\{\{[^}]*\}\}|\$\{[^}]*\}")]
    private static partial Regex Placeholder();

    [Fact]
    public void AUT_U_076_The_fire_template_opens_the_doors_before_and_without_anything_else()
    {
        var automation = _h.Compile(Fill(Find("fire-doors"), change: a => a["safety"] = true)).Compiled.ShouldNotBeNull().Automation;
        automation.Safety.ShouldBeTrue();
        var ways = automation.Steps.OfType<Step.Parallel>().ShouldHaveSingleItem().Ways;
        ways.Count.ShouldBe(3);
        var release = ways[0].Steps[0].ShouldBeOfType<Step.Command>();
        release.ContinueOnFailure.ShouldBe(true);
        release.CommandPath.Value.ShouldBe("doorMode.setMode");
        ways[1].Steps.ShouldHaveSingleItem().ShouldBeOfType<Step.Notify>().ContinueOnFailure.ShouldBe(true);
        ways.SelectMany(w => w.Steps).ShouldNotContain(s => s is Step.AskOperator);
    }

    [Theory]
    [InlineData("fire-doors", "all", null)]
    [InlineData("fire-doors", "one silent", "1/1")]
    [InlineData("fire-doors", "none", "0/2")]
    [InlineData("fire-doors", "refused", "0/0")]
    [InlineData("lockdown", "all", null)]
    [InlineData("lockdown", "one silent", "1/1")]
    [InlineData("lockdown", "refused", "0/0")]
    [InlineData("evening-arming", "all", null)]
    [InlineData("evening-arming", "one silent", "1/1")]
    [InlineData("evening-arming", "refused", "0/0")]
    public async Task AUT_U_206_An_alarm_counts_every_device_that_did_not_say_done(string key, string devices, string? counts)
    {
        _s.Answer = devices == "none" ? CommandRecordKinds.TimedOut : CommandRecordKinds.Succeeded;
        if (devices == "one silent")
        {
            _s.Silent.Add(_h.DoorA2);
        }

        if (devices == "refused")
        {
            _h.Commands.OnRequest = _ => Task.FromResult(Result.Failure<CommandAccepted>(CommandErrors.GroupTooLarge(5_000, 5_001)));
        }

        // Nobody is there to answer: the question goes on by itself, soon. The devices have long: a machine that stalls does not make them late.
        var document = Fill(Find(key));
        foreach (var node in Nodes(document))
        {
            switch ((string?)node["type"])
            {
                case "askOperator":
                    (node["default"], node["timeout"]) = ("yes", "PT30S");
                    break;
                case "command":
                    node["timeout"] = "PT5M";
                    break;
            }
        }

        var id = await _h.PublishAsync(document);
        await using var engine = await EngineNode.CreateAsync(_s);
        engine.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run ends", TimeSpan.FromSeconds(1));

        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Effects.Done.OfType<AlarmToRaise>().Select(a => string.Join('/', Number().Matches(a.Text).Select(m => m.Value))).ShouldBe(counts is null ? [] : [counts]);
    }

    [Theory]
    [InlineData("works")]
    [InlineData("refuses")]
    [InlineData("hangs")]
    public async Task AUT_U_228_A_forced_door_is_told_and_nobody_going_there_raises_the_alarm_whatever_the_camera_does(string camera)
    {
        _h.Registry.Cameras[_h.DoorA1] = [_h.Registry.Add("video.camera", _h.BuildingA)];
        _s.Effects.Refuses = what => camera == "refuses" && what is PictureToTake ? Error.Conflict("video.camera.offline") : null;
        _s.Effects.Hangs = camera == "hangs";
        var id = await _h.PublishAsync(Fill(Find("door-forced"), change: a => a["picture"] = true));
        await using var engine = await EngineNode.CreateAsync(_s);
        engine.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Effects.Done.OfType<MessageToSend>().Any(), "the message does not wait for the camera");
        await _s.UntilAsync(() => _s.Ended().Count == 1, "nobody answers in time", TimeSpan.FromSeconds(5));

        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Effects.Done.OfType<AlarmToRaise>().ShouldHaveSingleItem().Device.ShouldBe(_h.DoorA1);
        _s.Effects.Done.OfType<PictureToTake>().Count().ShouldBe(camera == "refuses" ? 0 : 1);
    }

    private static IEnumerable<JsonObject> Nodes(JsonNode? node) => node switch
    {
        JsonObject o => [.. o.ContainsKey("type") ? [o] : Array.Empty<JsonObject>(), .. o.SelectMany(m => Nodes(m.Value))],
        JsonArray a => a.SelectMany(Nodes),
        _ => [],
    };

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();

    [Theory]
    [InlineData("device.binaryValue.value == true", "binaryValue")]
    [InlineData("device.zoneInput.state == 'active'", "zoneInput")]
    [InlineData("(has(device.binaryValue) && device.binaryValue.value == true) || (has(device.zoneInput) && device.zoneInput.state == 'active')", "zoneInput", "binaryValue")]
    public void AUT_U_076_The_fire_template_works_with_each_kind_of_contact_and_with_both(string condition, params string[] kinds)
    {
        var document = Fill(Find("fire-doors"), change: a => a["contacts"] = new JsonArray([.. kinds.Select(DeviceWith)]));

        ((string?)document["trigger"]!["condition"]).ShouldBe(condition);
        _h.Compile(document).Problems.Lines().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(5_001)]
    public async Task AUT_U_207_More_devices_than_one_command_can_reach_are_refused_with_both_numbers(int doors)
    {
        _h.Registry.PageSize = 1_000;
        for (var i = 2; i < doors; i++)
        {
            _h.Registry.Add("ac.door", _h.BuildingA);
        }

        var problems = (await _h.ValidateAsync(Fill(Find("fire-doors")))).Where(p => p.Severity == ProblemSeverity.Error).ToList();
        if (doors <= 5_000)
        {
            problems.ShouldBeEmpty();
            return;
        }

        var problem = problems.ShouldHaveSingleItem();
        (problem.Code, problem.Path, problem.Args["max"], problem.Args["count"]).ShouldBe(("commands.group.too_large", "/nodes/0/branches/0/nodes/0/target", 5_000, doors));
    }

    [Theory]
    [InlineData("location", "lockdown")]
    [InlineData("areas", "evening-arming")]
    public void AUT_U_076_An_answer_that_names_nothing_never_means_everything(string ask, string key) =>
        _h.Compile(Fill(Find(key), change: a => a[ask] = ask == "areas" ? new JsonArray() : "")).Compiled.ShouldBeNull();
}
