using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>
/// Collects the hardware footprint on Linux (spec LIC §5.1): <c>/sys/class/dmi/id/product_uuid</c> (falling back to
/// the installer-captured <c>hostinfo.json</c> when unreadable), <c>/proc/cpuinfo</c>, <c>/etc/machine-id</c>, the
/// system disk's serial, and the primary NIC's MAC. In a container, defers to <see cref="ContainerHostId"/>.
/// </summary>
/// <param name="root">The filesystem root (<c>/</c> in production; a fixture directory in tests).</param>
/// <param name="rootBlockDeviceOverride">
/// The block device holding <c>/</c> (e.g. <c>sda</c>), bypassing <c>/proc/mounts</c> resolution; used by tests.
/// </param>
internal sealed class LinuxFootprintCollector(string root = "/", string? rootBlockDeviceOverride = null) : IFootprintCollector
{
    /// <inheritdoc />
    public Result<Footprint> Collect()
    {
        var virtualisation = Virtualisation();

        var cpuHash = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Cpu, ReadCpu());

        if (virtualisation == VirtualisationKind.Container)
        {
            var hostIdPath = Combine("run", "watchpoint", "hostid");
            var hostId = ContainerHostId.TryRead(hostIdPath);
            if (hostId is null)
            {
                return Error.Create(ErrorKind.Unprocessable, LicensingErrors.ContainerWithoutHostId, ("path", hostIdPath));
            }

            return Footprint.Create(ContainerHostId.BuildComponents(hostId, cpuHash));
        }

