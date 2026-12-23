using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Watchpoint.Integrations.Testing;

/// <summary>
/// Stages a connector package the way <c>wppack</c> will: the build output of a connector project (manifest, content
/// folders, assemblies with their <c>.deps.json</c>, any top-level files such as <c>knownTypes.json</c>), a
/// <c>files</c> list with SHA-256 hashes, and a signature. Shared by <see cref="SimulatorPackage"/> and the other
/// connector package stagers.
/// </summary>
internal static class ConnectorPackage
{
    /// <summary>Content folders staged for every connector unless a stager asks for a different set.</summary>
    public static readonly string[] DefaultContentFolders = ["types", "i18n", "settings", "docs"];

    /// <summary>Writes the package as an unpacked folder.</summary>
    /// <param name="contentSource">
    /// Folder holding the connector's own <c>manifest.json</c> and content folders — its project source directory, not a
    /// build output shared with other connectors: several connectors' build outputs can land in the same test assembly
    /// output directory (every <c>manifest.json</c> is named identically, so each would overwrite the others there).
    /// </param>
    /// <param name="assemblyDir">Folder holding the built assemblies (safe to share: their file names are unique).</param>
    /// <param name="target">The folder to write (created).</param>
    /// <param name="key">The signing key.</param>
    /// <param name="assemblies">Private assembly names (without extension) to ship under <c>lib/</c>, with their <c>.deps.json</c> if present.</param>
    /// <param name="contentFolders">Content folders to stage; defaults to <see cref="DefaultContentFolders"/>.</param>
    /// <param name="topLevelFiles">Extra top-level files (e.g. <c>knownTypes.json</c>) staged if present in <paramref name="contentSource"/>.</param>
    /// <returns><paramref name="target"/>.</returns>
    public static string Stage(string contentSource, string assemblyDir, string target, TestKey key, IReadOnlyList<string> assemblies,
        IReadOnlyList<string>? contentFolders = null, IReadOnlyList<string>? topLevelFiles = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var folder in contentFolders ?? DefaultContentFolders)
        {
            var source = Path.Combine(contentSource, folder);
            if (!Directory.Exists(source))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                files[$"{folder}/{Path.GetRelativePath(source, file).Replace('\\', '/')}"] = File.ReadAllBytes(file);
            }
        }

        foreach (var topLevel in topLevelFiles ?? [])
        {
            var source = Path.Combine(contentSource, topLevel);
            if (File.Exists(source))
            {
                files[topLevel] = File.ReadAllBytes(source);
            }
        }

        foreach (var assembly in assemblies)
        {
            files[$"lib/{assembly}.dll"] = File.ReadAllBytes(Path.Combine(assemblyDir, assembly + ".dll"));
            var deps = Path.Combine(assemblyDir, assembly + ".deps.json");
            if (File.Exists(deps))
            {
                files[$"lib/{assembly}.deps.json"] = File.ReadAllBytes(deps);
            }
        }

        var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(contentSource, "manifest.json")))!.AsObject();
        manifest["files"] = new JsonArray([.. files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => (JsonNode)new JsonObject
        {
            ["path"] = f.Key,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(f.Value)),
        })]);
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        files["manifest.json"] = manifestBytes;
        files["signature.sig"] = Encoding.UTF8.GetBytes(key.SignatureFile(manifestBytes));

        foreach (var (path, content) in files)
        {
            var file = Path.Combine(target, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
        }

        return target;
    }
}
