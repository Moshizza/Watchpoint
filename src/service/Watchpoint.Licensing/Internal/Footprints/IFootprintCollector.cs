using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>Collects the local node's hardware footprint (spec LIC §5). One implementation per OS.</summary>
internal interface IFootprintCollector
{
    /// <summary>
    /// Collects the current footprint: the five component hashes, absent components omitted. Fails with
    /// <see cref="Watchpoint.Licensing.Contracts.LicensingErrors.ContainerWithoutHostId"/> when running in a
    /// container with no mounted host-id file (spec LIC §5.3).
    /// </summary>
    /// <returns>The footprint, or an error.</returns>
    Result<Footprint> Collect();

    /// <summary>Whether the node is a virtual machine or a container: the chip of one is not used (spec LIC §5.4).</summary>
    /// <returns>What it runs in.</returns>
    VirtualisationKind Virtualisation();
}