        var components = new Dictionary<FootprintComponentKind, string?>
        {
            [FootprintComponentKind.Board] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, ReadBoard()),
            [FootprintComponentKind.Cpu] = cpuHash,
            [FootprintComponentKind.Os] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Os, TryReadAllText(Combine("etc", "machine-id"))),
            [FootprintComponentKind.Disk] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, ReadDiskSerial()),
            [FootprintComponentKind.Nic] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Nic, ReadPrimaryNicMac()),
        };
        return Footprint.Create(components);
    }

    /// <inheritdoc />
    public VirtualisationKind Virtualisation()
    {
        var hasContainerFile = File.Exists(Combine(".dockerenv")) || File.Exists(Combine("run", ".containerenv"));
        var found = VirtualisationDetector.Detect(ReadSmbios(), TryReadAllText(Combine("proc", "1", "cgroup")), hasContainerFile);

        // A processor of a virtual machine says so, whoever made the machine.
        return found == VirtualisationKind.None && HasHypervisor() ? VirtualisationKind.Other : found;
    }

    private bool HasHypervisor()
    {
        var path = Combine("proc", "cpuinfo");
        return File.Exists(path) && File.ReadLines(path).FirstOrDefault(l => l.StartsWith("flags", StringComparison.Ordinal)) is { } flags
            && flags.Split(' ').Contains("hypervisor");
    }

    private string? ReadBoard()
    {
        var productUuid = TryReadAllText(Combine("sys", "class", "dmi", "id", "product_uuid"));
        if (productUuid is not null)
        {
            return productUuid;
        }

        // Not readable without root: the installer captures it once into hostinfo.json (mode 0644).
        var hostInfoPath = Combine("var", "lib", "watchpoint", "hostinfo.json");
        if (!File.Exists(hostInfoPath))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(hostInfoPath));
            return document.RootElement.TryGetProperty("board", out var value) ? value.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private string? ReadCpu()
    {
        var path = Combine("proc", "cpuinfo");
        if (!File.Exists(path))
        {
            return null;
        }

        string? modelName = null;
        string? family = null;
        string? model = null;
        string? stepping = null;
        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            var key = parts[0].Trim();
            var value = parts[1].Trim();
            switch (key)
            {
                case "model name" when modelName is null:
                    modelName = value;
                    break;
                case "cpu family" when family is null:
                    family = value;
                    break;
                case "model" when model is null:
                    model = value;
                    break;
                case "stepping" when stepping is null:
                    stepping = value;
                    break;
            }

            if (modelName is not null && family is not null && model is not null && stepping is not null)
            {
                break;
            }
        }

        return modelName is null ? null : $"{modelName}|{family}/{model}/{stepping}";
    }

    private string? ReadDiskSerial()
    {
        var device = rootBlockDeviceOverride ?? FindRootBlockDevice();
        if (device is null)
        {
            return null;
        }

        var sysSerial = TryReadAllText(Combine("sys", "block", device, "device", "serial"));
        if (sysSerial is not null)
        {
            return sysSerial;
        }

        var udevDir = Combine("run", "udev", "data");
        if (!Directory.Exists(udevDir))
        {
            return null;
        }

        // udev data files are named "b<major>:<minor>"; scan for the one whose DEVNAME matches the device.
        foreach (var file in Directory.EnumerateFiles(udevDir, "b*"))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }

            if (!lines.Any(l => l.Equals($"N:{device}", StringComparison.Ordinal) || l.EndsWith("/" + device, StringComparison.Ordinal)))
            {
                continue;
            }

            var serialLine = lines.FirstOrDefault(l => l.StartsWith("E:ID_SERIAL=", StringComparison.Ordinal));
            if (serialLine is not null)
            {
                return serialLine["E:ID_SERIAL=".Length..];
            }
        }

        return null;
    }

    private string? FindRootBlockDevice()
    {
        var mounts = Combine("proc", "mounts");
        if (!File.Exists(mounts))
        {
            return null;
        }

        var rootEntry = File.ReadLines(mounts)
            .Select(l => l.Split(' '))
            .LastOrDefault(parts => parts.Length >= 2 && parts[1] == "/" && parts[0].StartsWith("/dev/", StringComparison.Ordinal));
        if (rootEntry is null)
        {
            return null;
        }

        var name = rootEntry[0]["/dev/".Length..];
        // Strip a partition suffix: "sda2" -> "sda", "nvme0n1p2" -> "nvme0n1".
        var partitionIndex = name.IndexOf('p', StringComparison.Ordinal);
        if (name.StartsWith("nvme", StringComparison.Ordinal) && partitionIndex > 0 && char.IsDigit(name[partitionIndex - 1]))
        {
            return name[..partitionIndex];
        }

        var trimEnd = name.Length;
        while (trimEnd > 0 && char.IsDigit(name[trimEnd - 1]))
        {
            trimEnd--;
        }

        return name[..trimEnd];
    }

    private string? ReadPrimaryNicMac()
    {
        var netDir = Combine("sys", "class", "net");
        if (!Directory.Exists(netDir))
        {
            return null;
        }

        var excludedPrefixes = new[] { "lo", "docker", "veth", "br-", "virbr", "tun", "tap", "wg", "vmnet", "ppp" };
        ulong? best = null;
        string? bestMac = null;
        foreach (var ifaceDir in Directory.EnumerateDirectories(netDir))
        {
            var name = Path.GetFileName(ifaceDir);
            if (excludedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!Directory.Exists(Path.Combine(ifaceDir, "device")))
            {
                // No physical device behind this interface: virtual (bridge, Hyper-V/Docker synthetic NIC, VPN).
                continue;
            }

            var mac = TryReadAllText(Path.Combine(ifaceDir, "address"));
            if (mac is null || !ulong.TryParse(mac.Replace(":", string.Empty), System.Globalization.NumberStyles.HexNumber, null, out var numeric))
            {
                continue;
            }

            if (best is null || numeric < best)
            {
                best = numeric;
                bestMac = mac;
            }
        }

        return bestMac;
    }

    private SmbiosInfo? ReadSmbios()
    {
        var manufacturer = TryReadAllText(Combine("sys", "class", "dmi", "id", "sys_vendor"));
        var product = TryReadAllText(Combine("sys", "class", "dmi", "id", "product_name"));
        return manufacturer is null && product is null ? null : new SmbiosInfo(manufacturer, product);
    }

    private string Combine(params string[] parts) => Path.Combine([root, .. parts]);

    private static string? TryReadAllText(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
