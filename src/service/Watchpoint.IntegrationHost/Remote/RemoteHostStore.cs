using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>What a paired remote host keeps (IHO §8): its id, the addresses to reach the node, the site CA it pins, its certificate.</summary>
/// <param name="HostId">Its id (the CN of its certificate).</param>
/// <param name="Addresses">The host link addresses, in the order to try them.</param>
/// <param name="CaCertificate">The site CA (PEM), the only root a node's server certificate may chain to besides the OS trust store.</param>
/// <param name="Certificate">Its client certificate (PEM); the private key is kept apart (<see cref="RemoteHostStore"/>).</param>
internal sealed record RemoteHostConfig(
    [property: JsonPropertyName("hostId")] string HostId,
    [property: JsonPropertyName("addresses")] IReadOnlyList<string> Addresses,
    [property: JsonPropertyName("caCertificate")] string CaCertificate,
    [property: JsonPropertyName("certificate")] string Certificate);

/// <summary>
/// The data folder of a remote host (IHO §8, §10): <c>host.json</c> (<see cref="RemoteHostConfig"/>), <c>host.key</c> (the private key:
/// DPAPI, machine scope, on Windows; PKCS#8 PEM, mode 0600, elsewhere), <c>buffer.db</c> and <c>packages/</c>. The folder is created
/// mode 0700. Files are replaced atomically (written beside, then moved). A renewal writes <c>host.key.next</c> first, then
/// <c>host.json</c>, then moves the key in place; a cut in between is repaired at the next load (the key that matches the
/// certificate wins).
/// </summary>
internal sealed class RemoteHostStore
{
    private const string ConfigFile = "host.json";
    private const string KeyFile = "host.key";
    private const string NextKeyFile = "host.key.next";
    private static readonly byte[] _entropy = "Watchpoint.IntegrationHost.Key.v1"u8.ToArray();
    private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    public RemoteHostStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
    }

    /// <summary>Gets the data folder.</summary>
    public string Directory { get; }

    /// <summary>Gets the durable observation buffer's file.</summary>
    public string BufferFile => Path.Join(Directory, "buffer.db");

    /// <summary>Gets the package cache's folder.</summary>
    public string PackagesDirectory => Path.Join(Directory, "packages");

    /// <summary>Gets what is said when another process has the folder (IHO §8).</summary>
    public string InUse => $"The data folder {Directory} is in use by another running integration host, or by a pairing. This one stops and changed nothing. "
        + "One data folder belongs to one host: stop the other one, or give this one a folder of its own (--data).";

    /// <summary>Gets whether the host is paired (its configuration exists).</summary>
    public bool IsPaired => File.Exists(Path.Join(Directory, ConfigFile));

    /// <summary>The default data folder: <c>%ProgramData%\Watchpoint\IntegrationHost</c> on Windows, <c>/var/lib/watchpoint-integration-host</c> elsewhere.</summary>
    public static string DefaultDirectory() => OperatingSystem.IsWindows()
        ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Watchpoint", "IntegrationHost")
        : "/var/lib/watchpoint-integration-host";

    /// <summary>Reads the configuration, or <see langword="null"/> when the host is not paired.</summary>
    public RemoteHostConfig? Load()
    {
        var file = Path.Join(Directory, ConfigFile);
        if (!File.Exists(file))
        {
            return null;
        }

        var config = JsonSerializer.Deserialize<RemoteHostConfig>(File.ReadAllBytes(file), _json)
            ?? throw new InvalidDataException($"{file} is empty.");
        return config.HostId.Length == 0 || config.Addresses.Count == 0 || config.CaCertificate.Length == 0 || config.Certificate.Length == 0
            ? throw new InvalidDataException($"{file} is incomplete.")
            : config;
    }

    /// <summary>Stores a new pairing: the key first, then the configuration.</summary>
    public void Save(RemoteHostConfig config, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(key);
        CreateDirectory();
        WriteAtomically(KeyFile, ProtectKey(key));
        WriteAtomically(ConfigFile, JsonSerializer.SerializeToUtf8Bytes(config, _json));
        File.Delete(Path.Join(Directory, NextKeyFile));
    }

    /// <summary>Stores a renewed certificate and its new key (see the class remarks for the order).</summary>
    public RemoteHostConfig SaveRenewed(RemoteHostConfig config, string certificatePem, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(key);
        var renewed = config with { Certificate = certificatePem };
        WriteAtomically(NextKeyFile, ProtectKey(key));
        WriteAtomically(ConfigFile, JsonSerializer.SerializeToUtf8Bytes(renewed, _json));
        File.Move(Path.Join(Directory, NextKeyFile), Path.Join(Directory, KeyFile), overwrite: true);
        return renewed;
    }

    /// <summary>The host's certificate with its private key, for TLS client authentication.</summary>
    public X509Certificate2 LoadIdentity(RemoteHostConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        using var certificate = X509Certificate2.CreateFromPem(config.Certificate);
        var next = Path.Join(Directory, NextKeyFile);
        if (File.Exists(next))
        {
            // A renewal was cut: keep whichever key matches the certificate on file.
            using var candidate = UnprotectKey(File.ReadAllBytes(next));
            if (Matches(certificate, candidate))
            {
                File.Move(next, Path.Join(Directory, KeyFile), overwrite: true);
            }
            else
            {
                File.Delete(next);
            }
        }

        using var key = UnprotectKey(File.ReadAllBytes(Path.Join(Directory, KeyFile)));
        if (!Matches(certificate, key))
        {
            throw new InvalidDataException("The host's key does not match its certificate; pair the host again.");
        }

        return Identity(certificate, key);
    }

    /// <summary>A certificate with its key, usable by SslStream on every OS (Windows needs a key it can use from a PKCS#12 import).</summary>
    public static X509Certificate2 Identity(X509Certificate2 certificate, ECDsa key)
    {
        using var withKey = certificate.CopyWithPrivateKey(key);
        return OperatingSystem.IsWindows()
            ? X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.EphemeralKeySet)
            : X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>Whether a key is the one a certificate was issued for.</summary>
    public static bool Matches(X509Certificate2 certificate, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        using var certificateKey = certificate.GetECDsaPublicKey();
        return certificateKey is not null
            && certificateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo());
    }

    private static byte[] ProtectKey(ECDsa key)
    {
        var pkcs8 = key.ExportPkcs8PrivateKey();
        try
        {
            return OperatingSystem.IsWindows()
                ? ProtectedData.Protect(pkcs8, _entropy, DataProtectionScope.LocalMachine)
                : Encoding.ASCII.GetBytes(PemEncoding.Write("PRIVATE KEY", pkcs8));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    private static ECDsa UnprotectKey(byte[] stored)
    {
        var pkcs8 = OperatingSystem.IsWindows()
            ? ProtectedData.Unprotect(stored, _entropy, DataProtectionScope.LocalMachine)
            : PemEncoding.TryFind(Encoding.ASCII.GetString(stored), out var pem) && Encoding.ASCII.GetString(stored)[pem.Label].Equals("PRIVATE KEY", StringComparison.Ordinal)
                ? Convert.FromBase64String(Encoding.ASCII.GetString(stored)[pem.Base64Data])
                : throw new InvalidDataException("The host's key file is not a PKCS#8 PEM key.");
        try
        {
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(pkcs8, out _);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    /// <summary>Creates the folder, for this account alone, if it is missing.</summary>
    public void CreateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(Directory);
        }
        else
        {
            System.IO.Directory.CreateDirectory(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private void WriteAtomically(string name, byte[] content)
    {
        var target = Path.Join(Directory, name);
        var temporary = target + ".tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, target, overwrite: true);
    }
}
