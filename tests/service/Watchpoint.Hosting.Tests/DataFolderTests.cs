using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>One data folder belongs to one running service (spec HST §4): real processes, on Linux and Windows. The host waits for a database that is not there.</summary>
public sealed class DataFolderTests : IDisposable
{
    private const string WaitsForDatabase = "Startup task";

    private readonly string _data = Directory.CreateTempSubdirectory("wp-folder-").FullName;
    private readonly List<Node> _nodes = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Config => Path.Combine(_data, "watchpoint.json");

    public void Dispose()
    {
        foreach (var node in _nodes)
        {
            node.Dispose();
        }

        Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public async Task HST_U_089_A_second_service_on_a_folder_ends_at_once_and_changes_nothing()
    {
        WriteConfig();
        using (var held = new DataFolderLock(_data))
        {
            held.TryTake().ShouldBeTrue();
            held.IsProven.ShouldBeTrue();
            var before = Files();

            var second = Start();
            await second.Process.WaitForExitAsync(Ct);

            second.Process.ExitCode.ShouldBe(Host.Program.ExitCodeTemporary, second.Text);
            second.Text.ShouldContain(_data);
            second.Text.ShouldContain("Paths:Data");
            Files().ShouldBe(before, "no id, no log and no folder was made");
        }

        using var next = new DataFolderLock(_data);
        next.TryTake().ShouldBeTrue("the file that stays behind does not hold the folder");
    }

    [Fact]
    public async Task HST_U_090_A_killed_service_leaves_the_folder_to_the_next_one()
    {
        WriteConfig();
        var first = Start();
        await first.RunsAsync(Ct);
        using (var other = new DataFolderLock(_data))
        {
            other.TryTake().ShouldBeFalse("it runs");
        }

        first.Process.Kill();
        await first.Process.WaitForExitAsync(Ct);

        await Start().RunsAsync(Ct);
    }

    [Fact]
    public async Task HST_U_091_Of_services_started_at_once_on_a_new_folder_one_goes_on()
    {
        WriteConfig();
        var nodes = Enumerable.Range(0, 3).Select(_ => Start()).ToList();

        await Eventually.UntilAsync(() => nodes.Count(n => n.Process.HasExited) == 2, TestTimeouts.Container, "two of them stop", ct: Ct);
        await nodes.Single(n => !n.Process.HasExited).RunsAsync(Ct);

        nodes.Where(n => n.Process.HasExited).ShouldAllBe(n => n.Process.ExitCode == Host.Program.ExitCodeTemporary);

        // Not because of an address in use: nothing of them had started.
        nodes.Where(n => n.Process.HasExited).ShouldAllBe(n => n.Text.Contains("One data folder belongs to one service") && !n.Text.Contains(WaitsForDatabase));
        var ids = JsonNode.Parse(File.ReadAllText(Config))!;
        Guid.Parse(ids["Site"]!["Id"]!.GetValue<string>()).ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public void HST_U_092_A_folder_that_cannot_be_used_is_said_with_its_reason()
    {
        // A folder stands where the file belongs: neither system opens it for writing.
        Directory.CreateDirectory(Path.Combine(_data, DataFolderLock.FileName));
        using var folder = new DataFolderLock(_data);
        using var logs = new LogCollector();

        Host.Program.TakeDataFolder(folder, new NodePaths(_data, _data, _data, _data), logs.CreateLogger("Watchpoint.Host")).ShouldBe(Host.Program.ExitCodeConfig);

        logs.Entries.ShouldHaveSingleItem().EventId.ShouldBe(1114);
    }

    private void WriteConfig() => File.WriteAllText(Config, new JsonObject
    {
        ["Node"] = new JsonObject { ["Environment"] = "Development", ["Name"] = "folder" },
        ["Http"] = new JsonObject { ["Urls"] = new JsonArray("http://127.0.0.1:0") },
        ["Management"] = new JsonObject { ["Urls"] = new JsonArray($"http://127.0.0.1:{TestPorts.Free()}") },
        ["Nats"] = new JsonObject { ["Mode"] = "External" },
        ["Database"] = new JsonObject
        {
            ["Databases"] = new JsonObject
            {
                ["default"] = new JsonObject { ["Host"] = "127.0.0.1", ["Port"] = "1", ["Name"] = "none", ["Username"] = "none", ["PasswordDev"] = "none", ["Tls"] = "Disable" },
            },
        },
        ["Paths"] = new JsonObject { ["Data"] = _data, ["Logs"] = Path.Combine(_data, "logs") },
    }.ToJsonString());

    private Node Start()
    {
        var node = new Node(Config);
        _nodes.Add(node);
        return node;
    }

    private Dictionary<string, string> Files() => Directory.EnumerateFileSystemEntries(_data, "*", SearchOption.AllDirectories).ToDictionary(
        p => p,
        p => Path.GetFileName(p) == DataFolderLock.FileName || Directory.Exists(p) ? "" : $"{File.GetLastWriteTimeUtc(p).Ticks} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))}");

    private sealed class Node : IDisposable
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public Node(string config)
        {
            Process = new Process
            {
                StartInfo = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "Watchpoint.Host.dll"), $"--config={config}"])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };

            // A CI runner can be a service itself, and Development does not start as one (spec HST §12).
            Process.StartInfo.Environment.Remove("INVOCATION_ID");
            Process.StartInfo.Environment.Remove("NOTIFY_SOCKET");
            Process.OutputDataReceived += (_, e) => _lines.Enqueue(e.Data ?? "");
            Process.ErrorDataReceived += (_, e) => _lines.Enqueue(e.Data ?? "");
            Process.Start();
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();
        }

        public Process Process { get; }

        public string Text => string.Join('\n', _lines);

        public Task RunsAsync(CancellationToken ct) => Eventually.UntilAsync(
            () => Process.HasExited ? throw new InvalidOperationException("It stopped: " + Text) : Text.Contains(WaitsForDatabase, StringComparison.Ordinal),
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
