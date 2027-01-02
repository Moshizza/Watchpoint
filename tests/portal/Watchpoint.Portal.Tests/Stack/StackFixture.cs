using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DotNet.Testcontainers.Configurations;
using Shouldly;
using Watchpoint.Licensing.Format;
using Xunit;

namespace Watchpoint.Portal.Tests.Stack;

/// <summary>
/// The images and the <c>compose.yaml</c> that the company uses, with a token in software (SoftHSM), a mail server and the example proxy.
/// One portal is as it is shipped; the other one trusts the key of this test.
/// </summary>
public sealed class StackFixture : IAsyncLifetime
{
    private const string Pin = "123456";
    private static readonly string[] _ports = ["POSTGRES_PORT", "PORTAL_PORT", "TEST_PORTAL_PORT", "MAIL_PORT"];
    private static readonly string _root = SeparationTests.Root();
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("wp-portal-stack-");
    private readonly Dictionary<string, string> _environment = [];
    private readonly (byte[] PublicKey, byte[] PrivateKey) _key = Signatures.NewKeyPair();
    private PortalHarness? _portal;
    private PortalHarness? _shipped;
    private string _answerKey = "";
    private bool _started;

    public int WebPort { get; } = FreePort();

    internal ProductReaderOfTest Product => new(_key.PublicKey);

    /// <summary>The answer to a check-in as a site reads it.</summary>
    internal CheckInAnswer Answer(string body) => PortalHarness.Read(body, _answerKey).Value;

    /// <summary>The portal that trusts the test's key, through the proxy. Its clock is the real one.</summary>
    internal PortalHarness Portal => Now(_portal!);

    /// <summary>The portal as it is shipped.</summary>
    internal PortalHarness Shipped => Now(_shipped!);

