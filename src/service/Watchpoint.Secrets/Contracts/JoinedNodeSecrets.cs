using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Internal;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Secrets.Contracts;

/// <summary>The certificates of a node that joins, with the keys it made for them.</summary>
/// <param name="Ca">The site CA (PEM).</param>
/// <param name="Server">The server certificate (PEM).</param>
/// <param name="ServerKey">Its key.</param>
/// <param name="Node">The certificate for the connections between nodes (PEM).</param>
/// <param name="NodeKey">Its key.</param>
public sealed record JoinedNodeCertificates(string Ca, string Server, ECDsa ServerKey, string Node, ECDsa NodeKey);

/// <summary>The other side of <see cref="IClusterJoinSecrets.Export"/> (spec SEC §6.4): the secrets of a cluster in the data folder of a new node.</summary>
public static class JoinedNodeSecrets
{
    /// <summary>Whether the provider of the node can hold the key of a cluster, asked before a token is used.</summary>
    /// <param name="options">The node.</param>
    /// <returns>Success, or <c>secrets.master_key.unavailable</c>.</returns>
    public static Result CanWrite(SecretsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var keys = new MasterKeyAccessor(options, Environment.GetEnvironmentVariable, Microsoft.Extensions.Logging.Abstractions.NullLogger<MasterKeyAccessor>.Instance);
        try
        {
            return keys.IsAvailable ? Result.Success() : SecretsErrors.MasterKeyUnavailable(keys.ProviderName, "it holds no key here; set the master key of the cluster first");
        }
        catch (SecretsException ex)
        {
            return ex.Error;
        }
    }

    /// <summary>
    /// Writes the master key where the provider of the node keeps it, and the shared secrets and the own keys sealed under it. Only into a folder without a
    /// master key: a node with secrets of its own would lose them.
    /// </summary>
    /// <param name="options">The node: its folder, id and master key provider.</param>
    /// <param name="exported">What <see cref="IClusterJoinSecrets.Export"/> made.</param>
    /// <param name="certificates">The certificates and keys.</param>
    /// <param name="loggers">The loggers.</param>
    /// <returns>Success, or <c>secrets.master_key.unavailable</c>: the key exists already, cannot be kept, or (provider <c>environment</c>) is another one.</returns>
    public static Result Write(SecretsOptions options, ReadOnlyMemory<byte> exported, JoinedNodeCertificates certificates, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificates);
        ArgumentNullException.ThrowIfNull(loggers);
        var keys = new MasterKeyAccessor(options, Environment.GetEnvironmentVariable, loggers.CreateLogger<MasterKeyAccessor>());
        using var json = JsonDocument.Parse(exported);
        var key = json.RootElement.GetProperty("masterKey").GetBytesFromBase64();
        try
        {
            using var master = new MasterKey(key);
            try
            {
                keys.Import(master);
            }
            catch (SecretsException ex)
            {
                return ex.Error;
            }

            var bootstrap = new BootstrapSecretStore(options, keys, loggers.CreateLogger<BootstrapSecretStore>());
            foreach (var secret in json.RootElement.GetProperty("bootstrap").EnumerateObject())
            {
                if (Store(bootstrap, secret.Name, secret.Value.GetBytesFromBase64()) is { IsSuccess: false } failed)
                {
                    return failed;
                }
            }

            foreach (var (name, own) in new[] { (SiteCertificateService.NodeKeyName, certificates.ServerKey), (SiteCertificateService.LinkKeyName, certificates.NodeKey) })
            {
                if (Store(bootstrap, name, own.ExportPkcs8PrivateKey()) is { IsSuccess: false } failed)
                {
                    return failed;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        foreach (var (file, pem) in new[] { ("site-ca.crt", certificates.Ca), ("node.crt", certificates.Server), ("node-link.crt", certificates.Node) })
        {
            SiteCertificateService.WriteCertificate(Path.Join(options.CertificatesDirectory, file), pem);
        }

        // Nobody issues these again: the names have to be there when the join says that it is done.
        FinalName.FlushFolder(options.CertificatesDirectory);

        return Result.Success();
    }

    private static Result Store(BootstrapSecretStore bootstrap, string name, byte[] value)
    {
        try
        {
            return bootstrap.Write(name, value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }
}
