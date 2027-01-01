using System.Text.Json;
using Shouldly;
using Xunit;

namespace Watchpoint.Portal.Tests.Stack;

/// <summary>What the scan of the portal lets through as no number of a credit card.</summary>
public sealed class CardNumbersTests
{
    private const string Number = "501629344976";
    private const string Id = "0b6f7c1e-2f4d-4c8a-9d3e-" + Number;
    private const string Name = "aaaaaaaa50162934497600aaaaaaaaaa";

    [Theory]
    [InlineData($"{{\"id\":\"{Id}\"}}", true)]
    [InlineData($"{{\"name\":\"{Name}\"}}", true)]
    [InlineData($"{Id} {Name}", true)]
    [InlineData($"{{\"licenceId\":\"L-{Id}\"}}", true)]
    [InlineData($"{{\"card\":\"{Number}\"}}", false)]
    [InlineData($"{Id} {Number}", false)]
    [InlineData($"{{\"id\":\"x-{Number}\"}}", false)]
    [InlineData($"{Id}7", false)]
    [InlineData($"{Id}-1", false)]
    [InlineData($"f{Id}", false)]
    [InlineData($"f-{Id}", false)]
    [InlineData($"-{Id}", false)]
    [InlineData("nothing", false)]
    public void LPT_U_118_A_number_counts_only_inside_a_name_or_the_last_group_of_an_id(string page, bool harmless) => CardNumbers.OnlyInNamesAndIds(page, Number).ShouldBe(harmless);

    /// <summary>The details of an audit entry are JSON in a text of JSON, in which the quote before an id is written <c>\\u0022</c>: its digits are not the id's.</summary>
    [Theory]
    [InlineData($"{{\"id\":\"{Id}\"}}", true)]
    [InlineData($"{{\"name\":\"{Name}\"}}", true)]
    [InlineData($"{{\"licence\":{{\"ids\":[\"{Id}\"]}}}}", true)]
    [InlineData($"{{\"card\":\"{Number}\"}}", false)]
    [InlineData($"{{\"card\":{Number}}}", false)]
    [InlineData($"{{\"{Number}\":1}}", false)]
    [InlineData($"{{\"id\":\"{Id}\",\"card\":{Number}}}", false)]
    [InlineData(Number, false)]
    public void LPT_U_118_Json_in_a_text_of_json_is_judged_as_it_reads(string details, bool harmless)
    {
        var page = JsonSerializer.Serialize(new { items = new[] { new { action = "request.received", details } } });

        CardNumbers.OnlyInNamesAndIds(page, Number).ShouldBe(harmless, page);
    }

    [Fact]
    public void LPT_U_118_A_part_of_the_last_group_is_inside_it() => CardNumbers.OnlyInNamesAndIds("0b6f7c1e-2f4d-4c8a-9d3e-a01629344976", "01629344976").ShouldBeTrue();

    [Fact]
    public void LPT_U_118_What_stands_around_a_number_is_shown()
    {
        CardNumbers.Around($"{{\"a\":{Number}}} {new string('x', 100)} -{Number}", Number).Split('\n').ShouldBe([$"{{\"a\":{Number}}} {new string('x', 58)}", $"{new string('x', 58)} -{Number}"]);
        CardNumbers.Around("nothing", Number).ShouldBe("It is not in the page, which has 7 characters.");
    }
}
