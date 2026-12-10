using System.Security.Cryptography;
using System.Text.Json;
using NSec.Cryptography;

namespace Watchpoint.Integrations.Loading.Packages;

/// <summary>A public key packages may be signed with (IRT §4.4).</summary>
/// <param name="KeyId">The key id named by <c>signature.sig</c>.</param>
/// <param name="PublicKey">The raw Ed25519 public key (32 bytes).</param>
/// <param name="Development">Whether it is a development key.</param>
/// <param name="NotBefore">Start of validity (release keys).</param>
/// <param name="NotAfter">End of validity (release keys).</param>
public sealed record PackageKey(string KeyId, byte[] PublicKey, bool Development, DateTimeOffset? NotBefore = null, DateTimeOffset? NotAfter = null)
{
    /// <summary>The length of an Ed25519 public key.</summary>
    public const int PublicKeyLength = 32;

    /// <summary>Whether the key is valid at <paramref name="now"/>.</summary>
    /// <param name="now">The time.</param>
    /// <returns><see langword="true"/> when within its validity.</returns>
    public bool IsValidAt(DateTimeOffset now) => (NotBefore is null || now >= NotBefore) && (NotAfter is null || now <= NotAfter);
}

/// <summary>Why a package signature does not verify.</summary>
public enum SignatureFailure
{
    /// <summary>It verifies.</summary>
    None,

    /// <summary>No <c>signature.sig</c>.</summary>
    NoSignature,

    /// <summary><c>signature.sig</c> cannot be read.</summary>
    Malformed,

    /// <summary>The key is not trusted (unknown, out of validity, or a development key where they are not allowed).</summary>
    UntrustedKey,

    /// <summary>The signature does not match the manifest.</summary>
    Mismatch,
}

/// <summary>
/// The integrity checks of a package shared by the node (IRT §4.3 steps 3–4) and remote hosts (IHO §9, which verify every package
/// they fetch again): the Ed25519 signature of the exact bytes of <c>manifest.json</c>, and the SHA-256 of every file it lists. The
/// manifest lists every file, so together they cover the whole package.
/// </summary>
public static class PackageTrust
{
    /// <summary>The manifest file.</summary>
    public const string ManifestFile = "manifest.json";

    /// <summary>The signature file.</summary>
    public const string SignatureFile = "signature.sig";

    private const int SignatureLength = 64;
    private const int MaxSignatureFileBytes = 4096;

    /// <summary>Verifies <c>signature.sig</c> of the package in <paramref name="packageDir"/>.</summary>
    /// <param name="packageDir">The unpacked package.</param>
    /// <param name="manifestBytes">The exact bytes of its manifest.</param>
    /// <param name="find">Finds a trusted key by id (<see langword="null"/>: not trusted).</param>
    /// <param name="key">The key that signed it, when it verifies.</param>
    /// <param name="keyId">The key id the signature names, when it could be read.</param>
    /// <returns><see cref="SignatureFailure.None"/>, or why it does not verify.</returns>
    public static SignatureFailure VerifySignature(string packageDir, ReadOnlySpan<byte> manifestBytes, Func<string, PackageKey?> find, out PackageKey? key, out string? keyId)
    {
        ArgumentNullException.ThrowIfNull(find);
        key = null;
        keyId = null;
        var file = Path.Join(packageDir, SignatureFile);
        if (!File.Exists(file))
        {
            return SignatureFailure.NoSignature;
        }

        if (new FileInfo(file).Length > MaxSignatureFileBytes || !TryReadSignature(File.ReadAllBytes(file), out var id, out var signature))
        {
            return SignatureFailure.Malformed;
        }

        keyId = id;
        if (find(id) is not { } trusted)
        {
            return SignatureFailure.UntrustedKey;
        }

        var algorithm = SignatureAlgorithm.Ed25519;
        if (!PublicKey.TryImport(algorithm, trusted.PublicKey, KeyBlobFormat.RawPublicKey, out var publicKey) || publicKey is null)
        {
            return SignatureFailure.UntrustedKey;
        }

        if (!algorithm.Verify(publicKey, manifestBytes, signature))
        {
            return SignatureFailure.Mismatch;
        }

        key = trusted;
        return SignatureFailure.None;
    }

    /// <summary>
    /// Checks the files of the package against the hashes its manifest lists: every file present (but the manifest and the
    /// signature) is listed with its hash, and every listed file is present.
    /// </summary>
    /// <param name="packageDir">The unpacked package.</param>
    /// <param name="listed">The manifest's files: relative path (with <c>/</c>) → lower-case SHA-256.</param>
    /// <returns>The problems: (file, <c>unlisted</c> | <c>mismatch</c> | <c>missing</c>, actual hash); empty when all match.</returns>
    public static IReadOnlyList<(string File, string Problem, string? Actual)> CheckFiles(string packageDir, IReadOnlyDictionary<string, string> listed)
    {
        ArgumentNullException.ThrowIfNull(listed);
        var problems = new List<(string, string, string?)>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(packageDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(packageDir, path).Replace('\\', '/');
            if (relative is ManifestFile or SignatureFile)
            {
                continue;
            }

            present.Add(relative);
            if (!listed.TryGetValue(relative, out var expected))
            {
                problems.Add((relative, "unlisted", null));
                continue;
            }

            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add((relative, "mismatch", actual));
            }
        }

        foreach (var missing in listed.Keys.Where(f => !present.Contains(f)).Order(StringComparer.Ordinal))
        {
            problems.Add((missing, "missing", null));
        }

        return problems;
    }

    /// <summary>Reads the id, version and file list of a manifest without the document model (the host program has none).</summary>
    /// <param name="manifestBytes">The manifest.</param>
    /// <param name="id">The package id.</param>
    /// <param name="version">The package version.</param>
    /// <param name="files">The listed files and hashes.</param>
    /// <returns>Whether the manifest could be read.</returns>
    public static bool TryReadManifest(ReadOnlySpan<byte> manifestBytes, out string id, out string version, out IReadOnlyDictionary<string, string> files)
    {
        id = version = string.Empty;
        files = new Dictionary<string, string>();
        try
        {
            var reader = new Utf8JsonReader(manifestBytes);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var listed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in filesElement.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object
                    || !file.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String
                    || !file.TryGetProperty("sha256", out var sha) || sha.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                listed[path.GetString()!] = sha.GetString()!;
            }

            id = idElement.GetString()!;
            version = versionElement.GetString()!;
            files = listed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadSignature(byte[] json, out string keyId, out byte[] signature)
    {
        keyId = string.Empty;
        signature = [];
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("alg", out var alg) || alg.ValueKind != JsonValueKind.String || alg.GetString() != "Ed25519"
                || !root.TryGetProperty("keyId", out var id) || id.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("signature", out var sig) || sig.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            keyId = id.GetString()!;
            var bytes = new byte[SignatureLength];
            if (!Convert.TryFromBase64String(sig.GetString()!, bytes, out var written) || written != SignatureLength)
            {
                return false;
            }

            signature = bytes;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
