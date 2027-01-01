using Shouldly;
using Watchpoint.Licensing.Internal.Footprints;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

public class VirtualisationDetectorTests
{
    [Fact]
    public void LIC_U_018_Bare_metal_with_no_signatures_is_none()
    {
        VirtualisationDetector.Detect(new SmbiosInfo("Dell Inc.", "PowerEdge R740"), null, false).ShouldBe(VirtualisationKind.None);
    }

    [Fact]
    public void LIC_U_018_Hyperv_detected_from_smbios()
    {
        VirtualisationDetector.Detect(new SmbiosInfo("Microsoft Corporation", "Virtual Machine"), null, false).ShouldBe(VirtualisationKind.HyperV);
    }

    [Fact]
    public void LIC_U_018_Vmware_detected_from_smbios()
    {
        VirtualisationDetector.Detect(new SmbiosInfo("VMware, Inc.", "VMware Virtual Platform"), null, false).ShouldBe(VirtualisationKind.VMware);
    }

    [Fact]
    public void LIC_U_018_Kvm_detected_from_smbios()
    {
        VirtualisationDetector.Detect(new SmbiosInfo("QEMU", "Standard PC (Q35 + ICH9, 2009)"), null, false).ShouldBe(VirtualisationKind.Kvm);
    }

    [Fact]
    public void LIC_U_018_Xen_detected_from_smbios()
    {
        VirtualisationDetector.Detect(new SmbiosInfo("Xen", "HVM domU"), null, false).ShouldBe(VirtualisationKind.Xen);
    }

    [Fact]
    public void LIC_U_018_Virtualbox_detected_from_smbios()
    {
        VirtualisationDetector.Detect(new SmbiosInfo("innotek GmbH", "VirtualBox"), null, false).ShouldBe(VirtualisationKind.VirtualBox);
    }

    [Fact]
    public void LIC_U_018_Container_detected_from_dockerenv_marker()
    {
        VirtualisationDetector.Detect(null, null, hasContainerFile: true).ShouldBe(VirtualisationKind.Container);
    }

    [Fact]
    public void LIC_U_018_Container_detected_from_cgroup_content()
    {
        VirtualisationDetector.Detect(null, "12:pids:/docker/abcdef1234567890", hasContainerFile: false).ShouldBe(VirtualisationKind.Container);
    }

    [Fact]
    public void LIC_U_018_Kubernetes_cgroup_detected_as_container()
    {
        VirtualisationDetector.Detect(null, "1:name=systemd:/kubepods/besteffort/pod123", hasContainerFile: false).ShouldBe(VirtualisationKind.Container);
    }

    [Fact]
    public void LIC_U_159_Podman_is_recognised_by_its_cgroup()
    {
        VirtualisationDetector.Detect(null, "0::/machine.slice/libpod-0123456789abcdef.scope", hasContainerFile: false).ShouldBe(VirtualisationKind.Container);
    }

    [Theory]
    [InlineData("QEMU", "Standard PC (Q35 + ICH9, 2009)")]
    [InlineData("Microsoft Corporation", "Virtual Machine")]
    [InlineData("VMware, Inc.", "VMware Virtual Platform")]
    public void LIC_U_157_A_container_on_a_virtual_machine_is_a_container(string manufacturer, string product)
    {
        // A container sees the SMBIOS of its host.
        VirtualisationDetector.Detect(new SmbiosInfo(manufacturer, product), null, hasContainerFile: true).ShouldBe(VirtualisationKind.Container);
        VirtualisationDetector.Detect(new SmbiosInfo(manufacturer, product), "0::/kubepods/besteffort/pod123", hasContainerFile: false).ShouldBe(VirtualisationKind.Container);
    }

    [Theory]
    [InlineData("Amazon EC2", "m7g.large")]
    [InlineData("Google", "Google Compute Engine")]
    [InlineData("OpenStack Foundation", "OpenStack Nova")]
    [InlineData("Parallels Software International Inc.", "Parallels Virtual Platform")]
    public void LIC_U_234_Other_virtual_machines_are_known_by_name(string manufacturer, string product) =>
        VirtualisationDetector.Detect(new SmbiosInfo(manufacturer, product), null, false).ShouldBe(VirtualisationKind.Other);
}
