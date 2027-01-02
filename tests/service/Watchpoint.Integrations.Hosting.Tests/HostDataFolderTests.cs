using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Shouldly;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>One data folder belongs to one remote integration host (spec IHO §8): real processes, on Linux and Windows. No node is needed.</summary>
public sealed class HostDataFolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wp-iho-folder-").FullName;
    private readonly List<Program> _programs = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Data => Path.Combine(_root, "host");

    public void Dispose()
    {
        foreach (var program in _programs)
        {
            program.Dispose();
        }

        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("pair")]
    public async Task IHO_I_021_A_second_host_or_a_pairing_beside_a_running_host_ends_at_once_and_changes_no_file(string verb)
    {
        Pair();
        await Start("run").TriesTheNodeAsync(Ct);
        var before = Files();

        var second = verb == "run" ? Start("run") : Start("pair", "ABCDE-FGHJK-M", $"https://127.0.0.1:{TestPorts.Free()}");
        await second.Process.WaitForExitAsync(Ct).WaitAsync(TestTimeouts.Container, Ct);

        second.Process.ExitCode.ShouldBe(HostExitCodes.FolderInUse, second.Text);
        second.Text.ShouldContain(Data);
        second.Text.ShouldContain("--data");
        Files().ShouldBe(before);
    }

    [Fact]
    public async Task IHO_I_022_A_killed_host_leaves_the_folder_to_the_next_one()
    {
        Pair();
        var first = Start("run");
        await first.TriesTheNodeAsync(Ct);
        first.Process.Kill();
        await first.Process.WaitForExitAsync(Ct);

        await Start("run").TriesTheNodeAsync(Ct);
    }

    [Fact]
    public async Task IHO_I_022_A_start_on_a_folder_that_is_not_paired_makes_nothing()
    {
        var host = Start("run");
        await host.Process.WaitForExitAsync(Ct).WaitAsync(TestTimeouts.Container, Ct);

        host.Process.ExitCode.ShouldBe(HostExitCodes.NotPaired, host.Text);
        Directory.Exists(Data).ShouldBeFalse();
    }

    private void Pair()
    {
        using var pki = new TestPki();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = Guid.CreateVersion7().ToString("D");
        using var certificate = pki.ClientFor(key, id);

        // Nothing listens there: the host goes on trying.
        new RemoteHostStore(Data).Save(
            new RemoteHostConfig(id, [$"https://127.0.0.1:{TestPorts.Free()}"], pki.Ca.ExportCertificatePem(), certificate.ExportCertificatePem()), key);
    }

    private Program Start(params string[] arguments)
    {
        var program = new Program([.. arguments, "--data", Data]);
        _programs.Add(program);
        return program;
    }

    /// <summary>What a second host would replace. The buffer belongs to the running one, which writes in it.</summary>
    private Dictionary<string, string> Files() => Directory.EnumerateFileSystemEntries(Data, "*", SearchOption.AllDirectories)
        .Where(p => !Path.GetFileName(p).StartsWith("buffer.db", StringComparison.Ordinal))
        .ToDictionary(p => p, p => Path.GetFileName(p).StartsWith("host.", StringComparison.Ordinal) ? $"{File.GetLastWriteTimeUtc(p).Ticks} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))}" : "");

    private sealed class Program : IDisposable
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public Program(string[] arguments)
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "integration-host");
            Process = new Process
            {
                StartInfo = new ProcessStartInfo("dotnet", [Path.Combine(folder, "Watchpoint.IntegrationHost.dll"), .. arguments])
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = folder,
                },
            };
            Process.OutputDataReceived += (_, e) => _lines.Enqueue(e.Data ?? "");
            Process.ErrorDataReceived += (_, e) => _lines.Enqueue(e.Data ?? "");
            Process.Start();
            Process.StandardInput.Close();
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();
        }

        public Process Process { get; }

        public string Text => string.Join('\n', _lines);

        public Task TriesTheNodeAsync(CancellationToken ct) => Eventually.UntilAsync(
            () => Process.HasExited ? throw new InvalidOperationException("It stopped: " + Text) : Text.Contains("node addresses", StringComparison.Ordinal),
            TestTimeouts.Container, "the host does not start", ct: ct);

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit();
            }

            Process.Dispose();
        }
    }
}
