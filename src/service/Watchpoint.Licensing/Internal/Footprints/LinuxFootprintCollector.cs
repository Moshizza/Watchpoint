using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>
/// Collects the hardware footprint on Linux (spec LIC §5.1): <c>/sys/class/dmi/id/product_uuid</c> (or what root wrote of it into
/// <c>/etc/watchpoint/hostinfo.json</c>, or the serial of the device tree), <c>/proc/cpuinfo</c>, <c>/etc/machine-id</c>, the
/// serials of the disks that hold the system, also below LVM and software RAID, and the primary NIC's MAC. In a container, defers to
/// <see cref="ContainerHostId"/>.
/// </summary>
/// <param name="root">The filesystem root (<c>/</c> in production; a fixture directory in tests).</param>
/// <param name="rootBlockDeviceOverride">
/// The block device holding <c>/</c> (e.g. <c>sda</c>), bypassing <c>/proc/mounts</c> resolution; used by tests.
/// </param>
/// <param name="owner">Who must have made <c>hostinfo.json</c>: root, and another one in tests.</param>
internal sealed class LinuxFootprintCollector(string root = "/", string? rootBlockDeviceOverride = null, uint owner = 0) : IFootprintCollector
{
    private static readonly string[] _armNumbers = ["CPU implementer", "CPU architecture", "CPU variant", "CPU part", "CPU revision"];

    private readonly PartReader _parts = new();

    /// <inheritdoc />
    public Result<FootprintReading> Collect()
    {
        if (Virtualisation() == VirtualisationKind.Container)
        {
            var hostIdPath = Combine("run", "watchpoint", "hostid");
            if (ContainerHostId.TryRead(hostIdPath) is not { } hostId)
            {
                return Error.Create(ErrorKind.Unprocessable, LicensingErrors.ContainerWithoutHostId, ("path", hostIdPath));
            }

            var cpu = _parts.Read(new Dictionary<FootprintComponentKind, Func<IEnumerable<string?>>> { [FootprintComponentKind.Cpu] = () => [ReadCpu()] });
            return FootprintReading.Of(Footprint.Create(ContainerHostId.BuildComponents(hostId, cpu.Get(FootprintComponentKind.Cpu))));
        }

        return _parts.Read(new Dictionary<FootprintComponentKind, Func<IEnumerable<string?>>>
        {
            [FootprintComponentKind.Board] = () => [ReadBoard()],
            [FootprintComponentKind.Cpu] = () => [ReadCpu()],
            [FootprintComponentKind.Os] = () => [ReadText(Combine("etc", "machine-id"))],
            [FootprintComponentKind.Disk] = ReadDiskSerials,
            [FootprintComponentKind.Nic] = () => [ReadPrimaryNicMac()],
        });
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
        return TryReadAllText(Combine("proc", "cpuinfo"))?.Split('\n').FirstOrDefault(l => l.StartsWith("flags", StringComparison.Ordinal)) is { } flags
            && flags.Split(' ').Contains("hypervisor");
    }

    // The first is for root only; the last is there on a machine without DMI.
    private string? ReadBoard() => PartReader.First(
        () => ReadText(Combine("sys", "class", "dmi", "id", "product_uuid")),
        ReadHostInfo,
        () => ReadText(Combine("sys", "firmware", "devicetree", "base", "serial-number")));

