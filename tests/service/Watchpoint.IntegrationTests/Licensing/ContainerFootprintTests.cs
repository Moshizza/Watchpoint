using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Testing.Containers;
using Watchpoint.Wphostid;
using Xunit;

namespace Watchpoint.IntegrationTests.Licensing;

/// <summary>
/// The footprint in a real container (spec LIC §5.3). The collector runs here, on the files as a process in the container sees them: so the
/// test needs no image with the product in it.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class ContainerFootprintTests : IDisposable
{
    private static readonly string[] _read =
    [
        ".dockerenv", "proc/1/cgroup", "proc/cpuinfo", "proc/mounts", "etc/machine-id", "run/watchpoint/hostid",
        "sys/class/dmi/id/sys_vendor", "sys/class/dmi/id/product_name", "sys/class/dmi/id/product_uuid",
    ];

    private readonly string _folder = Directory.CreateTempSubdirectory("wp-lic-container-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task LIC_I_002_In_a_container_the_footprint_is_that_of_the_host_by_its_mounted_host_id()
    {
        // What wphostid writes on a host with these values; the hosts of the tests do not show theirs to everybody.
        var host = Path.Combine(_folder, "host");
        Write(host, "sys/class/dmi/id/product_uuid", "4c4c4544-0042-3510-8054-b7c04f4e4e32");
        Write(host, "etc/machine-id", "0123456789abcdef0123456789abcdef");
        Write(host, "sys/class/net/eth0/address", "00:11:22:33:44:55");
        Directory.CreateDirectory(Path.Combine(host, "sys/class/net/eth0/device"));
        var file = Path.Combine(_folder, "hostid");
        WphostidCli.Run(["--root", host, "--out", file], TextWriter.Null, TextWriter.Null).ShouldBe(WphostidCli.Ok);
        var written = ContainerHostId.TryRead(file).ShouldNotBeNull();

        var one = (await CollectAsync("one", file)).Value;
        var two = (await CollectAsync("two", file)).Value;

        one.Get(FootprintComponentKind.Board).ShouldBe(written.Board.ShouldNotBeNull());
        one.Get(FootprintComponentKind.Os).ShouldBe(written.Os.ShouldNotBeNull());
        one.Get(FootprintComponentKind.Nic).ShouldBe(written.Nic.ShouldNotBeNull());
        one.Get(FootprintComponentKind.Disk).ShouldBe(FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, written.HostId));
        one.Get(FootprintComponentKind.Cpu).ShouldNotBeNull();
        FootprintMatcher.Match(one.Footprint, two.Footprint).MatchedCount.ShouldBe(5, "a new container on the same host is the same machine");

        (await CollectAsync("none", null)).Error.Code.Value.ShouldBe(LicensingErrors.ContainerWithoutHostId);
    }

    private async Task<Kernel.Results.Result<FootprintReading>> CollectAsync(string name, string? hostId)
    {
        DockerAvailability.Ensure(new ContainerFixtureOptions());
        var builder = new ContainerBuilder(ContainerImages.TimescaleDb).WithEntrypoint("sleep", "600");
        if (hostId is not null)
        {
            builder = builder.WithBindMount(hostId, ContainerHostId.DefaultPath, AccessMode.ReadOnly);
        }

        await using var container = builder.Build();
        await container.StartAsync(Ct);
        var root = Path.Combine(_folder, name);
        foreach (var path in _read)
        {
            var content = await container.ExecAsync(["cat", "/" + path], Ct);
            if (content.ExitCode == 0)
            {
                Write(root, path, content.Stdout);
            }
        }

        File.Exists(Path.Combine(root, "proc/cpuinfo")).ShouldBeTrue();
        return new LinuxFootprintCollector(root).Collect();
    }

    private static void Write(string root, string path, string content)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }
}
