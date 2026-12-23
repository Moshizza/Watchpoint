using Shouldly;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

[Trait("layer", "I")]
[Trait("spec", "TST")]
public sealed class HostProcessOutputTests
{
    [Fact]
    public void TST_I_011_The_output_of_a_test_host_keeps_its_first_and_last_lines()
    {
        var output = new HostProcess.OutputLines();
        foreach (var number in Enumerable.Range(1, 260))
        {
            output.Add($"line {number}");
        }

        output.ToString().Split(Environment.NewLine).ShouldBe(Enumerable.Range(1, 260).Select(n => $"line {n}"), "nothing is left out yet");

        output.Add(null);
        output.Add("line 261");
        output.Add("line 262");

        var lines = output.ToString().Split(Environment.NewLine);
        lines.Take(60).ShouldBe(Enumerable.Range(1, 60).Select(n => $"line {n}"));
        lines[60].ShouldBe("... 2 lines left out ...");
        lines.Skip(61).ShouldBe(Enumerable.Range(63, 200).Select(n => $"line {n}"));
    }
}
