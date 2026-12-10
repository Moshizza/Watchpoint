using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Packages;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using PackageKey = Watchpoint.Integrations.Loading.Packages.PackageKey;

namespace Watchpoint.Integrations.Internal.Hosting;

/// <summary>
/// What the remote host link trusts (IHO §8, design D5–D7), from the host registry (credentials, revocation list, kept in
/// memory), the site CA (SEC) and the package keys.
/// </summary>
/// <remarks>The registry comes through <paramref name="registryOf"/>: it needs the remote hosts, which need this trust.</remarks>
internal sealed class RemoteHostTrust(Func<HostRegistry> registryOf, ISiteCertificateService certificates, TrustedKeys keys, HostingOptions options, ILogger<RemoteHostTrust> logger)
    : IRemoteHostTrust
{
    private HostRegistry Registry => registryOf();

    public X509Certificate2 CertificateAuthority => certificates.GetCaCertificate();

    public IReadOnlyList<PackageKey> SitePackageKeys => [.. keys.SiteKeys().Select(k => new PackageKey(k.KeyId, k.PublicKey, k.Development, k.NotBefore, k.NotAfter))];

    public bool AllowDevelopmentPackages => keys.AllowsDevelopment;

    public Task<X509Certificate2> IssueServerCertificateAsync(IReadOnlyList<string> dnsNames, TimeSpan validity, CancellationToken ct) =>
        certificates.IssueAsync(new CertificateRequestSpec(dnsNames.Count > 0 ? dnsNames[0] : Environment.MachineName, dnsNames, [], CertificateUsage.Server, validity), ct);

    public RemoteHostCredential? Find(Guid hostId) => Registry.Credential(hostId);

    public bool IsRevoked(string thumbprint) => Registry.IsRevoked(thumbprint);

    public void OnAuthenticated(Guid hostId, string thumbprint)
    {
        // The host uses its current certificate: the previous one (kept during a renewal) is no longer accepted.
        if (Registry.Credential(hostId) is { PreviousThumbprint: not null, Thumbprint: { } current } && string.Equals(current, thumbprint, StringComparison.OrdinalIgnoreCase))
        {
            _ = ForgetPreviousAsync(hostId, thumbprint);
        }
    }

    public async Task<Result<string>> RenewAsync(Guid hostId, string csrPem, CancellationToken ct)
    {
        if (Registry.Credential(hostId) is not { Enabled: true })
        {
            return Error.Forbidden(HostingErrors.SessionRefused, ("host", hostId.ToString("D")));
        }

        // Same rules as pairing (design D3): only the CSR's public key is used; the name is the authenticated host's id.
        var spec = new CertificateRequestSpec(hostId.ToString("D"), [], [], CertificateUsage.Client, options.RemoteCertificateValidity);
        var issued = await certificates.IssueFromCsrAsync(csrPem, spec, ct).ConfigureAwait(false);
        if (!issued.TryGetValue(out var certificate, out var error))
        {
            return error;
        }

        using (certificate)
        {
            var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            await Registry.SetCertificateAsync(hostId, certificate.GetCertHashString(HashAlgorithmName.SHA256), notAfter, renewal: true, ct).ConfigureAwait(false);
            IntegrationLog.RemoteHostCertificateRenewed(logger, hostId, notAfter);
            return certificate.ExportCertificatePem();
        }
    }

    private async Task ForgetPreviousAsync(Guid hostId, string thumbprint)
    {
        try
        {
            await Registry.SetCertificateAsync(hostId, thumbprint, default, renewal: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            IntegrationLog.HostStoreFailed(logger, ex, hostId);
        }
    }
}
