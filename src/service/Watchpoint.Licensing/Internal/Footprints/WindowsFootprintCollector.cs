using System.Runtime.Versioning;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>One network adapter, as reported by WMI <c>Win32_NetworkAdapter</c> (spec LIC §5.1).</summary>
/// <param name="Mac">The MAC address (<c>MACAddress</c>), colon-separated hex.</param>
/// <param name="PhysicalAdapter">WMI <c>PhysicalAdapter</c>: <see langword="false"/> excludes virtual/VPN/Hyper-V/Docker adapters.</param>
/// <param name="AdapterTypeId">WMI <c>AdapterTypeId</c>: 0 = Ethernet 802.3, 9 = Wireless.</param>
/// <param name="NetConnectionId">The connection name (e.g. <c>Ethernet</c>, <c>Wi-Fi</c>, <c>VPN</c>), for the name-based exclusions.</param>
internal sealed record WindowsNetworkAdapter(string Mac, bool PhysicalAdapter, int? AdapterTypeId, string? NetConnectionId)
{
    /// <summary>The type id as WMI gives it: an unsigned 16-bit number.</summary>
    public static int? TypeId(object? value) => value is ushort id ? id : null;
}

/// <summary>Raw hardware information sources for <see cref="WindowsFootprintCollector"/>; faked in unit tests (spec LIC §5.1).</summary>
internal interface IWindowsHardwareInfo
{
    /// <summary><c>Win32_ComputerSystemProduct.UUID</c>.</summary>
    string? ComputerSystemProductUuid();

    /// <summary><c>Win32_BaseBoard.SerialNumber</c>, the fallback when the product UUID is absent.</summary>
    string? BaseBoardSerialNumber();

    /// <summary><c>Win32_Processor.Name</c> and <c>ProcessorId</c>, combined.</summary>
    string? ProcessorNameAndId();

    /// <summary><c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>.</summary>
    string? MachineGuid();

    /// <summary>The serial of the physical disk hosting the system volume (<c>Win32_DiskDrive</c> via partition association).</summary>
    string? SystemDiskSerial();

    /// <summary>Every network adapter with a MAC address.</summary>
    IReadOnlyList<WindowsNetworkAdapter> NetworkAdapters();

    /// <summary>SMBIOS manufacturer/product, for virtualisation detection.</summary>
    SmbiosInfo? Smbios();
}

/// <summary>
/// Collects the hardware footprint on Windows (spec LIC §5.1) through <see cref="IWindowsHardwareInfo"/>.
/// </summary>
/// <param name="hardware">The hardware information source (real: <see cref="WmiWindowsHardwareInfo"/>; fake in tests).</param>
internal sealed class WindowsFootprintCollector(IWindowsHardwareInfo hardware) : IFootprintCollector
{
    private static readonly string[] _excludedConnectionNamePrefixes = ["vEthernet", "VPN", "Tunnel", "Loopback", "Docker", "WSL"];

    /// <inheritdoc />
    public VirtualisationKind Virtualisation() => VirtualisationDetector.Detect(hardware.Smbios(), cgroupContent: null, hasContainerFile: false);

    /// <inheritdoc />
    public Result<Footprint> Collect()
    {
        var virtualisation = Virtualisation();

        var board = hardware.ComputerSystemProductUuid();
        if (!FootprintComponent.TryNormalize(board, out _))
        {
            board = hardware.BaseBoardSerialNumber();
        }

        var cpuHash = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Cpu, hardware.ProcessorNameAndId());

        if (virtualisation == VirtualisationKind.Container)
        {
            var hostId = ContainerHostId.TryRead(ContainerHostId.DefaultPath);
            if (hostId is null)
            {
                return Error.Create(ErrorKind.Unprocessable, LicensingErrors.ContainerWithoutHostId, ("path", ContainerHostId.DefaultPath));
            }

            return Footprint.Create(ContainerHostId.BuildComponents(hostId, cpuHash));
        }

