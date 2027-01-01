using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Watchpoint.Secrets.Internal;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Secrets.Tests;

[Trait("layer", "U")]
[Trait("spec", "SEC")]
public sealed class CertificateTests : IDisposable
{
    private readonly SecretsHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void SEC_U_023_The_certificate_between_nodes_is_renewed_for_the_same_key()
    {
        var service = _harness.CreateCertificates();
        var link = service.GetNodeLink();
        using var ca = X509Certificate2.CreateFromPem(link.Ca);
        using var certificate = X509Certificate2.CreateFromPem(link.Certificate, link.Key);
        ca.Thumbprint.ShouldBe(service.GetCaCertificate().Thumbprint);
        certificate.GetNameInfo(X509NameType.SimpleName, false).ShouldBe("node-1");
        certificate.Issuer.ShouldBe(ca.Subject);
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Select(o => o.Value)
            .ShouldBe(["1.3.6.1.5.5.7.3.1", "1.3.6.1.5.5.7.3.2"], ignoreOrder: true);
        link.ToString().ShouldNotContain("PRIVATE");
        _harness.CreateCertificates().GetNodeLink().ShouldBe(link, "a restart keeps it");

        _harness.Clock.Advance(TimeSpan.FromDays(710));
        var renewed = _harness.CreateCertificates().GetNodeLink();
        renewed.Certificate.ShouldNotBe(link.Certificate);
        renewed.Key.ShouldBe(link.Key, "the other nodes know it by the key");

        // The node joins: it has the CA of another site now.
        using (var cluster = new SecretsHarness())
        {
            cluster.Clock.Advance(TimeSpan.FromDays(710));
            var other = cluster.CreateCertificates();
            other.Initialize();
            using var key = cluster.Bootstrap.Read(SiteCertificateService.CaKeyName).Value;
            key.Use(k => _harness.Bootstrap.Write(SiteCertificateService.CaKeyName, k)).IsSuccess.ShouldBeTrue();
            File.Copy(other.CaPath, service.CaPath, overwrite: true);
        }

        var joined = _harness.CreateCertificates().GetNodeLink();
        joined.Key.ShouldBe(link.Key);
        joined.Ca.ShouldNotBe(link.Ca);
        using var newCa = X509Certificate2.CreateFromPem(joined.Ca);
        using var again = X509Certificate2.CreateFromPem(joined.Certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(newCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = _harness.Clock.GetUtcNow().LocalDateTime;
        chain.Build(again).ShouldBeTrue();
        _harness.CreateCertificates().GetNodeLink().ShouldBe(joined, "once");
    }

    [Fact]
    public void SEC_U_018_CA_and_node_certificate_generation()
    {
        var service = _harness.CreateCertificates();

        var ca = service.GetCaCertificate();
        var node = service.GetServerCertificate();

        var constraints = ca.Extensions.OfType<X509BasicConstraintsExtension>().Single();
        (constraints.CertificateAuthority, constraints.HasPathLengthConstraint, constraints.PathLengthConstraint).ShouldBe((true, true, 0));
        ca.Subject.ShouldBe("CN=Watchpoint Site CA Test site");
        ca.GetECDsaPublicKey()!.ExportParameters(false).Curve.Oid.Value.ShouldBe("1.2.840.10045.3.1.7"); // P-256
        (ca.NotAfter - ca.NotBefore).TotalDays.ShouldBeGreaterThan(3649);
        File.Exists(Path.Combine(_harness.Options.CertificatesDirectory, "site-ca.crt")).ShouldBeTrue();
        _harness.Bootstrap.Exists("site-ca.key").ShouldBeTrue();

        node.HasPrivateKey.ShouldBeTrue();
        var san = node.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        san.EnumerateDnsNames().ShouldContain("localhost");
        san.EnumerateIPAddresses().ShouldContain(IPAddress.Loopback);
        node.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Select(o => o.Value).ShouldContain("1.3.6.1.5.5.7.3.1");
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = _harness.Clock.GetUtcNow().UtcDateTime;
        chain.Build(node).ShouldBeTrue(string.Join(", ", chain.ChainStatus.Select(s => s.StatusInformation)));
        service.GetCaFingerprintSha256().ShouldBe(ca.GetCertHashString(HashAlgorithmName.SHA256));

        // A second service on the same data folder loads the same certificates.
        var reloaded = _harness.CreateCertificates();
        reloaded.GetCaCertificate().Thumbprint.ShouldBe(ca.Thumbprint);
        reloaded.GetServerCertificate().Thumbprint.ShouldBe(node.Thumbprint);
        reloaded.GetServerCertificate().HasPrivateKey.ShouldBeTrue();
    }

    [Fact]
    public async Task SEC_U_021_Issue_from_a_CSR_uses_only_its_key()
    {
        var service = _harness.CreateCertificates();
        var ca = service.GetCaCertificate();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var asked = new CertificateRequest("CN=someone-else", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("evil.example");
        asked.CertificateExtensions.Add(names.Build());
        asked.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var spec = new Contracts.CertificateRequestSpec("0193a1f2-0000-7000-8000-000000000001", [], [], Contracts.CertificateUsage.Client, TimeSpan.FromDays(365));

        var issued = (await service.IssueFromCsrAsync(asked.CreateSigningRequestPem(), spec, TestContext.Current.CancellationToken)).Value;

        issued.HasPrivateKey.ShouldBeFalse();
        issued.Subject.ShouldBe("CN=0193a1f2-0000-7000-8000-000000000001");
        issued.Extensions.OfType<X509SubjectAlternativeNameExtension>().ShouldBeEmpty();
        issued.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.ShouldBeFalse();
        issued.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Select(o => o.Value)
            .ShouldBe(["1.3.6.1.5.5.7.3.2"]);
        issued.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo().ShouldBe(key.ExportSubjectPublicKeyInfo());
        (issued.NotAfter - issued.NotBefore).TotalDays.ShouldBe(365, tolerance: 0.01);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = _harness.Clock.GetUtcNow().UtcDateTime;
        chain.Build(issued).ShouldBeTrue();

        using var rsa = RSA.Create(2048);
        var rsaCsr = new CertificateRequest("CN=x", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequestPem();
        (await service.IssueFromCsrAsync(rsaCsr, spec, TestContext.Current.CancellationToken)).Error.Code.Value
            .ShouldBe(Contracts.SecretsErrors.CertificateRequestInvalidCode);

        var der = asked.CreateSigningRequest();
        der[^5] ^= 0x01; // inside the signature
        var tampered = PemEncoding.WriteString("CERTIFICATE REQUEST", der);
        (await service.IssueFromCsrAsync(tampered, spec, TestContext.Current.CancellationToken)).Error.Code.Value
            .ShouldBe(Contracts.SecretsErrors.CertificateRequestInvalidCode);
        (await service.IssueFromCsrAsync("garbage", spec, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SEC_U_019_Renewal_at_less_than_30_days()
    {
        var service = _harness.CreateCertificates();
        var first = service.GetServerCertificate();
        service.CheckRenewal();
        service.GetServerCertificate().Thumbprint.ShouldBe(first.Thumbprint);

        _harness.Clock.AdvanceTo(new DateTimeOffset(first.NotAfter.ToUniversalTime()).AddDays(-29));
        service.CheckRenewal();

        var renewed = service.GetServerCertificate();
        renewed.Thumbprint.ShouldNotBe(first.Thumbprint);
        renewed.NotAfter.ShouldBeGreaterThan(first.NotAfter);
        _harness.Logs.WithEventId(2240).Count().ShouldBe(2); // first issue + renewal
    }

    [Fact]
    public void SEC_U_031_A_renewal_that_cannot_write_keeps_the_certificate_in_use_and_is_tried_again()
    {
        var service = _harness.CreateCertificates();
        var first = service.GetServerCertificate();
        var file = Path.Combine(_harness.Options.CertificatesDirectory, "node.crt");
        _harness.Clock.AdvanceTo(new DateTimeOffset(first.NotAfter.ToUniversalTime()).AddDays(-29));

        // A folder in place of the file: it cannot be replaced, on any system.
        File.Delete(file);
        Directory.CreateDirectory(file);
        service.CheckRenewal();
        service.GetServerCertificate().Thumbprint.ShouldBe(first.Thumbprint);
        _harness.Logs.WithEventId(2243).ShouldHaveSingleItem();

        Directory.Delete(file);
        service.CheckRenewal();
        service.GetServerCertificate().Thumbprint.ShouldNotBe(first.Thumbprint);
        _harness.Logs.WithEventId(2243).ShouldHaveSingleItem();
    }

    [Fact]
    public void SEC_U_029_A_renewal_that_was_cut_between_the_key_and_the_certificate_is_done_again()
    {
        var service = _harness.CreateCertificates();
        var first = service.GetServerCertificate();

        // The power went, or the process ended: the new key is there, the certificate is still the old one.
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            _harness.Bootstrap.Write(SiteCertificateService.NodeKeyName, key.ExportPkcs8PrivateKey()).IsSuccess.ShouldBeTrue();
        }

        var issued = _harness.CreateCertificates().GetServerCertificate();
        issued.Thumbprint.ShouldNotBe(first.Thumbprint);
        issued.HasPrivateKey.ShouldBeTrue();
        _harness.CreateCertificates().GetServerCertificate().Thumbprint.ShouldBe(issued.Thumbprint, "once");
    }

    [Fact]
    public void SEC_U_036_The_certificates_are_read_and_renewed_while_another_process_has_their_files()
    {
        var first = _harness.CreateCertificates();
        var server = first.GetServerCertificate();
        _harness.Clock.Advance(server.NotAfter.ToUniversalTime() - _harness.Clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(1));

        using (FinalName.OpenRead(first.NodePath))
        {
            first.CheckRenewal();
        }

        var renewed = first.GetServerCertificate();
        renewed.Thumbprint.ShouldNotBe(server.Thumbprint);
        using var ca = MasterKeyAndBootstrapTests.HeldAsByAMove(first.CaPath);
        using var node = MasterKeyAndBootstrapTests.HeldAsByAMove(first.NodePath);
        var second = _harness.CreateCertificates();
        second.GetServerCertificate().Thumbprint.ShouldBe(renewed.Thumbprint);
        second.GetCaCertificate().Thumbprint.ShouldBe(first.GetCaCertificate().Thumbprint);
    }

    [Fact]
    public void SEC_U_020_Customer_certificate_overrides()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var customer = new CertificateRequest("CN=watchpoint.customer.example", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(_harness.Clock.GetUtcNow().AddDays(-1), _harness.Clock.GetUtcNow().AddYears(1));
        Directory.CreateDirectory(_harness.Options.DataDirectory);
        var path = Path.Combine(_harness.Options.DataDirectory, "customer.pfx");
        File.WriteAllBytes(path, customer.Export(X509ContentType.Pkcs12));
        _harness.Options.CertificatePath = path;

        var service = _harness.CreateCertificates();

        service.GetServerCertificate().Thumbprint.ShouldBe(customer.Thumbprint);
        service.GetServerCertificate().HasPrivateKey.ShouldBeTrue();
        service.GetCaCertificate().Subject.ShouldStartWith("CN=Watchpoint Site CA");
        File.Exists(Path.Combine(_harness.Options.CertificatesDirectory, "node.crt")).ShouldBeFalse();
    }
}
