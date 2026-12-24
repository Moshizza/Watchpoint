using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Shouldly;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>A workstation enrolled over the API (code, CSR, certificate), and its client of the desktop mTLS port.</summary>
internal sealed class EnrolledWorkstation : IDisposable
{
    private readonly X509Certificate2 _certificate;

    private EnrolledWorkstation(string id, X509Certificate2 certificate, int desktopPort)
    {
        Id = id;
        _certificate = certificate;
        var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, ClientCertificateOptions = ClientCertificateOption.Manual };
        handler.ClientCertificates.Add(certificate);
        Desktop = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{desktopPort}/") };
    }

    /// <summary>The workstation id (a GUID).</summary>
    public string Id { get; }

    /// <summary>A client that presents the certificate on the desktop sign-in port.</summary>
    public HttpClient Desktop { get; }

    /// <summary>Enrols a workstation under <paramref name="name"/>, the name the administrator gives with the code.</summary>
    public static async Task<EnrolledWorkstation> EnrolAsync(HttpClient admin, string name, int desktopPort, CancellationToken ct)
    {
        using var codeResponse = await admin.PostAsJsonAsync("api/v1/workstations/enrolment-codes", new { name }, ct);
        codeResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var code = JsonNode.Parse(await codeResponse.Content.ReadAsStringAsync(ct))!["code"]!.GetValue<string>();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var enrolled = await admin.PostAsJsonAsync("api/v1/workstations/enroll", new
        {
            code = code.Replace("-", "", StringComparison.Ordinal),
            csr = new CertificateRequest("CN=MACHINE", key, HashAlgorithmName.SHA256).CreateSigningRequestPem(),
            name = "MACHINE",
            os = "linux",
            shellVersion = "1.4.0",
            clientInstanceId = Guid.NewGuid(),
        }, ct);
        enrolled.StatusCode.ShouldBe(HttpStatusCode.Created, await enrolled.Content.ReadAsStringAsync(ct));
        var answer = JsonNode.Parse(await enrolled.Content.ReadAsStringAsync(ct))!;
        using var certificate = X509Certificate2.CreateFromPem(answer["certificatePem"]!.GetValue<string>());
        using var withKey = certificate.CopyWithPrivateKey(key);
        return new EnrolledWorkstation(answer["workstationId"]!.GetValue<string>(),
            X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null), desktopPort);
    }

    public void Dispose()
    {
        Desktop.Dispose();
        _certificate.Dispose();
    }
}
