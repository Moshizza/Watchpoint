using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

public class WindowsFootprintCollectorTests
{
    private sealed class FakeHardwareInfo : IWindowsHardwareInfo
    {
        public string? ProductUuid;
        public string? BaseBoardSerial;
        public string? ProcessorInfo;
        public string? MachineGuidValue;
        public string? DiskSerial;
        public List<WindowsNetworkAdapter> Adapters = [];

        public string? ComputerSystemProductUuid() => ProductUuid;

        public string? BaseBoardSerialNumber() => BaseBoardSerial;

        public string? ProcessorNameAndId() => ProcessorInfo;

        public string? MachineGuid() => MachineGuidValue;

        public string? SystemDiskSerial() => DiskSerial;

        public IReadOnlyList<WindowsNetworkAdapter> NetworkAdapters() => Adapters;

        public SmbiosInfo? Smbios() => null;
    }

    [Fact]
    public void LIC_U_006_Board_uses_product_uuid_when_present()
    {
        var hw = new FakeHardwareInfo { ProductUuid = "12345678-aaaa-bbbb-cccc-1234567890ab" };
        var result = new WindowsFootprintCollector(hw).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Board).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, hw.ProductUuid));
    }

    [Fact]
    public void LIC_U_006_Board_falls_back_to_baseboard_serial_when_product_uuid_is_a_placeholder()
    {
        var hw = new FakeHardwareInfo { ProductUuid = "00000000-0000-0000-0000-000000000000", BaseBoardSerial = "BB-SERIAL-1" };
        var result = new WindowsFootprintCollector(hw).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Board).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, hw.BaseBoardSerial));
    }

    [Fact]
    public void LIC_U_008_Cpu_combines_name_and_processor_id()
    {
        var hw = new FakeHardwareInfo { ProcessorInfo = "Intel(R) Core(TM)|BFEBFBFF000906EA" };
        var result = new WindowsFootprintCollector(hw).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Cpu).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Cpu, hw.ProcessorInfo));
    }

    [Fact]
    public void LIC_U_009_Os_uses_machine_guid()
    {
        var hw = new FakeHardwareInfo { MachineGuidValue = "a1b2c3d4-0000-1111-2222-333344445555" };
        var result = new WindowsFootprintCollector(hw).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Os).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Os, hw.MachineGuidValue));
    }

    [Fact]
    public void LIC_U_010_Disk_uses_the_system_disk_serial()
    {
        var hw = new FakeHardwareInfo { DiskSerial = "WD-SYSTEM-DISK-1" };
        var result = new WindowsFootprintCollector(hw).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Disk).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, hw.DiskSerial));
    }

    [Fact]
    public void LIC_U_011_Primary_nic_excludes_virtual_adapters_and_picks_lowest_mac()
    {
        var hw = new FakeHardwareInfo
        {
            Adapters =
            [
                new WindowsNetworkAdapter("FF:FF:FF:FF:FF:FF", PhysicalAdapter: true, AdapterTypeId: 0, NetConnectionId: "Ethernet"),
                new WindowsNetworkAdapter("00:11:22:33:44:55", PhysicalAdapter: true, AdapterTypeId: 0, NetConnectionId: "Ethernet 2"),
                new WindowsNetworkAdapter("00:00:00:00:00:01", PhysicalAdapter: false, AdapterTypeId: 0, NetConnectionId: "vEthernet (Default Switch)"),
                new WindowsNetworkAdapter("00:00:00:00:00:02", PhysicalAdapter: true, AdapterTypeId: 3, NetConnectionId: "Loopback"),
            ],
        };
        var result = new WindowsFootprintCollector(hw).Collect();
        result.ShouldBeSuccess().Get(FootprintComponentKind.Nic).ShouldBe(
            FootprintComponent.NormalizeAndHash(FootprintComponentKind.Nic, "00:11:22:33:44:55"));
    }

    [Fact]
    public void LIC_U_158_The_type_of_a_network_adapter_is_read_as_WMI_gives_it()
    {
        // An unsigned 16-bit number, or nothing.
        WindowsNetworkAdapter.TypeId((ushort)9).ShouldBe(9);
        WindowsNetworkAdapter.TypeId((ushort)0).ShouldBe(0);
        WindowsNetworkAdapter.TypeId(null).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_012_No_usable_component_values_yields_all_absent_footprint()
    {
        var result = new WindowsFootprintCollector(new FakeHardwareInfo()).Collect();
        var footprint = result.ShouldBeSuccess();
        foreach (var kind in FootprintComponent.All)
        {
            footprint.Get(kind).ShouldBeNull();
        }
    }
}
