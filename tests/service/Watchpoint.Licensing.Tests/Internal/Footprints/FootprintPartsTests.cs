using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Xunit;
using static Watchpoint.Licensing.Format.FootprintComponentKind;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

/// <summary>Every node has as many parts as its machine can give (#1030; spec LIC §5.1, §5.2).</summary>
[Trait("layer", "U")]
[Trait("spec", "LIC")]
public sealed class FootprintPartsTests : IDisposable
{
    private readonly TempRoot _root = new();

    public static TheoryData<FootprintComponentKind, FootprintComponentKind?> Exchanges
    {
        get
        {
            var data = new TheoryData<FootprintComponentKind, FootprintComponentKind?>();
            foreach (var exchanged in FootprintComponent.All)
            {
                data.Add(exchanged, null);
                foreach (var absent in FootprintComponent.All.Where(k => k != exchanged))
                {
                    data.Add(exchanged, absent);
                }
            }

            return data;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _root.Dispose();

    private static string? Hash(FootprintComponentKind kind, string value) => FootprintComponent.NormalizeAndHash(kind, value);

    private FootprintReading Collect() => new LinuxFootprintCollector(_root.Path).Collect().ShouldBeSuccess();

    private void Disk(string name, string serial, string number = "8:0", params string[] partitions)
    {
        _root.Write(number + "\n", "sys", "block", name, "dev");
        _root.MakeDir("sys", "block", name, "slaves");
        _root.Write(serial + "\n", "sys", "block", name, "device", "serial");
        foreach (var partition in partitions)
        {
            _root.Write("0:0\n", "sys", "block", name, partition, "dev");
        }
    }

    private void Above(string name, params string[] below)
    {
        _root.MakeDir("sys", "block", name, "slaves");
        foreach (var part in below)
        {
            _root.MakeDir("sys", "block", name, "slaves", part);
        }
    }

    // A server with its system on LVM, on a mirror of two disks.
    private void Mirror(string first, string second)
    {
        _root.Write("/dev/mapper/vg-root / ext4 rw,relatime 0 0\n", "proc", "mounts");
        _root.Write("vg-root\n", "sys", "block", "dm-1", "dm", "name");
        Above("dm-1", "md127");
        Above("md127", "sda2", "sdb2");
        Disk("sda", first, "8:0", "sda1", "sda2");
        Disk("sdb", second, "8:16", "sdb1", "sdb2");
        Disk("sdc", "NOT-OF-THE-SYSTEM", "8:32", "sdc1");
    }

    [Fact]
    public void LIC_U_273_The_disks_below_lvm_and_a_software_raid_are_the_part()
    {
        Mirror("SERIAL-A", "SERIAL-B");

        var reading = Collect();

        reading.Disks.ShouldBe([Hash(FootprintComponentKind.Disk, "SERIAL-A")!, Hash(FootprintComponentKind.Disk, "SERIAL-B")!], ignoreOrder: true);
        reading.Get(FootprintComponentKind.Disk).ShouldBe(reading.Disks.Order(StringComparer.Ordinal).First());
        reading.Absent.ShouldNotContainKey(FootprintComponentKind.Disk);
    }

    [Theory]
    [InlineData("/dev/mmcblk0p2", "mmcblk0", "mmcblk0p2")]
    [InlineData("/dev/nvme0n1p3", "nvme0n1", "nvme0n1p3")]
    [InlineData("/dev/vda1", "vda", "vda1")]
    [InlineData("/dev/root", "mmcblk0", "mmcblk0p2")]
    [InlineData("/dev/disk/by-uuid/1234", "sda", "sda2")]
    [InlineData("/dev/md/root", "md127", "")]
    public void LIC_U_274_The_disk_is_found_whatever_its_partition_is_called(string mounted, string disk, string partition)
    {
        _root.Write(mounted + " / ext4 rw,relatime 0 0\n", "proc", "mounts");
        _root.Write("21 1 259:2 / / rw,relatime shared:1 - ext4 /dev/root rw\n", "proc", "self", "mountinfo");
        Disk(disk, "SERIAL-9", "259:0", partition);
        _root.Write("259:2\n", "sys", "block", disk, partition, "dev");

        Collect().Get(FootprintComponentKind.Disk).ShouldBe(Hash(FootprintComponentKind.Disk, "SERIAL-9"));
    }

    [Fact]
    public void LIC_U_275_A_machine_without_dmi_has_the_serial_of_its_device_tree_and_the_numbers_of_its_processor()
    {
        _root.Write("10000000abcdef01\0", "sys", "firmware", "devicetree", "base", "serial-number");
        _root.Write("processor\t: 0\nCPU implementer\t: 0x41\nCPU architecture: 8\nCPU variant\t: 0x0\nCPU part\t: 0xd08\nCPU revision\t: 3\n", "proc", "cpuinfo");

        var reading = Collect();

        reading.Get(Board).ShouldBe(Hash(Board, "10000000abcdef01"));
        reading.Get(Cpu).ShouldBe(Hash(Cpu, "arm|0x41/8/0x0/0xd08/3"));
    }

    [Theory]
    [InlineData("as root made it", true)]
    [InlineData("another owner", false)]
    [InlineData("others may write the file", false)]
    [InlineData("others may write the folder", false)]
    [InlineData("a link", false)]
    [InlineData("no json", false)]
    public void LIC_U_276_The_file_with_the_number_of_the_mainboard_counts_only_when_root_made_it(string state, bool counts)
    {
        var file = _root.Write(state == "no json" ? "board" : """{"board":"BOARD-7"}""", "etc", "watchpoint", "hostinfo.json");
        const UnixFileMode common = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
#pragma warning disable CA1416 // Linux: CI runs only ThisMachineTests on Windows.
        File.SetUnixFileMode(file, state == "others may write the file" ? common | UnixFileMode.GroupWrite : common);
        const UnixFileMode folder = common | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(Path.GetDirectoryName(file)!, state == "others may write the folder" ? folder | UnixFileMode.OtherWrite : folder);
#pragma warning restore CA1416
        if (state == "a link")
        {
            File.Move(file, file + ".real");
            File.CreateSymbolicLink(file, file + ".real");
        }

        var owner = RootFile.OwnerOf(_root.Path)!.Value + (state == "another owner" ? 1u : 0u);
        new LinuxFootprintCollector(_root.Path, owner: owner).Collect().ShouldBeSuccess().Get(Board).ShouldBe(counts ? Hash(Board, "BOARD-7") : null);
    }

    [Fact]
    public void LIC_U_277_A_part_that_cannot_be_read_is_absent_with_its_reason_and_stops_no_other()
    {
        // The memory of a process refuses to be read from its start: a file that is there and fails, also for root.
        _root.MakeDir("etc");
        File.CreateSymbolicLink(Path.Combine(_root.Path, "etc", "machine-id"), "/proc/self/mem");
        _root.Write("00000000-0000-0000-0000-000000000000\n", "sys", "class", "dmi", "id", "product_uuid");
        _root.Write("model name\t: A processor\n", "proc", "cpuinfo");

        var reading = Collect();

        reading.Get(Cpu).ShouldNotBeNull();
        reading.Absent[Os].ShouldBe(PartAbsence.Unreadable);
        reading.Absent[Board].ShouldBe(PartAbsence.Placeholder);
        reading.Absent[Nic].ShouldBe(PartAbsence.Missing);
    }

    [Fact]
    public void LIC_U_278_On_Windows_a_part_that_fails_keeps_what_the_process_read_before_and_one_that_can_be_read_counts_at_once()
    {
        var hardware = new Wmi();
        var collector = new WindowsFootprintCollector(hardware);
        var before = collector.Collect().ShouldBeSuccess();
        before.Absent.ShouldBeEmpty();

        hardware.Away = true;
        collector.Virtualisation().ShouldBe(VirtualisationKind.None);
        var away = collector.Collect().ShouldBeSuccess();
        FootprintMatcher.Match(before.Footprint, away.Footprint).MatchedCount.ShouldBe(5);
        away.Absent.ShouldBeEmpty();

        // After a start nothing is known, and the number of the mainboard is not taken for that of the machine.
        var started = new WindowsFootprintCollector(hardware).Collect().ShouldBeSuccess();
        started.Get(Os).ShouldNotBeNull();
        started.Absent.Keys.ShouldBe([Board, Cpu, FootprintComponentKind.Disk, Nic], ignoreOrder: true);
        started.Absent.Values.ShouldAllBe(reason => reason == PartAbsence.Unreadable);

        (hardware.Away, hardware.Serial) = (false, "ANOTHER-DISK");
        var changed = collector.Collect().ShouldBeSuccess();
        changed.Get(FootprintComponentKind.Disk).ShouldBe(Hash(FootprintComponentKind.Disk, "ANOTHER-DISK"));
        hardware.Serial = null;
        collector.Collect().ShouldBeSuccess().Absent[FootprintComponentKind.Disk].ShouldBe(PartAbsence.Missing, "a part that is gone is not remembered");
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task LIC_U_279_The_exchange_of_one_part_is_no_finding_with_five_parts_and_with_four(FootprintComponentKind exchanged, FootprintComponentKind? absent)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        Footprint Parts(FootprintComponentKind? other) => Footprint.Create(FootprintComponent.All.ToDictionary(k => k, k => k == absent ? null : k == other ? "other" : "part-" + k));
        (site.NamesKeys, node.Chip.Key) = (true, null);
        await node.MoveAsync(Parts(null));
        await node.RenewAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();

        await node.MoveAsync(Parts(exchanged));

        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_280_Of_several_disks_any_one_that_was_licensed_is_enough_and_one_more_changes_nothing()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;

        // Three parts, so that each of them counts.
        FootprintReading Three(params string[] disks) => new(Footprint.Create(new Dictionary<FootprintComponentKind, string?>
        {
            [Cpu] = "cpu", [Os] = "os", [FootprintComponentKind.Disk] = disks[0],
        }), disks, new Dictionary<FootprintComponentKind, PartAbsence>());
        (site.NamesKeys, node.Chip.Key) = (true, null);
        await node.MoveAsync(Three("b", "c").Footprint, Three("b", "c"));
        await node.RenewAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();

        // The other disk is exchanged for one that comes first, and a third is added.
        await node.MoveAsync(Three("a", "b").Footprint, Three("a", "b"));
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        await node.MoveAsync(Three("a", "b", "d").Footprint, Three("a", "b", "d"));
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        (await node.NamedDiskAsync()).ShouldBe("b", "the next request names the same one");

        await node.MoveAsync(Three("a", "d").Footprint, Three("a", "d"));
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceIssueKind.FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_281_Parts_that_could_not_be_read_are_not_called_other_hardware_and_the_finding_ends_when_they_can()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var whole = FakeFootprintCollector.MatchingFootprint;
        var two = whole with { Components = whole.Components.Where(c => c.Key is "cpu" or "os").ToDictionary() };
        FootprintReading Without(PartAbsence reason) => new(two, [], new[] { Board, FootprintComponentKind.Disk, Nic }.ToDictionary(k => k, _ => reason));

        await node.MoveAsync(two, Without(PartAbsence.Unreadable));
        var issue = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.Details["reason"]).ShouldBe((LicenceIssueKind.FootprintMismatch, "parts_unreadable"));
        issue.GraceUntil.ShouldNotBeNull();

        await node.MoveAsync(two, Without(PartAbsence.Missing));
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Details.ShouldNotContainKey("reason");

        await node.MoveAsync(whole);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_283_The_log_names_the_absent_parts_once_and_when_it_changes()
    {
        using var database = new TestLicensingDbContextFactory(TimeProvider.System);
        var (hardware, log) = (new FakeFootprintCollector(), new Lines());
        var footprints = new NodeFootprints(database, hardware, TimeProvider.System, new LicensingOptions { NodeId = "node-a" }, logger: log);
        var less = FakeFootprintCollector.MatchingFootprint.Components.Where(c => c.Key != "board").ToDictionary();
        foreach (var reading in new[] { null, new FootprintReading(new Footprint(1, less), [], new Dictionary<FootprintComponentKind, PartAbsence> { [Board] = PartAbsence.NotAllowed }), null })
        {
            hardware.Reading = reading;
            await footprints.RecordAsync(Ct);
            await footprints.RecordAsync(Ct);
        }

        log.Texts.Count.ShouldBe(2);
        log.Texts[0].ShouldContain("board (NotAllowed)");
        log.Texts[1].ShouldEndWith("none");
    }

    private sealed class Wmi : IWindowsHardwareInfo
    {
        public bool Away { get; set; }

        public string? Serial { get; set; } = "DISK-1";

        public string? ComputerSystemProductUuid() => Of("12345678-aaaa-bbbb-cccc-1234567890ab");

        public string? BaseBoardSerialNumber() => "BOARD-1";

        public string? ProcessorNameAndId() => Of("A processor|1");

        public string? MachineGuid() => "3f6a8c9e";

        public string? SystemDiskSerial() => Of(Serial);

        public IReadOnlyList<WindowsNetworkAdapter> NetworkAdapters() => [new(Of("00:11:22:33:44:55")!, true, 0, "Ethernet")];

        public SmbiosInfo? Smbios() => Of("x") is null ? null : new SmbiosInfo("A maker", "A server");

        private string? Of(string? value) => Away ? throw new InvalidOperationException("WMI is away.") : value;
    }

    private sealed class Lines : ILogger<NodeFootprints>
    {
        public List<string> Texts { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Texts.Add(formatter(state, exception));
    }
}