    public async ValueTask InitializeAsync()
    {
        if (TestcontainersSettings.OS.DockerEndpointAuthConfig is null || !OperatingSystem.IsLinux() || !File.Exists("/usr/bin/softhsm2-util"))
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("WATCHPOINT_REQUIRE_CONTAINERS") == "1", "Docker or SoftHSM not available");
        }

        var container = Path.Combine(_root, "src", "portal", "container");
        var build = RunAsync(Path.Combine(container, "build.sh"), "test");
        File.Copy(Path.Combine(container, "compose.yaml"), At("compose.yaml"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Stack", "compose.test.yaml"), At("compose.test.yaml"));
        await RunAsync(Path.Combine(container, "prepare.sh"), _folder.FullName);
        await PrepareTokenAsync();
        using var web = Certificate("licensing.example.com", "web");
        using var mail = Certificate("mailpit", "mail");
        await File.WriteAllTextAsync(At("portal.env"), $"""
            Portal__PublicUrl={PortalHarness.Address}
            Portal__Signer__KeyId={SignerHarness.KeyId}
            Portal__CheckIn__KeyId={PortalHarness.AnswerKeyId}
            Portal__Mail__Host=mailpit
            Portal__Mail__Port=1025
            Portal__Mail__From=licensing@example.com
            SSL_CERT_FILE=/run/certificates/mail.crt
            """);
        await File.WriteAllTextAsync(At("signer.env"), """
            Signer__Pkcs11__Library=/opt/pkcs11/libsofthsm2.so
            Signer__Pkcs11__TokenLabel=watchpoint
            SOFTHSM2_CONF=/opt/pkcs11/softhsm2.conf
            """);
        var ports = _ports.ToDictionary(name => name, _ => FreePort());
        foreach (var (name, port) in ports)
        {
            _environment[name] = $"{port}";
        }

        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        _environment["TAG"] = "test";
        _environment["TOKEN_LIBRARY_FOLDER"] = "./token";
        _environment["TEST_PUBLIC_KEY"] = Convert.ToBase64String(_key.PublicKey);
        _environment["TEST_HOST_FOLDER"] = Path.Combine(_root, "tests", "portal", "Watchpoint.Portal.TestHost", "bin", configuration, "net10.0");
        var nginx = await File.ReadAllTextAsync(Path.Combine(container, "nginx.example.conf"));
        nginx.ShouldContain("listen 443 ssl;");
        nginx.ShouldContain("http://127.0.0.1:8080;");
        await File.WriteAllTextAsync(At("nginx.conf"), nginx
            .Replace("listen 443 ssl;", $"listen 127.0.0.1:{WebPort} ssl;", StringComparison.Ordinal)
            .Replace("http://127.0.0.1:8080;", $"http://127.0.0.1:{ports["TEST_PORTAL_PORT"]};", StringComparison.Ordinal));
        await build;
        _started = true;
        _answerKey = (await ComposeAsync("run --rm --no-deps -T portal answer-key")).Trim(); // As the operator asks for it.
        _environment["TEST_ANSWER_KEY"] = _answerKey;
        await ComposeAsync("up --detach --wait --wait-timeout 120");

        string Database(string file) => File.ReadAllText(At($"secrets/{file}")).Replace("Host=postgres", $"Host=127.0.0.1;Port={ports["POSTGRES_PORT"]}", StringComparison.Ordinal);
        var fingerprint = web.GetCertHashString(HashAlgorithmName.SHA256);
        _portal = PortalHarness.Outside(Database("owner-connection"), Database("portal-connection"), () =>
        {
            var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = (_, ct) => ConnectAsync(WebPort, ct) };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, _) => server!.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;
            return handler;
        });
        _shipped = PortalHarness.Outside(Database("owner-connection"), Database("portal-connection"), () => new BehindProxy(ports["PORTAL_PORT"]));
    }

    /// <summary>Runs docker compose in the folder of this stack, as the operator does.</summary>
    public Task<string> ComposeAsync(string arguments) => BashAsync($"docker compose --file compose.yaml --file compose.test.yaml {arguments}");

    public Task<string> BashAsync(string command) => RunAsync("bash", "-c", "set -euo pipefail; " + command);

    /// <summary>Runs the tests of the pages (src/portal/ui/browser) in a real browser against this stack, with a request file to upload and the sessions of a reviewer and of a seller who administers too; gives what the browser downloaded too.</summary>
    public async Task<(string Output, string Licence)> BrowserAsync(string email, string password, string request, string reviewer, string seller)
    {
        var files = _folder.CreateSubdirectory("browser").FullName;
        await File.WriteAllTextAsync(Path.Combine(files, "request.wprq"), request, PortalHarness.Ct);
        _environment["PORTAL_FILES"] = files;
        _environment["PORTAL_REVIEWER"] = reviewer;
        _environment["PORTAL_SELLER"] = seller;
        _environment["PORTAL_ADDRESS"] = PortalHarness.Address;
        _environment["PORTAL_BROWSER_PORT"] = $"{WebPort}";
        _environment["PORTAL_EMAIL"] = email;
        _environment["PORTAL_PASSWORD"] = password;
        var output = await BashAsync($"cd '{Path.Combine(_root, "src", "portal", "ui")}' && pnpm exec playwright test --config browser/playwright.config.ts 2>&1");
        return (output, await File.ReadAllTextAsync(Path.Combine(files, "licence.wplic"), PortalHarness.Ct));
    }

    /// <summary>The text of the first e-mail to an address.</summary>
    public async Task<string> MailAsync(string address)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_environment["MAIL_PORT"]}/api/v1/") };
        for (var i = 0; i < 100; i++)
        {
            var found = await http.GetFromJsonAsync<JsonElement>($"search?query=to:{address}", PortalHarness.Ct);
            if (found.GetProperty("messages").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first)
            {
                return (await http.GetFromJsonAsync<JsonElement>($"message/{first.GetProperty("ID").GetString()}", PortalHarness.Ct)).GetProperty("Text").GetString()!;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, PortalHarness.Ct);
        }

        throw new InvalidOperationException("No e-mail came.");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var portal in new[] { _portal, _shipped }.OfType<PortalHarness>())
        {
            await portal.DisposeAsync();
        }

        if (_started)
        {
            await ComposeAsync("down --volumes --timeout 2");
        }

        // The signer wrote into the token's folder as another user.
        await BashAsync("docker run --rm --volume \"$PWD:/stack\" --entrypoint sh nginx:1.28-alpine-slim@sha256:b33eedfdf089be1f83759ced27b4deec5b6f1b6fc2a6819ebce0ae351a4406e5 -c 'rm -rf /stack/tokens /stack/zap'");
        _folder.Delete(recursive: true);
    }

    private static PortalHarness Now(PortalHarness portal)
    {
        var now = TimeProvider.System.GetUtcNow();
        if (now > portal.Time.GetUtcNow())
        {
            portal.Time.SetUtcNow(now);
        }

        return portal;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// A free port that nobody gets by chance, for a program that takes it only after a while: it is below the range from which the system gives
    /// ports to connections and to <see cref="FreePort"/>.
    /// </summary>
    public static int LastingPort()
    {
        const int Lowest = 10_000;
        var given = int.Parse(File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0], CultureInfo.InvariantCulture);
        while (true)
        {
            var port = RandomNumberGenerator.GetInt32(Lowest, given);
            using var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
                return port;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                // Taken: another one.
            }
        }
    }

    private static async ValueTask<Stream> ConnectAsync(int port, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, port, ct);
        return new NetworkStream(socket, ownsSocket: true);
    }

    private string At(string name) => Path.Combine(_folder.FullName, name);

    // The token as a person prepares it with the maker's tool.
    private async Task PrepareTokenAsync()
    {
        Directory.CreateDirectory(At("token"));
        Directory.CreateDirectory(At("tokens"));
        File.Copy("/usr/lib/softhsm/libsofthsm2.so", At("token/libsofthsm2.so"));
        await File.WriteAllTextAsync(At("token/softhsm2.conf"), "directories.tokendir = /tokens\n");
        await File.WriteAllTextAsync(At("here.conf"), $"directories.tokendir = {At("tokens")}\n");
        byte[] pkcs8 = [0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20, .. _key.PrivateKey];
        await File.WriteAllTextAsync(At("key.pem"), new string(PemEncoding.Write("PRIVATE KEY", pkcs8)));
        await BashAsync($"""
            export SOFTHSM2_CONF=here.conf
            softhsm2-util --init-token --free --label watchpoint --so-pin 12345678 --pin {Pin}
            softhsm2-util --import key.pem --token watchpoint --label {SignerHarness.KeyId} --id 01 --pin {Pin}
            rm key.pem
            chmod -R a+rwX tokens
            printf '%s\n' {Pin} > secrets/token-pin
            """);
    }

    private X509Certificate2 Certificate(string host, string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        var now = TimeProvider.System.GetUtcNow();
        var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        File.WriteAllText(At($"{name}.crt"), certificate.ExportCertificatePem());
        File.WriteAllText(At($"{name}.key"), key.ExportPkcs8PrivateKeyPem());
        return certificate;
    }

    private async Task<string> RunAsync(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = _folder.FullName, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in _environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        var (output, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, $"{Path.GetFileName(program)} {string.Join(' ', arguments)}\n{await output}\n{await errors}");
        return await output;
    }

    /// <summary>Reads as a product that trusts the test's key.</summary>
    internal sealed class ProductReaderOfTest(byte[] key)
    {
        public LicencePayload Read(string document) => LicenceDocument.Parse(document, new TrustedKeys([new EmbeddedKey(SignerHarness.KeyId, key, null, null)])).Value.Payload;
    }

    // What the proxy does, for the portal without one.
    private sealed class BehindProxy(int port) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Host = request.RequestUri!.Host;
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            request.RequestUri = new UriBuilder(request.RequestUri) { Scheme = "http", Host = "127.0.0.1", Port = port }.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
