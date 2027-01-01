using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

public class ContainerHostIdTests
{
    [Fact]
    public void LIC_U_019_Reads_host_id_file_and_builds_container_components()
    {
        using var root = new TempRoot();
        var path = root.Write(
            """{"hostId":"0123456789abcdef0123456789abcdef","board":"boardhash","os":"oshash","nic":"nichash"}""",
            "run", "watchpoint", "hostid");

        var file = ContainerHostId.TryRead(path);
        file.ShouldNotBeNull();
        file.HostId.ShouldBe("0123456789abcdef0123456789abcdef");

        var components = ContainerHostId.BuildComponents(file, cpuHash: "cpuhash");
        components[FootprintComponentKind.Board].ShouldBe("boardhash");
        components[FootprintComponentKind.Os].ShouldBe("oshash");
        components[FootprintComponentKind.Nic].ShouldBe("nichash");
        components[FootprintComponentKind.Cpu].ShouldBe("cpuhash");
        components[FootprintComponentKind.Disk].ShouldBe(FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, file.HostId));
    }

    [Fact]
    public void LIC_U_019_Missing_file_returns_null()
    {
        using var root = new TempRoot();
        ContainerHostId.TryRead(System.IO.Path.Combine(root.Path, "run", "watchpoint", "hostid")).ShouldBeNull();
    }

    [Fact]
    public void LIC_U_019_Container_without_mounted_host_id_fails_collection()
    {
        using var root = new TempRoot();
        root.Write("", ".dockerenv");

        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicensingErrors.ContainerWithoutHostId);
    }

    [Fact]
    public void LIC_U_160_Podman_is_recognised_by_its_file()
    {
        using var root = new TempRoot();
        root.Write("", "run", ".containerenv");

        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(LicensingErrors.ContainerWithoutHostId);
    }

    [Fact]
    public void LIC_U_019_Container_with_mounted_host_id_succeeds()
    {
        using var root = new TempRoot();
        root.Write("", ".dockerenv");
        root.Write(
            """{"hostId":"0123456789abcdef0123456789abcdef","board":"boardhash","os":"oshash","nic":"nichash"}""",
            "run", "watchpoint", "hostid");

        var result = new LinuxFootprintCollector(root.Path).Collect();
        result.IsSuccess.ShouldBeTrue();
        result.Value.Get(FootprintComponentKind.Board).ShouldBe("boardhash");
    }
}
