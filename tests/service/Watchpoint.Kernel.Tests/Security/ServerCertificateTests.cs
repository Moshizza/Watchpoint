using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Watchpoint.Kernel.Security;
using Xunit;

namespace Watchpoint.Kernel.Tests.Security;

public sealed class ServerCertificateTests
{
    // Made with openssl x509 -pubkey | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | base64.
    private const string Certificate = """
        -----BEGIN CERTIFICATE-----
        MIIBgzCCASmgAwIBAgIUd9f235e9R2ZdEC3bgRQESfPBCKIwCgYIKoZIzj0EAwIw
        FjEUMBIGA1UEAwwLcGluLmV4YW1wbGUwIBcNMjYxMjMxMjM1NjA1WhgPMjEyNjEy
        MDcyMzU2MDVaMBYxFDASBgNVBAMMC3Bpbi5leGFtcGxlMFkwEwYHKoZIzj0CAQYI
        KoZIzj0DAQcDQgAERz2AbD0upTTa5OBIjYNtvohzAJyxEsW/GUS6BrxHCsS5BtfW
        aUNLmia4FFABjHZcdW2aEv+ic9H2y9qH9DgXSKNTMFEwHQYDVR0OBBYEFOGkmP+f
        dhCzjt8CBocF9XjXuRH5MB8GA1UdIwQYMBaAFOGkmP+fdhCzjt8CBocF9XjXuRH5
        MA8GA1UdEwEB/wQFMAMBAf8wCgYIKoZIzj0EAwIDSAAwRQIhANRFnzvGquADMxoI
        27hkwTWimsL/J0nkIvM15MJ158PZAiB5NXdPEKzL5H1YeyDE1ujTrOrJCAprlI0s
        7R0G7fr70A==
        -----END CERTIFICATE-----
        """;

    [Fact]
    public void K_U_065_The_pin_of_a_certificate_is_the_one_openssl_shows()
    {
        using var certificate = X509Certificate2.CreateFromPem(Certificate);
        Convert.ToBase64String(ServerCertificate.PublicKeySha256(certificate)).ShouldBe("K/ND4mVuwGFl3Eg7phzwjliEvX1Qdr9LxJ3FO1buauA=");
    }
}
