using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Footprints;

/// <summary>The content of <c>/run/watchpoint/hostid</c>, written by <c>tools/wphostid</c> on the container host (spec LIC §5.3).</summary>
/// <param name="HostId">A random 128-bit id of the host, as 32 lower-case hex characters.</param>
/// <param name="Board">The host's <c>board</c> component hash.</param>
/// <param name="Os">The host's <c>os</c> component hash.</param>
/// <param name="Nic">The host's <c>nic</c> component hash.</param>
internal sealed record HostIdFile(
    [property: JsonPropertyName("hostId")] string HostId,
    [property: JsonPropertyName("board")] string? Board,
    [property: JsonPropertyName("os")] string? Os,
    [property: JsonPropertyName("nic")] string? Nic);

/// <summary>
/// Reads the host-id file mounted into a container at <c>/run/watchpoint/hostid</c> and builds the container's
/// footprint components from it (spec LIC §5.3): <c>board</c>/<c>os</c>/<c>nic</c> come from the host, <c>disk</c>
/// is the hash of the host id (component name <c>disk</c> reused), and <c>cpu</c> is collected from the
/// container's own view.
/// </summary>
internal static class ContainerHostId
{
    /// <summary>The default mount path inside a container.</summary>
    public const string DefaultPath = "/run/watchpoint/hostid";

    /// <summary>Reads and parses the host-id file.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>The parsed file, or <see langword="null"/> when it does not exist or cannot be parsed.</returns>
    public static HostIdFile? TryRead(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var file = JsonSerializer.Deserialize(File.ReadAllText(path), LicensingJsonContext.Default.HostIdFile);
            return file is { HostId.Length: > 0 } ? file : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Builds the container's footprint components from the host-id file and a container-local CPU hash.</summary>
    /// <param name="file">The host-id file.</param>
    /// <param name="cpuHash">The <c>cpu</c> component hash collected from the container's own <c>/proc/cpuinfo</c>, or <see langword="null"/>.</param>
    /// <returns>The component hashes.</returns>
    public static IReadOnlyDictionary<FootprintComponentKind, string?> BuildComponents(HostIdFile file, string? cpuHash)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new Dictionary<FootprintComponentKind, string?>
        {
            [FootprintComponentKind.Board] = file.Board,
            [FootprintComponentKind.Os] = file.Os,
            [FootprintComponentKind.Nic] = file.Nic,
            [FootprintComponentKind.Disk] = FootprintComponent.NormalizeAndHash(FootprintComponentKind.Disk, file.HostId),
            [FootprintComponentKind.Cpu] = cpuHash,
        };
    }
}
