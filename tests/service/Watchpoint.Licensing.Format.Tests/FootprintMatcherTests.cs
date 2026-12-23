using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class FootprintMatcherTests
{
    private static Footprint Full(string board = "A", string cpu = "B", string os = "C", string disk = "D", string nic = "E") => Footprint.Create(new Dictionary<FootprintComponentKind, string?>
    {
        [FootprintComponentKind.Board] = board,
        [FootprintComponentKind.Cpu] = cpu,
        [FootprintComponentKind.Os] = os,
        [FootprintComponentKind.Disk] = disk,
        [FootprintComponentKind.Nic] = nic,
    });

    [Fact]
    public void LIC_U_017_Five_of_five_match()
    {
        var match = FootprintMatcher.Match(Full(), Full());
        match.MatchedCount.ShouldBe(5);
        match.IsMatch.ShouldBeTrue();
    }

    [Fact]
    public void LIC_U_017_Exactly_three_of_five_still_matches()
    {
        var licensed = Full();
        var current = Full(board: "different", cpu: "different");
        var match = FootprintMatcher.Match(licensed, current);
        match.MatchedCount.ShouldBe(3);
        match.IsMatch.ShouldBeTrue();
    }

    [Fact]
    public void LIC_U_017_Two_of_five_does_not_match()
    {
        var licensed = Full();
        var current = Full(board: "different", cpu: "different", os: "different");
        var match = FootprintMatcher.Match(licensed, current);
        match.MatchedCount.ShouldBe(2);
        match.IsMatch.ShouldBeFalse();
    }

    [Fact]
    public void LIC_U_017_Absent_component_never_counts_as_equal_even_when_both_absent()
    {
        var licensed = Footprint.Create(new Dictionary<FootprintComponentKind, string?>
        {
            [FootprintComponentKind.Board] = null, [FootprintComponentKind.Cpu] = "B", [FootprintComponentKind.Os] = "C",
            [FootprintComponentKind.Disk] = "D", [FootprintComponentKind.Nic] = "E",
        });
        var current = Footprint.Create(new Dictionary<FootprintComponentKind, string?>
        {
            [FootprintComponentKind.Board] = null, [FootprintComponentKind.Cpu] = "B", [FootprintComponentKind.Os] = "C",
            [FootprintComponentKind.Disk] = "D", [FootprintComponentKind.Nic] = "different",
        });
        var match = FootprintMatcher.Match(licensed, current);
        match.MatchedCount.ShouldBe(3); // cpu, os, disk; board absent on both does not count, nic differs
        match.MatchedComponents.ShouldNotContain(FootprintComponentKind.Board);
    }
}