        var components = new Dictionary<FootprintComponentKind, string?>
        {
            [FootprintComponentKind.Board] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, board),
            [FootprintComponentKind.Cpu] = cpuHash,
            [FootprintComponentKind.Os] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Os, hardware.MachineGuid()),
            [FootprintComponentKind.Disk] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, hardware.SystemDiskSerial()),
            [FootprintComponentKind.Nic] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Nic, PrimaryNicMac()),
        };
        return Footprint.Create(components);
    }

    private string? PrimaryNicMac()
    {
        ulong? best = null;
        string? bestMac = null;
        foreach (var adapter in hardware.NetworkAdapters())
        {
            if (!adapter.PhysicalAdapter || adapter.AdapterTypeId is not (0 or 9))
            {
                continue;
            }

            if (adapter.NetConnectionId is { } name && _excludedConnectionNamePrefixes.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!ulong.TryParse(adapter.Mac.Replace(":", string.Empty).Replace("-", string.Empty), System.Globalization.NumberStyles.HexNumber, null, out var numeric))
            {
                continue;
            }

            if (best is null || numeric < best)
            {
                best = numeric;
                bestMac = adapter.Mac;
            }
        }

        return bestMac;
    }
}

/// <summary>
/// Real <see cref="IWindowsHardwareInfo"/> using WMI (<c>System.Management</c>) and the registry; only usable on
/// Windows (spec LIC §5.1). Not exercised by unit tests (spec LIC-I-001 runs it on a CI Windows runner).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WmiWindowsHardwareInfo : IWindowsHardwareInfo
{
    /// <inheritdoc />
    public string? ComputerSystemProductUuid() => QuerySingle("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID");

    /// <inheritdoc />
    public string? BaseBoardSerialNumber() => QuerySingle("SELECT SerialNumber FROM Win32_BaseBoard", "SerialNumber");

    /// <inheritdoc />
    public string? ProcessorNameAndId()
    {
        using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, ProcessorId FROM Win32_Processor");
        foreach (System.Management.ManagementBaseObject item in searcher.Get())
        {
            var name = item["Name"] as string;
            var id = item["ProcessorId"] as string;
            if (name is not null)
            {
                return $"{name}|{id}";
            }
        }

        return null;
    }

    /// <inheritdoc />
    public string? MachineGuid()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string;
    }

    /// <inheritdoc />
    public string? SystemDiskSerial()
    {
        // Win32_LogicalDisk (C:) -> associated Win32_DiskPartition -> associated Win32_DiskDrive.SerialNumber.
        using var partitions = new System.Management.ManagementObjectSearcher(
            "ASSOCIATORS OF {Win32_LogicalDisk.DeviceID='C:'} WHERE AssocClass=Win32_LogicalDiskToPartition");
        foreach (System.Management.ManagementBaseObject partition in partitions.Get())
        {
            var partitionPath = partition["DeviceID"] as string;
            if (partitionPath is null)
            {
                continue;
            }

            using var drives = new System.Management.ManagementObjectSearcher(
                $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partitionPath}'}} WHERE AssocClass=Win32_DiskDriveToDiskPartition");
            foreach (System.Management.ManagementBaseObject drive in drives.Get())
            {
                if (drive["SerialNumber"] as string is { Length: > 0 } serial)
                {
                    return serial;
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public IReadOnlyList<WindowsNetworkAdapter> NetworkAdapters()
    {
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT MACAddress, PhysicalAdapter, AdapterTypeId, NetConnectionID FROM Win32_NetworkAdapter WHERE MACAddress IS NOT NULL");
        var result = new List<WindowsNetworkAdapter>();
        foreach (System.Management.ManagementBaseObject item in searcher.Get())
        {
            if (item["MACAddress"] is not string mac)
            {
                continue;
            }

            var physical = item["PhysicalAdapter"] as bool? ?? false;
            var adapterTypeId = WindowsNetworkAdapter.TypeId(item["AdapterTypeId"]);
            var connectionId = item["NetConnectionID"] as string;
            result.Add(new WindowsNetworkAdapter(mac, physical, adapterTypeId, connectionId));
        }

        return result;
    }

    /// <inheritdoc />
    public SmbiosInfo? Smbios()
    {
        var manufacturer = QuerySingle("SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer");
        var product = QuerySingle("SELECT Model FROM Win32_ComputerSystem", "Model");
        return manufacturer is null && product is null ? null : new SmbiosInfo(manufacturer, product);
    }

    private static string? QuerySingle(string query, string property)
    {
        using var searcher = new System.Management.ManagementObjectSearcher(query);
        foreach (System.Management.ManagementBaseObject item in searcher.Get())
        {
            if (item[property] is string value)
            {
                return value;
            }
        }

        return null;
    }
}