    private string? ReadHostInfo()
    {
        if (RootFile.TryRead(Combine("etc", "watchpoint", "hostinfo.json"), owner) is not { } text)
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            return document.RootElement is { ValueKind: System.Text.Json.JsonValueKind.Object } info && info.TryGetProperty("board", out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private string? ReadCpu()
    {
        if (ReadText(Combine("proc", "cpuinfo")) is not { } text)
        {
            return null;
        }

        string? modelName = null;
        string? family = null;
        string? model = null;
        string? stepping = null;
        var arm = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            var key = parts[0].Trim();
            var value = parts[1].Trim();
            if (key.StartsWith("CPU ", StringComparison.Ordinal))
            {
                arm.TryAdd(key, value);
            }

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

        // A 64-bit ARM has no name, only numbers.
        return modelName is not null ? $"{modelName}|{family}/{model}/{stepping}"
            : arm.ContainsKey("CPU implementer") ? "arm|" + string.Join('/', _armNumbers.Select(n => arm.GetValueOrDefault(n)))
            : null;
    }

    private List<string?> ReadDiskSerials()
    {
        var (serials, failure) = (new List<string?>(), (Exception?)null);
        foreach (var disk in RootDisks())
        {
            try
            {
                serials.Add(ReadDiskSerial(disk));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex;
            }
        }

        return failure is null || serials.Any(s => s is not null) ? serials : throw failure;
    }

    private string? ReadDiskSerial(string device) => PartReader.First(
        () => ReadText(Combine("sys", "block", device, "device", "serial")),
        () => ReadUdevSerial(device),
        () => ReadText(Combine("sys", "block", device, "serial")));

    private string? ReadUdevSerial(string device)
    {
        var udevDir = Combine("run", "udev", "data");
        if (!Directory.Exists(udevDir))
        {
            throw new DirectoryNotFoundException("udev has no data.");
        }

        // udev data files are named "b<major>:<minor>"; scan for the one whose DEVNAME matches the device.
        foreach (var file in Directory.EnumerateFiles(udevDir, "b*"))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

    /// <summary>The disks that hold <c>/</c>: those below it when it is on LVM, on a software RAID or encrypted.</summary>
    private SortedSet<string> RootDisks()
    {
        var disks = new SortedSet<string>(StringComparer.Ordinal);
        var (seen, open) = (new HashSet<string>(StringComparer.Ordinal), new Stack<string>());
        if ((rootBlockDeviceOverride ?? RootDevice()) is { } device)
        {
            open.Push(device);
        }

        while (open.TryPop(out var name))
        {
            var disk = DiskOf(name);
            var below = Combine("sys", "block", disk, "slaves");
            string[] parts = Directory.Exists(below) ? [.. Directory.EnumerateFileSystemEntries(below).Select(p => Path.GetFileName(p))] : [];
            if (!seen.Add(disk))
            {
                continue;
            }

            if (parts.Length == 0)
            {
                disks.Add(disk);
            }

            foreach (var part in parts)
            {
                open.Push(part);
            }
        }

        return disks;
    }

    // The device of "/" as the kernel names it: "sda2", "nvme0n1p2", "dm-0", "md127".
    private string? RootDevice()
    {
        var name = ReadText(Combine("proc", "mounts"))?.Split('\n').Select(l => l.Split(' '))
            .LastOrDefault(parts => parts.Length >= 2 && parts[1] == "/" && parts[0].StartsWith("/dev/", StringComparison.Ordinal))?[0]["/dev/".Length..];
        if (name is null || (name != "root" && !name.Contains('/', StringComparison.Ordinal)))
        {
            return name;
        }

        // Another name of it, as /dev/mapper/vg-root has: by its number.
        var number = ReadText(Combine("proc", "self", "mountinfo"))?.Split('\n').Select(l => l.Split(' ')).LastOrDefault(parts => parts.Length > 4 && parts[4] == "/")?[2];
        var blocks = Combine("sys", "block");
        foreach (var block in Directory.Exists(blocks) ? Directory.EnumerateDirectories(blocks) : [])
        {
            if ((name.StartsWith("mapper/", StringComparison.Ordinal) && TryReadAllText(Path.Combine(block, "dm", "name")) == name["mapper/".Length..])
                || (number is not null && TryReadAllText(Path.Combine(block, "dev")) == number))
            {
                return Path.GetFileName(block);
            }

            if (number is not null && Directory.EnumerateDirectories(block).FirstOrDefault(p => TryReadAllText(Path.Combine(p, "dev")) == number) is { } partition)
            {
                return Path.GetFileName(partition);
            }
        }

        return null;
    }

    private string DiskOf(string name)
    {
        var blocks = Combine("sys", "block");
        if (Directory.Exists(Path.Combine(blocks, name)))
        {
            return name;
        }

        if (Directory.Exists(blocks) && Directory.EnumerateDirectories(blocks).FirstOrDefault(d => Directory.Exists(Path.Combine(d, name))) is { } disk)
        {
            return Path.GetFileName(disk);
        }

        // Without the folders of the kernel: "sda2" -> "sda", "nvme0n1p2" -> "nvme0n1", "mmcblk0p2" -> "mmcblk0".
        var bare = name.TrimEnd([.. "0123456789"]);
        return bare.Length == name.Length ? name : bare.Length > 1 && bare[^1] == 'p' && char.IsDigit(bare[^2]) ? bare[..^1]
            : name.StartsWith("nvme", StringComparison.Ordinal) || name.StartsWith("mmcblk", StringComparison.Ordinal) ? name : bare;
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
        Exception? failure = null;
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

            string? mac = null;
            try
            {
                mac = ReadText(Path.Combine(ifaceDir, "address"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex;
            }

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

        return bestMac is null && failure is not null ? throw failure : bestMac;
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
        try
        {
            return ReadText(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    // Nothing when it is not there or empty; throws when it is there and cannot be read.
    private static string? ReadText(string path) =>
        File.Exists(path) && File.ReadAllText(path).Trim().Trim('\0') is { Length: > 0 } text ? text : null;
}
