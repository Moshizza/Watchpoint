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

    [Theory]
    [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", true)]
    [InlineData("00:01:02:03:04:05:06:07:08:09:0A:0B:0C:0D:0E:0F:10:11:12:13:14:15:16:17:18:19:1A:1B:1C:1D:1E:1F", true)]
    [InlineData(" sha256/AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8= ", true)]
    [InlineData("AAECAwQFBgc=", false)]
    [InlineData("not a pin", false)]
    [InlineData(null, false)]
    public void K_U_066_A_pin_is_read_as_hex_or_base64(string? text, bool valid) =>
        ServerCertificate.ParsePin(text).ShouldBe(valid ? [.. Enumerable.Range(0, 32).Select(i => (byte)i)] : null);
}
