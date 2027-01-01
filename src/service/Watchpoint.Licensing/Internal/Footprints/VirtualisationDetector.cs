namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>
/// The kind of platform the node runs on (spec LIC §5.1): context shown in the UI, never matched by
/// <see cref="Format.FootprintMatcher"/>.
/// </summary>
internal enum VirtualisationKind
{
    /// <summary>Bare metal.</summary>
    None,

    /// <summary>Microsoft Hyper-V.</summary>
    HyperV,

    /// <summary>VMware.</summary>
    VMware,

    /// <summary>KVM / QEMU.</summary>
    Kvm,

    /// <summary>Xen.</summary>
    Xen,

    /// <summary>Oracle VirtualBox.</summary>
    VirtualBox,

    /// <summary>A Linux container (spec LIC §5.3).</summary>
    Container,

    /// <summary>A virtual machine of another kind.</summary>
    Other,
}

/// <summary>SMBIOS manufacturer/product strings, read from the OS (spec LIC §5.1); faked in unit tests.</summary>
/// <param name="Manufacturer">The system manufacturer (e.g. <c>Microsoft Corporation</c>, <c>VMware, Inc.</c>).</param>
/// <param name="Product">The system product name (e.g. <c>Virtual Machine</c>, <c>KVM</c>).</param>
internal sealed record SmbiosInfo(string? Manufacturer, string? Product);

/// <summary>Detects the platform kind from SMBIOS strings and container markers (spec LIC §5.1).</summary>
internal static class VirtualisationDetector
{
    private static readonly string[] _others = ["Amazon EC2", "Google Compute Engine", "OpenStack", "Parallels", "BHYVE", "Bochs"];

    /// <summary>
    /// Detects whether the process is running in a Linux container (<paramref name="hasContainerFile"/> or a container marker in
    /// <paramref name="cgroupContent"/>) and otherwise the hypervisor, from SMBIOS manufacturer/product.
    /// </summary>
    /// <param name="smbios">The SMBIOS strings, or <see langword="null"/> when unavailable.</param>
    /// <param name="cgroupContent">The content of <c>/proc/1/cgroup</c>, or <see langword="null"/> (not Linux / unreadable).</param>
    /// <param name="hasContainerFile">Whether <c>/.dockerenv</c> (Docker) or <c>/run/.containerenv</c> (Podman) exists.</param>
    /// <returns>The detected kind.</returns>
    public static VirtualisationKind Detect(SmbiosInfo? smbios, string? cgroupContent, bool hasContainerFile)
    {
        // First: a container sees the SMBIOS of its host, which may be a virtual machine.
        if (hasContainerFile || (cgroupContent is not null && (cgroupContent.Contains("docker", StringComparison.OrdinalIgnoreCase)
                                                            || cgroupContent.Contains("libpod", StringComparison.OrdinalIgnoreCase)
                                                            || cgroupContent.Contains("kubepods", StringComparison.OrdinalIgnoreCase)
                                                            || cgroupContent.Contains("containerd", StringComparison.OrdinalIgnoreCase))))
        {
            return VirtualisationKind.Container;
        }

        if (smbios is not null)
        {
            var manufacturer = smbios.Manufacturer ?? string.Empty;
            var product = smbios.Product ?? string.Empty;
            if (Contains(manufacturer, "Microsoft Corporation") && Contains(product, "Virtual Machine"))
            {
                return VirtualisationKind.HyperV;
            }

            if (Contains(manufacturer, "VMware"))
            {
                return VirtualisationKind.VMware;
            }

            if (Contains(manufacturer, "QEMU") || Contains(product, "KVM") || Contains(product, "Standard PC (Q35") || Contains(product, "Standard PC (i440FX"))
            {
                return VirtualisationKind.Kvm;
            }

            if (Contains(manufacturer, "Xen"))
            {
                return VirtualisationKind.Xen;
            }

            if (Contains(manufacturer, "innotek") || Contains(product, "VirtualBox"))
            {
                return VirtualisationKind.VirtualBox;
            }

            if (_others.Any(name => Contains(manufacturer, name) || Contains(product, name)))
            {
                return VirtualisationKind.Other;
            }
        }

        return VirtualisationKind.None;
    }

    private static bool Contains(string haystack, string needle) => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
