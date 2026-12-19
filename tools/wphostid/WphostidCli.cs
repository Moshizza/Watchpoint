using System.Security.Cryptography;
using System.Text.Json;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Wphostid;

/// <summary>
/// The <c>/etc/watchpoint/hostid</c> file content (spec LIC §5.3): mounted read-only into containers at
/// <c>/run/watchpoint/hostid</c>.
/// </summary>
/// <param name="HostId">A random 128-bit id, as 32 lower-case hex characters.</param>
/// <param name="Board">The host's <c>board</c> component hash, or <see langword="null"/> if absent.</param>
/// <param name="Os">The host's <c>os</c> component hash, or <see langword="null"/> if absent.</param>
/// <param name="Nic">The host's <c>nic</c> component hash, or <see langword="null"/> if absent.</param>
public sealed record HostIdDocument(string HostId, string? Board, string? Os, string? Nic);

/// <summary>Command line of <c>wphostid</c> (spec LIC §5.3). Exit codes: 0 success, 2 usage error.</summary>
public static class WphostidCli
{
    public const int Ok = 0;
    public const int Usage = 2;

    public const string Help = "wphostid [--out <file>] [--root <dir>]";

    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Runs the CLI: collects the host's board/os/nic, generates a host id, and writes the file.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="output">Standard output.</param>
    /// <param name="error">Standard error.</param>
    /// <returns>The exit code.</returns>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var outPath = "/etc/watchpoint/hostid";
        var root = "/";
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length:
                    outPath = args[++i];
                    break;
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--help" or "-h":
                    output.WriteLine(Help);
                    return Ok;
                default:
                    error.WriteLine(Help);
                    return Usage;
            }
        }

        var boardRaw = ReadBoard(root);
        var osRaw = TryReadAllText(Path.Combine(root, "etc", "machine-id"));
        var nicRaw = ReadPrimaryNicMac(root);
        var document = BuildDocument(boardRaw, osRaw, nicRaw, GenerateHostId());

        var directory = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(outPath, JsonSerializer.Serialize(document, _jsonOptions));
        output.WriteLine($"Wrote {outPath}");
        return Ok;
    }

    /// <summary>Generates a random 128-bit host id as 32 lower-case hex characters.</summary>
    /// <returns>The host id.</returns>
    public static string GenerateHostId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Builds the document from raw collected values, hashing each with the footprint algorithm (spec LIC §5.1).</summary>
    /// <param name="boardRaw">The raw <c>board</c> value, or <see langword="null"/>.</param>
    /// <param name="osRaw">The raw <c>os</c> value, or <see langword="null"/>.</param>
    /// <param name="nicRaw">The raw <c>nic</c> value, or <see langword="null"/>.</param>
    /// <param name="hostId">The generated host id.</param>
    /// <returns>The document.</returns>
    public static HostIdDocument BuildDocument(string? boardRaw, string? osRaw, string? nicRaw, string hostId) => new(
        hostId,
        FootprintComponent.NormalizeAndHash(FootprintComponentKind.Board, boardRaw),
        FootprintComponent.NormalizeAndHash(FootprintComponentKind.Os, osRaw),
        FootprintComponent.NormalizeAndHash(FootprintComponentKind.Nic, nicRaw));

    private static string? ReadBoard(string root)
    {
        var productUuid = TryReadAllText(Path.Combine(root, "sys", "class", "dmi", "id", "product_uuid"));
        if (productUuid is not null)
        {
            return productUuid;
        }

        var hostInfoPath = Path.Combine(root, "var", "lib", "watchpoint", "hostinfo.json");
        if (!File.Exists(hostInfoPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(hostInfoPath));
            return document.RootElement.TryGetProperty("board", out var value) ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadPrimaryNicMac(string root)
    {
        var netDir = Path.Combine(root, "sys", "class", "net");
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
            if (excludedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || !Directory.Exists(Path.Combine(ifaceDir, "device")))
            {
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
