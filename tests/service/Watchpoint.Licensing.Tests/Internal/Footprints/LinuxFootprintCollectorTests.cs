using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

public class LinuxFootprintCollectorTests
{
    private const string CpuInfo = """
        processor	: 0
        model name	: Intel(R) Xeon(R) CPU
        cpu family	: 6
        model		: 85
        stepping	: 7

        """;

    [Fact]
    public void LIC_U_007_Board_uses_product_uuid_when_readable()
    {
        using var root = new TempRoot();
        root.Write("4c4c4544-0051-5a10-8035-c3c04f465931\n", "sys", "class", "dmi", "id", "product_uuid");
        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Board).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, "4c4c4544-0051-5a10-8035-c3c04f465931"));
    }

    [Fact]
    public void LIC_U_014_Board_falls_back_to_hostinfo_json_captured_by_the_installer()
    {
        using var root = new TempRoot();
        root.Write("""{"board":"captured-board-value"}""", "etc", "watchpoint", "hostinfo.json");
        var result = new LinuxFootprintCollector(root.Path, owner: RootFile.OwnerOf(root.Path)!.Value).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Board).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, "captured-board-value"));
    }

    [Fact]
    public void LIC_U_008_Cpu_combines_model_name_and_family_model_stepping()
    {
        using var root = new TempRoot();
        root.Write(CpuInfo, "proc", "cpuinfo");
        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Cpu).ShouldNotBeNull();
    }

    [Fact]
    public void LIC_U_009_Os_uses_machine_id()
    {
        using var root = new TempRoot();
        root.Write("3f6a8c9e0d1b2a4f5e6d7c8b9a0f1e2d\n", "etc", "machine-id");
        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Os).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Os, "3f6a8c9e0d1b2a4f5e6d7c8b9a0f1e2d"));
    }

    [Fact]
    public void LIC_U_010_Disk_uses_sys_block_device_serial_for_the_root_device()
    {
        using var root = new TempRoot();
        root.Write("/dev/sda2 / ext4 rw,relatime 0 0\n", "proc", "mounts");
        root.Write("WD-DISK-SERIAL-9\n", "sys", "block", "sda", "device", "serial");
        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Disk).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, "WD-DISK-SERIAL-9"));
    }

    [Fact]
    public void LIC_U_013_Disk_falls_back_to_udev_data_ID_SERIAL_when_sys_block_serial_is_absent()
    {
        using var root = new TempRoot();
        root.Write("/dev/sda2 / ext4 rw,relatime 0 0\n", "proc", "mounts");
        root.Write("N:sda\nE:ID_SERIAL=UDEV-SERIAL-7\n", "run", "udev", "data", "b8:0");
        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Disk).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, "UDEV-SERIAL-7"));
    }

    [Fact]
    public void LIC_U_011_Primary_nic_excludes_virtual_interfaces_and_picks_lowest_mac()
    {
        using var root = new TempRoot();
        root.MakeDir("sys", "class", "net", "lo");
        root.Write("00:00:00:00:00:00\n", "sys", "class", "net", "lo", "address");

        root.MakeDir("sys", "class", "net", "docker0");
        root.Write("02:42:ac:11:00:01\n", "sys", "class", "net", "docker0", "address");

        root.MakeDir("sys", "class", "net", "eth1", "device");
        root.Write("aa:bb:cc:dd:ee:ff\n", "sys", "class", "net", "eth1", "address");

        root.MakeDir("sys", "class", "net", "eth0", "device");
        root.Write("00:11:22:33:44:55\n", "sys", "class", "net", "eth0", "address");

        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Nic).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Nic, "00:11:22:33:44:55"));
    }

    [Fact]
    public void LIC_U_012_Placeholder_product_uuid_makes_the_component_absent_not_a_fallback()
    {
        // A readable placeholder (unlike a genuinely unreadable file) means the component is absent: the
        // hostinfo.json fallback is for root-only unreadability, not for placeholder values.
        using var root = new TempRoot();
        root.Write("00000000-0000-0000-0000-000000000000\n", "sys", "class", "dmi", "id", "product_uuid");
        root.Write("""{"board":"fallback-value"}""", "etc", "watchpoint", "hostinfo.json");
        var result = new LinuxFootprintCollector(root.Path, owner: RootFile.OwnerOf(root.Path)!.Value).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Board).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_015_Full_footprint_combines_all_five_components()
    {
        using var root = new TempRoot();
        root.Write("4c4c4544-0051-5a10-8035-c3c04f465931\n", "sys", "class", "dmi", "id", "product_uuid");
        root.Write(CpuInfo, "proc", "cpuinfo");
        root.Write("3f6a8c9e0d1b2a4f5e6d7c8b9a0f1e2d\n", "etc", "machine-id");
        root.Write("/dev/sda2 / ext4 rw,relatime 0 0\n", "proc", "mounts");
        root.Write("WD-DISK-SERIAL-9\n", "sys", "block", "sda", "device", "serial");
        root.MakeDir("sys", "class", "net", "eth0", "device");
        root.Write("00:11:22:33:44:55\n", "sys", "class", "net", "eth0", "address");

        var footprint = new LinuxFootprintCollector(root.Path).Collect().ShouldBeSuccess();
        foreach (var kind in FootprintComponent.All)
        {
            footprint.Get(kind).ShouldNotBeNull();
        }
    }

    [Theory]
    [InlineData("fpu vme hypervisor sse", VirtualisationKind.Other)]
    [InlineData("fpu vme sse", VirtualisationKind.None)]
    public void LIC_U_234_A_processor_of_a_virtual_machine_says_so(string flags, object expected)
    {
        using var root = new TempRoot();
        root.Write("Somebody", "sys", "class", "dmi", "id", "sys_vendor");
        root.Write(CpuInfo + "\nflags\t\t: " + flags + "\n", "proc", "cpuinfo");

        new LinuxFootprintCollector(root.Path).Virtualisation().ShouldBe((VirtualisationKind)expected);
    }
}
