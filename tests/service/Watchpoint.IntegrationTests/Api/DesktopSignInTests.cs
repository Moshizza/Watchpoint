using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>Workstation enrolment and the desktop certificate sign-in on a real host (spec DSK §11.1, API §7, HST §4.1).</summary>
[Trait("layer", "I")]
[Trait("spec", "API")]
public sealed class DesktopSignInTests(PostgresContainerFixture postgres)
{
    private const string Password = "Dev-Watchpoint-1!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_I_026_Enrol_then_sign_in_with_the_workstation_certificate_on_the_mTLS_port()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(DesktopSignInTests), Ct);
        var port = TestPorts.Free();
        var desktopPort = TestPorts.Free();
        var seed = Path.Combine(Path.GetTempPath(), $"wp-seed-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(seed, """
            { "site": { "name": "Desktop site", "timeZone": "Europe/Paris" }, "locations": [ { "key": "hq", "name": "HQ", "kind": "site" } ], "users": [ { "login": "admin", "password": "Dev-Watchpoint-1!", "administrator": true } ] }
            """, Ct);
        try
        {
            await using var host = await HostProcess.StartWithNatsAsync("desktop-signin", new Dictionary<string, JsonNode>
            {
                ["Database"] = HostProcess.DatabaseSection(db.ConnectionString),
                ["Http"] = new JsonObject
                {
                    ["Urls"] = new JsonArray($"https://127.0.0.1:{port}"),
                    ["DesktopSignIn"] = new JsonObject { ["Port"] = desktopPort },
                },
                ["Dev"] = new JsonObject { ["SeedFile"] = seed },
                ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
            }, Ct);
            using var management = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{host.ManagementPort}/") };
            await ApiNodeFixture.PollAsync(async () =>
            {
                try
                {
                    return (await management.GetAsync("health/ready", Ct)).IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            }, TestTimeouts.Container * 3, "the host is ready", Ct);

            // The main port: no client certificate; it advertises the desktop sign-in port.
            using var trustAll = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var main = new HttpClient(trustAll) { BaseAddress = new Uri($"https://127.0.0.1:{port}/") };
            JsonNode.Parse(await main.GetStringAsync("api/v1/system/info", Ct))!["desktopSignInPort"]!.GetValue<int>().ShouldBe(desktopPort);
            var admin = await SignInAsync(main, "api/v1/auth/sign-in");
            main.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin["accessToken"]!.GetValue<string>());

            // Enrolment: code, then CSR → certificate.
            using var codeResponse = await main.PostAsJsonAsync("api/v1/workstations/enrolment-codes", new { name = "Wall 1" }, Ct);
            codeResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
            var code = JsonNode.Parse(await codeResponse.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var enrolled = await main.PostAsJsonAsync("api/v1/workstations/enroll", new
            {
                code = code.Replace("-", "", StringComparison.Ordinal),
                csr = new CertificateRequest("CN=WALL-1", key, HashAlgorithmName.SHA256).CreateSigningRequestPem(),
                name = "WALL-1",
                os = "linux",
                shellVersion = "1.4.0",
                clientInstanceId = Guid.NewGuid(),
            }, Ct);
            enrolled.StatusCode.ShouldBe(HttpStatusCode.Created, await enrolled.Content.ReadAsStringAsync(Ct));
            var answer = JsonNode.Parse(await enrolled.Content.ReadAsStringAsync(Ct))!;
            var workstationId = answer["workstationId"]!.GetValue<string>();
            using var certificate = X509Certificate2.CreateFromPem(answer["certificatePem"]!.GetValue<string>());
            using var withKey = certificate.CopyWithPrivateKey(key);
            using var clientCertificate = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);

            // The mTLS port with the certificate: a verified desktop session of that workstation.
            using var mtls = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, ClientCertificateOptions = ClientCertificateOption.Manual };
            mtls.ClientCertificates.Add(clientCertificate);
            using var desktop = new HttpClient(mtls) { BaseAddress = new Uri($"https://127.0.0.1:{desktopPort}/") };
            var signed = await SignInAsync(desktop, "api/v1/auth/desktop/sign-in");
            var claims = Claims(signed["accessToken"]!.GetValue<string>());
            claims["wkv"]!.GetValue<bool>().ShouldBeTrue();
            claims["wks"]!.GetValue<string>().ShouldBe(workstationId);
            claims["ck"]!.GetValue<string>().ShouldBe("desktop");

            // Nothing else is served there, and the path does not exist on the main port.
            (await desktop.GetAsync("api/v1/system/info", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await main.PostAsJsonAsync("api/v1/auth/desktop/sign-in", Body(), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

            // Without a certificate the handshake itself fails on the mTLS port.
            using var bare = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
            {
                BaseAddress = new Uri($"https://127.0.0.1:{desktopPort}/"),
            };
            await Should.ThrowAsync<HttpRequestException>(() => bare.PostAsJsonAsync("api/v1/auth/desktop/sign-in", Body(), Ct));

            // The list shows it; once revoked, its certificate is refused.
            var listed = JsonNode.Parse(await main.GetStringAsync("api/v1/workstations", Ct))!.AsArray().ShouldHaveSingleItem()!;
            listed["name"]!.GetValue<string>().ShouldBe("Wall 1");
            listed["enrolledBy"]!.GetValue<string>().ShouldBe("admin");
            listed["lastSeenAt"].ShouldNotBeNull();
            (await main.PostAsync($"api/v1/workstations/{workstationId}/revoke", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            using var refused = await desktop.PostAsJsonAsync("api/v1/auth/desktop/sign-in", Body(), Ct);
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>().ShouldBe("identity.signin.workstation_certificate_invalid");
        }
        finally
        {
            File.Delete(seed);
        }
    }

    private static object Body() => new { login = "admin", password = Password, clientKind = "desktop", clientInstanceId = "desktop-" + Guid.NewGuid().ToString("N") };

    private static async Task<JsonNode> SignInAsync(HttpClient client, string path)
    {
        using var response = await client.PostAsJsonAsync(path, Body(), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    private static JsonNode Claims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
        return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)))!;
    }
}
