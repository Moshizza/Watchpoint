using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>
/// The real go2rtc (MIT) in the version and with the SHA-256 of <c>deploy/versions.env</c>. CI puts it into the temp folder first
/// (<c>tools/ci/fetch-media.sh</c>, from its cache); its checksum is verified all the same.
/// </summary>
internal static class Go2rtcBinary
{
    private static readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Puts the program into the binaries folder of a node. Without network access the test is skipped locally and fails in CI.</summary>
    public static async Task InstallAsync(string binariesFolder, CancellationToken ct)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("These tests start go2rtc on Linux only.");
            return;
        }

        var pins = (await File.ReadAllLinesAsync(Pins(), ct))
            .Where(l => l.StartsWith("GO2RTC_", StringComparison.Ordinal)).Select(l => l.Split('=', 2)).ToDictionary(l => l[0], l => l[1].Trim());
        var (version, sha256) = (pins["GO2RTC_VERSION"], pins[arm ? "GO2RTC_SHA256_LINUX_ARM64" : "GO2RTC_SHA256_LINUX_AMD64"]);
        var asset = arm ? "go2rtc_linux_arm64" : "go2rtc_linux_amd64";
        var archives = Path.Combine(Path.GetTempPath(), "watchpoint-test-binaries", "media", "archives");
        var cached = Path.Combine(archives, $"go2rtc-{version}-{asset}");
        await _gate.WaitAsync(ct);
        try
        {
            var content = File.Exists(cached) ? await File.ReadAllBytesAsync(cached, ct) : [];
            if (Convert.ToHexStringLower(SHA256.HashData(content)) != sha256)
            {
                content = await DownloadAsync(new Uri($"https://github.com/AlexxIT/go2rtc/releases/download/v{version}/{asset}"), ct);
                Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(content)));
                Directory.CreateDirectory(archives);
                await File.WriteAllBytesAsync(cached, content, ct);
            }
        }
        finally
        {
            _gate.Release();
        }

        // The only writer is cp, which has ended: a program that somebody still writes cannot be started (NatsServerBinary).
        Directory.CreateDirectory(binariesFolder);
        using var install = System.Diagnostics.Process.Start("install", ["-m", "0755", cached, Path.Combine(binariesFolder, "go2rtc")]);
        await install.WaitForExitAsync(ct);
        Assert.Equal(0, install.ExitCode);
    }

    /// <summary>Looked for from here on up: other test projects have this file too.</summary>
    private static string Pins()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (Path.Combine(folder.FullName, "deploy", "versions.env") is var file && File.Exists(file))
            {
                return file;
            }
        }

        throw new InvalidOperationException("deploy/versions.env is not above " + AppContext.BaseDirectory);
    }

    private static async Task<byte[]> DownloadAsync(Uri url, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            return await http.GetByteArrayAsync(url, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && Environment.GetEnvironmentVariable("CI") is null && !ct.IsCancellationRequested)
        {
            Assert.Skip("go2rtc is not there and could not be downloaded: " + ex.Message);
            throw;
        }
    }
}
