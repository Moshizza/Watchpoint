using System.Runtime.Versioning;
using System.Security.Cryptography;
using Shouldly;
using Watchpoint.Licensing.Contracts;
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

        second.Value.Footprint.Components.ShouldBe(first.Value.Footprint.Components, ignoreOrder: true);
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

    [Fact]
    public void LIC_I_013_The_chip_of_this_machine_answers_the_same_twice_or_refuses()
    {
        // No server of the tests has a chip for certain; what a real one does is in Architecture/tests/real-machines.md.
        if (!OperatingSystem.IsWindows())
        {
            new LinuxChip("/dev/tpmrm0-none").Read().State.ShouldBe(ChipState.Missing);
            return;
        }

        new WindowsChip().Read().State.ShouldBe(ChipState.NotSupported);
        var name = "Watchpoint test " + Guid.NewGuid().ToString("N");
        var chip = new WindowsChip(inUse: true, name);
        try
        {
            var first = chip.Read();
            chip.Read().ShouldBe(first);
            TestContext.Current.SendDiagnosticMessage("This machine has a chip that Windows can use.");
        }
        catch (CryptographicException ex)
        {
            TestContext.Current.SendDiagnosticMessage("No chip that Windows can use: {0}", ex.Message);
        }
        finally
        {
            Forget(name);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Forget(string name)
    {
        try
        {
            using var key = CngKey.Open(name, new CngProvider("Microsoft Platform Crypto Provider"), CngKeyOpenOptions.MachineKey);
            key.Delete();
        }
        catch (CryptographicException)
        {
            // None was made.
        }
    }

    private static IFootprintCollector Collector() => OperatingSystem.IsWindows() ? new WindowsFootprintCollector(new WmiWindowsHardwareInfo()) : new LinuxFootprintCollector();
}
