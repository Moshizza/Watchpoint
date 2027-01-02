using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DotNet.Testcontainers.Configurations;
using Shouldly;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests.Stack;

/// <summary>The relay as it is run: its image, compose.yaml and the example proxy, prepared as docs/operations/push-relay.md says.</summary>
public sealed class StackTests : IAsyncDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("wp-push-relay-stack-");
    private readonly Dictionary<string, string> _environment = new() { ["TAG"] = "test" };
    private bool _started;

    [Fact]
    public async Task PSH_I_005_The_relay_in_its_container_behind_the_proxy()
    {
        if (TestcontainersSettings.OS.DockerEndpointAuthConfig is null || !OperatingSystem.IsLinux())
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("WATCHPOINT_REQUIRE_CONTAINERS") == "1", "Docker not available");
        }

        var (web, direct) = (FreePort(), FreePort());
        await using var relay = RelayHarness.Outside(() => new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(IPAddress.Loopback, web, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
            SslOptions = { RemoteCertificateValidationCallback = (_, server, _, _) => server!.GetCertHashString(HashAlgorithmName.SHA256) == _environment["FINGERPRINT"] },
        });
        await PrepareAsync(relay, web, direct);
        _started = true;
        await ComposeAsync("up --detach --wait --wait-timeout 120");

        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        (await site.PushAsync(Message(phone), Message("unknown"))).ShouldBe(["error apns.notSetUp", "unknownToken"]);
        (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/push", new byte[(2 * 1024 * 1024) + 1]))).ShouldBe((413, "relay.too_long"), "the proxy leaves the answer to the relay");
        (await RefusalAsync(new TestSite(relay) { Id = site.Id }.RemoveAsync(phone))).ShouldBe((401, "relay.signature.refused"));

        // The staff's commands, as the page for the operator has them.
        (await ComposeAsync($"run --rm --no-deps -T relay site {site.Id} off")).ShouldContain("off since");
        (await RefusalAsync(site.AddPhoneAnswerAsync(Apple))).ShouldBe((403, "relay.site.disabled"));
        (await ComposeAsync($"run --rm --no-deps -T relay site {site.Id} on")).ShouldContain(": on, 1 phones");

        var log = await ComposeAsync("logs --no-log-prefix relay");
        log.ShouldContain("registered");
        log.ShouldNotContain("Requests come through a proxy", customMessage: "the proxy of compose.yaml is known");
        log.ShouldNotContain(phone);
    }

    public async ValueTask DisposeAsync()
    {
        if (_started)
        {
            await ComposeAsync("down --volumes --timeout 2");
        }

        _folder.Delete(recursive: true);
    }

    private async Task PrepareAsync(RelayHarness relay, int web, int direct)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Directory.Packages.props")))
        {
            root = root.Parent;
        }

        var container = Path.Combine(root.FullName, "src", "pushrelay", "container");
        await RunAsync(Path.Combine(container, "build.sh"), "test");
        await RunAsync(Path.Combine(container, "prepare.sh"), _folder.FullName);
        File.Copy(Path.Combine(container, "compose.yaml"), At("compose.yaml"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Stack", "compose.test.yaml"), At("compose.test.yaml"));
        var settings = await File.ReadAllTextAsync(Path.Combine(container, "relay.example.env"));
        settings.ShouldContain("__push-2027-1=\n");
        await File.WriteAllTextAsync(At("relay.env"), settings.Replace("__push-2027-1=\n", $"__{RelayHarness.PortalKeyId}={relay.PortalKey}\n", StringComparison.Ordinal));
        var nginx = await File.ReadAllTextAsync(Path.Combine(container, "nginx.example.conf"));
        nginx.ShouldContain("listen 443 ssl;");
        nginx.ShouldContain("http://127.0.0.1:8081;");
        await File.WriteAllTextAsync(At("nginx.conf"), nginx
            .Replace("listen 443 ssl;", $"listen 127.0.0.1:{web} ssl;", StringComparison.Ordinal)
            .Replace("http://127.0.0.1:8081;", $"http://127.0.0.1:{direct};", StringComparison.Ordinal));
        _environment["RELAY_PORT"] = $"{direct}";

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = TimeProvider.System.GetUtcNow();
        using var certificate = new CertificateRequest("CN=push.example.com", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        await File.WriteAllTextAsync(At("web.crt"), certificate.ExportCertificatePem());
        await File.WriteAllTextAsync(At("web.key"), key.ExportPkcs8PrivateKeyPem());
        _environment["FINGERPRINT"] = certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string At(string name) => Path.Combine(_folder.FullName, name);

    private Task<string> ComposeAsync(string arguments) => RunAsync("bash", "-c", $"docker compose --file compose.yaml --file compose.test.yaml {arguments}");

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
}
