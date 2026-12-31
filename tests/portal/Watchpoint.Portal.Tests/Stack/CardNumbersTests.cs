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

    [Fact]
    public void LPT_U_118_A_part_of_the_last_group_is_inside_it() => CardNumbers.OnlyInNamesAndIds("0b6f7c1e-2f4d-4c8a-9d3e-a01629344976", "01629344976").ShouldBeTrue();
}
