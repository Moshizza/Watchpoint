using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

/// <summary>The real collectors on the machine that runs the tests: CI runs this class on Linux and on Windows (spec LIC §5.1).</summary>
[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class ThisMachineTests
{
    [Fact]
    public void LIC_I_001_The_footprint_of_this_machine_is_the_same_twice()
    {
        var first = Collector().Collect();
        var second = Collector().Collect();

        if (!OperatingSystem.IsWindows() && !first.IsSuccess)
        {
            // Tests that run in a container without a host id: the refusal is the answer, twice (LIC-I-002 has one).
            second.Error.Code.ShouldBe(first.Error.Code);
            first.Error.Code.Value.ShouldBe(Watchpoint.Licensing.Contracts.LicensingErrors.ContainerWithoutHostId);
            return;
        }

        second.Value.Components.ShouldBe(first.Value.Components, ignoreOrder: true);
        var found = Enum.GetValues<FootprintComponentKind>().Where(k => first.Value.Get(k) is not null).ToList();
        if (OperatingSystem.IsWindows())
        {
            // The disk of a virtual machine may have no serial number.
            new[] { FootprintComponentKind.Board, FootprintComponentKind.Cpu, FootprintComponentKind.Os, FootprintComponentKind.Nic }.Except(found).ShouldBeEmpty();
        }
        else
        {
            found.ShouldContain(FootprintComponentKind.Cpu);
        }
    }

    private static IFootprintCollector Collector() => OperatingSystem.IsWindows() ? new WindowsFootprintCollector(new WmiWindowsHardwareInfo()) : new LinuxFootprintCollector();
}
