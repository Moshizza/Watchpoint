using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Host.Nats;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>
/// The supervisor with real processes (spec HST §7.3, §7.4): the pinned nats-server binary and, on Linux, shell
/// children. No container is needed. Waits are bounded polls or signals, never fixed sleeps.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "HST")]
[Collection(SerialHostProcesses.Name)]
public sealed class SupervisorIntegrationTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HST_I_005_Bundled_NATS_starts_and_restarts()
    {
        var data = HostProcess.NewDataDirectory("i005");
        var logs = new LogCollector();
        using var loggerFactory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        try
        {
            await NatsServerBinary.InstallAsync(Path.Combine(data, "bin"), Ct);
            var settings = new NodeSettings { Node = { Id = Guid.CreateVersion7() }, Nats = { Port = TestPorts.Free() } };
            var paths = new NodePaths(data, Path.Combine(data, "logs"), Path.Combine(data, "integrations"), Path.Combine(data, "bin"));
            var factory = new NatsProcessSpecFactory(settings, paths);
            (await factory.ReadVersionAsync(TimeProvider.System, Ct)).ShouldBe(Version.Parse(NatsServerBinary.Version));

            await using var supervisor = new Supervisor(new SupervisorOptions { RunDirectory = Path.Combine(data, "run") }, loggerFactory);
            var handle = await supervisor.StartAsync(factory.Create(), Ct).WaitAsync(_limit, Ct);
            handle.State.ShouldBe(SupervisedProcessState.Running);
            var firstPid = handle.Pid.ShouldNotBeNull();
            var pidFile = Path.Combine(data, "run", "nats.pid");
            (await File.ReadAllLinesAsync(pidFile, Ct))[0].ShouldBe(firstPid.ToString(CultureInfo.InvariantCulture));

            // Ready means a client can connect with the token and use JetStream; without the token it cannot.
            var endpoint = factory.Endpoint();
            await NatsClientCheck.WaitUntilUsableAsync(endpoint, _limit, TimeProvider.System, Ct);
            await Should.ThrowAsync<Exception>(() => NatsClientCheck.ConnectOnceAsync(endpoint with { Token = "wrong" }, Ct));

            // One long-lived connection, as the pipeline will hold.
            await using var connection = new NatsConnection(NatsOpts.Default with
            {
                Url = endpoint.Url,
                AuthOpts = new NatsAuthOpts { Username = endpoint.User, Password = endpoint.Token },
                ReconnectWaitMin = TimeSpan.FromMilliseconds(100),
                ReconnectWaitMax = TimeSpan.FromMilliseconds(500),
            });
            var js = new NatsJSContext(connection);
            await js.CreateStreamAsync(new StreamConfig("I005", ["i005.>"]), Ct);
            await PublishOnceAsync(js, "i005.a", "before");

            // Kill the server: the supervisor restarts it (back-off 1 s ± 20 %).
            var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handle.StateChanged += (_, state) =>
            {
                if (state == SupervisedProcessState.Running)
                {
                    restarted.TrySetResult();
                }
            };
            using (var server = Process.GetProcessById(firstPid))
            {
                server.Kill();
            }

            await restarted.Task.WaitAsync(_limit, Ct);
            handle.RestartCount.ShouldBe(1);
            var secondPid = handle.Pid.ShouldNotBeNull();
            secondPid.ShouldNotBe(firstPid);
            logs.WithEventId(1151).ShouldHaveSingleItem().Properties["Name"].ShouldBe("nats");
            logs.WithEventId(1150).Count().ShouldBe(2);

            // The same connection recovers, and the acknowledged message survived the kill.
            await PublishOnceAsync(js, "i005.a", "after");
            var stream = await js.GetStreamAsync("I005", cancellationToken: Ct);
            stream.Info.State.Messages.ShouldBe(2L);

            // Shutdown: graceful, nothing left behind.
            await supervisor.StopAllAsync(Ct).WaitAsync(_limit, Ct);
            handle.State.ShouldBe(SupervisedProcessState.Stopped);
            handle.LastExitReason.ShouldBe("stopped");
            IsRunning(secondPid).ShouldBeFalse();
            File.Exists(pidFile).ShouldBeFalse();
            supervisor.Processes.ShouldBeEmpty();

            // The server's output went to the structured log, and the token did not.
            var output = logs.Entries.Where(e => e.Category == NatsProcessSpecFactory.LogCategory).ToList();
            output.ShouldContain(e => e.RenderedMessage.Contains("Server is ready", StringComparison.Ordinal));
            output.ShouldAllBe(e => e.Level == LogLevel.Information && (string?)e.Properties["Child"] == "nats");
            logs.Entries.ShouldAllBe(e => !e.RenderedMessage.Contains(endpoint.Token!, StringComparison.Ordinal));
            if (!OperatingSystem.IsWindows())
            {
                // SIGTERM reached the server: it shut down by itself within the grace period. On the Windows CI
                // runner the process has no console window, CTRL_BREAK cannot be delivered and the server is
                // killed at once (spec HST §7.3; measured in CI on 2026-11-14).
                output.ShouldContain(e => e.RenderedMessage.Contains("Initiating Shutdown", StringComparison.Ordinal));
            }
        }
        finally
        {
            TryDelete(data);
        }
    }

    [Fact]
    public async Task HST_I_006_Children_die_with_the_host()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows only: the Job Object kills the children with the host. Linux: see HST-I-007.");
        }

        var data = HostProcess.NewDataDirectory("i006");
        try
        {
            await NatsServerBinary.InstallAsync(Path.Combine(data, "bin"), Ct);
            var natsPort = TestPorts.Free();
            await using var host = HostProcess.Start("i006", BundledSections(natsPort), dataDirectory: data);
            var natsPid = await WaitForBundledNatsAsync(host, natsPort);

            await host.KillHostOnlyAsync(Ct);

            await Eventually.UntilAsync(() => !IsRunning(natsPid), TimeSpan.FromSeconds(5), "nats-server is gone within 5 s of the host's death", ct: Ct);
        }
        finally
        {
            TryDelete(data);
        }
    }

    [Fact]
    public async Task HST_I_007_Leftover_cleanup()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Linux only: on Windows the Job Object leaves nothing behind (HST-I-006).");
        }

        var data = HostProcess.NewDataDirectory("i007");
        List<FileStream> pipes = [];
        try
        {
            await NatsServerBinary.InstallAsync(Path.Combine(data, "bin"), Ct);
            var natsPort = TestPorts.Free();
            var pidFile = Path.Combine(data, "run", "nats.pid");
            int leftover;
            await using (var crashed = HostProcess.Start("i007", BundledSections(natsPort), dataDirectory: data))
            {
                leftover = await WaitForBundledNatsAsync(crashed, natsPort);

                // The port accepts before nats-server writes its last start-up lines. Once the host is dead nobody reads the
                // server's output, and its next write kills it (SIGPIPE): it would be gone before the next start could
                // kill it, and 1154 never logged (CI flake, T0.20d). Kill the host only after the server's last start-up line.
                await Eventually.UntilAsync(
                    () => ReadHostLog(data).Any(l => l["Properties"]?["EventId"]?["Id"]?.GetValue<int>() == 1156
                        && l["Properties"]?["Line"]?.GetValue<string>().Contains("Server is ready", StringComparison.Ordinal) == true),
                    _limit,
                    "nats-server has written its last start-up line",
                    ct: Ct);

                // Even so, the leftover still died in CI within a second of the host's death, before the next start could
                // kill it (T0.20e): any later line kills it. Hold its stdout and stderr pipes open from here (opening
                // /proc/<pid>/fd/<n> of a pipe gives another end of that pipe) so its writes have a reader and only the
                // janitor ends it. (Stopping it instead does not work: the host's death orphans its process group, and the
                // kernel then sends a stopped group SIGHUP and SIGCONT, after which nats-server logs its reload and dies.)
                pipes = [OpenPipe(leftover, 1), OpenPipe(leftover, 2)];

                // The host dies without any chance to stop its child: the server and its pid file stay behind.
                await crashed.KillHostOnlyAsync(Ct);
            }

            IsRunning(leftover).ShouldBeTrue("the stale pid file must point to a running nats-server");
            (await File.ReadAllLinesAsync(pidFile, Ct))[0].ShouldBe(leftover.ToString(CultureInfo.InvariantCulture));

            // The next start kills it (it holds the port and the store) and starts a fresh server.
            await using var next = HostProcess.Start("i007", BundledSections(natsPort), dataDirectory: data);
            await Eventually.UntilAsync(() => !IsRunning(leftover), _limit, "the leftover nats-server is killed at start", ct: Ct);
            var fresh = await WaitForBundledNatsAsync(next, natsPort, differentFrom: leftover);
            fresh.ShouldNotBe(leftover);

            JsonNode? killedLog;
            try
            {
                killedLog = await Eventually.UntilAsync(
                    () => ReadHostLog(data).FirstOrDefault(l => l["Properties"]?["EventId"]?["Id"]?.GetValue<int>() == 1154),
                    _limit,
                    "event 1154 is logged",
                    ct: Ct);
            }
            catch (Watchpoint.Testing.TestAssertionException ex)
            {
                // Flaky in CI only (T0.20d): 1154 is logged only when the janitor kills the leftover itself. Show what the
                // supervisor logged (1150–1159) so a failure tells whether the leftover was already gone at cleanup.
                var supervision = ReadHostLog(data)
                    .Where(l => l["Properties"]?["EventId"]?["Id"]?.GetValue<int>() is >= 1150 and <= 1159 and not 1156)
                    .Select(l => l.ToJsonString());
                throw new Watchpoint.Testing.TestAssertionException($"{ex.Message} Leftover {leftover}. Supervision events: {string.Join(" | ", supervision)}");
            }

            killedLog["Level"]!.GetValue<string>().ShouldBe("Warning");
            killedLog["Properties"]!["Pid"]!.GetValue<int>().ShouldBe(leftover);
            killedLog["Properties"]!["Name"]!.GetValue<string>().ShouldBe("nats");
        }
        finally
        {
            foreach (var pipe in pipes)
            {
                await pipe.DisposeAsync();
            }

            TryDelete(data);
        }
    }

    /// <summary>The open descriptors of a process and what they are, such as <c>3 -> pipe:[4711]</c>.</summary>
    private static string[] Descriptors(int pid) =>
        [.. new DirectoryInfo($"/proc/{pid}/fd").EnumerateFileSystemInfos().Select(d => $"{d.Name} -> {d.LinkTarget}").Order(StringComparer.Ordinal)];

    [Fact]
    public async Task HST_I_009_Real_child_process_on_Linux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Linux only: process group, signals and /proc.");
        }

        var data = HostProcess.NewDataDirectory("i009");
        var logs = new LogCollector();
        using var loggerFactory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        try
        {
            await using var supervisor = new Supervisor(new SupervisorOptions { RunDirectory = Path.Combine(data, "run") }, loggerFactory);

            // The child inherits nothing but stdin, stdout and stderr, even a descriptor that is inheritable when
            // it is started (another thread starting a process has such descriptors for a moment; a child holding
            // one would keep the reader of that pipe waiting for as long as it lives).
            using (var inheritable = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In, HandleInheritability.Inheritable))
            {
                var quiet = await supervisor.StartAsync(
                    new ProcessSpec { Name = "quiet", Executable = "/bin/sleep", Arguments = ["600"] }, Ct).WaitAsync(_limit, Ct);

                // While it starts, the dynamic loader has its libraries open for a moment; an inherited descriptor stays as long as the child lives.
                string[] open = [];
                try
                {
                    await Eventually.UntilAsync(() => (open = Descriptors(quiet.Pid!.Value)) is [_, _, _] && open.All(d => d[0] is '0' or '1' or '2'), _limit, ct: Ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new Watchpoint.Testing.TestAssertionException($"The child has more than stdin, stdout and stderr: {string.Join(", ", open)}");
                }

                await quiet.StopAsync(Ct).WaitAsync(_limit, Ct);
            }

            // A chatty child: 20,000 lines are read to the last one (the readiness line comes after them) although
            // only 1,024 may wait for the logger; what is not logged is counted.
            var chatty = await supervisor.StartAsync(
                new ProcessSpec
                {
                    Name = "chatty",
                    Executable = "/bin/sh",
                    Arguments = ["-c", "i=0; while [ $i -lt 20000 ]; do echo \"line $i\"; i=$((i+1)); done; echo ready; exec sleep 600"],
                    Readiness = new ReadinessProbe.StdoutLine("ready", _limit),
                    LogCategory = "Test.Chatty",
                },
                Ct).WaitAsync(_limit, Ct);
            chatty.State.ShouldBe(SupervisedProcessState.Running);
            await chatty.StopAsync(Ct).WaitAsync(_limit, Ct);
            var logged = logs.Entries.Count(e => e.Category == "Test.Chatty");
            var dropped = logs.WithEventId(1155).Sum(e => (long)e.Properties["Dropped"]!);
            (logged + dropped).ShouldBe(20001);

            // A child that ignores SIGTERM and has a descendant: stopping it needs the kill of the whole process group.
            const string Script =
                "trap '' TERM; echo \"env=$WP_TEST\"; pwd; sleep 600 & echo \"descendant=$!\"; echo oops >&2; echo ready; wait";
            var spec = new ProcessSpec
            {
                Name = "shell",
                Executable = "/bin/sh",
                Arguments = ["-c", Script],
                Environment = new Dictionary<string, string> { ["WP_TEST"] = "from-spec" },
                WorkingDirectory = data,
                Readiness = new ReadinessProbe.StdoutLine("ready", _limit),
                StopGracePeriod = TimeSpan.FromMilliseconds(300),
                LogCategory = "Test.Shell",
            };
            var handle = await supervisor.StartAsync(spec, Ct).WaitAsync(_limit, Ct);
            handle.State.ShouldBe(SupervisedProcessState.Running);
            var pid = handle.Pid.ShouldNotBeNull();

            // The child leads its own process group (the host's Ctrl+C does not reach it).
            ProcessGroup(pid).ShouldBe(pid);
            ProcessGroup(pid).ShouldNotBe(ProcessGroup(Environment.ProcessId));

            IEnumerable<CapturedLog> Output() => logs.Entries.Where(e => e.Category == "Test.Shell");
            var descendantLine = await Eventually.UntilAsync(
                () => Output().Select(e => (string)e.Properties["Line"]!).FirstOrDefault(l => l.StartsWith("descendant=", StringComparison.Ordinal)),
                _limit,
                ct: Ct);
            var descendant = int.Parse(descendantLine["descendant=".Length..], CultureInfo.InvariantCulture);
            IsRunning(descendant).ShouldBeTrue();

            var stopwatch = Stopwatch.StartNew();
            await handle.StopAsync(Ct).WaitAsync(_limit, Ct);

            // Killed after the grace period, descendant included; environment, working directory and stderr arrived.
            stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
            IsRunning(pid).ShouldBeFalse();
            await Eventually.UntilAsync(() => !IsRunning(descendant), _limit, "the descendant died with the process group", ct: Ct);
            var lines = Output().ToList();
            lines.ShouldContain(e => (string?)e.Properties["Line"] == "env=from-spec" && e.Level == LogLevel.Information);
            lines.ShouldContain(e => (string?)e.Properties["Line"] == data && e.Level == LogLevel.Information);
            lines.ShouldContain(e => (string?)e.Properties["Line"] == "oops" && e.Level == LogLevel.Warning);

            // The exit code of a failing child is reported.
            var failing = await supervisor.StartAsync(
                new ProcessSpec
                {
                    Name = "failing",
                    Executable = "/bin/sh",
                    Arguments = ["-c", "exit 7"],
                    Restart = RestartPolicy.Default with { MaxRestartsInWindow = 0 },
                },
                Ct).WaitAsync(_limit, Ct);
            await Eventually.UntilAsync(() => failing.State == SupervisedProcessState.Failed, _limit, ct: Ct);
            failing.LastExitReason.ShouldNotBeNull().ShouldStartWith("exited with code 7");
        }
        finally
        {
            TryDelete(data);
        }
    }

    private static Dictionary<string, JsonNode> BundledSections(int natsPort) => new()
    {
        // Nothing listens on the database port: the host starts NATS (Infrastructure, before the database wait)
        // and then waits for the database, which is all these tests need. No container involved.
        ["Database"] = HostProcess.DatabaseSection(
            $"Host=127.0.0.1;Port={TestPorts.Free()};Database=wp;Username=wp;Password=wp", startupWait: "PT2M"),
        ["Nats"] = new JsonObject { ["Mode"] = "Bundled", ["Port"] = natsPort },
    };

    /// <summary>Waits until the host's nats-server accepts connections; returns its pid from the pid file.</summary>
    private static async Task<int> WaitForBundledNatsAsync(HostProcess host, int natsPort, int? differentFrom = null)
    {
        var pidFile = Path.Combine(host.DataDirectory, "run", "nats.pid");
        var pid = 0;
        await Eventually.UntilAsync(
            () =>
            {
                host.HasExited.ShouldBeFalse(host.StoppedDescription());
                return TryReadPid(pidFile, out pid) && pid != differentFrom && IsRunning(pid) && CanConnect(natsPort);
            },
            _limit,
            "the bundled nats-server is started by the host",
            TimeSpan.FromMilliseconds(100),
            Ct);
        return pid;
    }

    /// <summary>
    /// Publishes <paramref name="data"/> until JetStream acknowledges it, storing it exactly once. Each publish
    /// carries a message id: a request the server stored after the client gave up on its acknowledgement (a server
    /// slow after the restart) makes the retry a duplicate, which JetStream drops and acknowledges as such.
    /// Without the id, the retries of the client and of this loop each store a copy (the HST-I-005 flake).
    /// </summary>
    private static async Task PublishOnceAsync(NatsJSContext js, string subject, string data)
    {
        var opts = new NatsJSPubOpts { MsgId = subject + "/" + data };
        var started = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var ack = await js.PublishAsync(subject, data, opts: opts, cancellationToken: Ct);
                if (ack.Error is null)
                {
                    // Stored now, or stored by an earlier attempt whose acknowledgement was lost (Duplicate).
                    return;
                }

                ack.EnsureSuccess();
            }
            catch (Exception ex) when (ex is NatsException && started.Elapsed < _limit)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
            }
        }
    }

    private static bool TryReadPid(string pidFile, out int pid)
    {
        pid = 0;
        try
        {
            return File.Exists(pidFile) && int.TryParse(File.ReadLines(pidFile).FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A read end of the pipe a process writes to through file descriptor <paramref name="fd"/> (Linux).</summary>
    private static FileStream OpenPipe(int pid, int fd) =>
        new(FormattableString.Invariant($"/proc/{pid}/fd/{fd}"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);

    private static bool CanConnect(int port)
    {
        try
        {
            using var client = new TcpClient();
            client.Connect("127.0.0.1", port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Whether a process exists and is not a zombie waiting to be reaped.</summary>
    private static bool IsRunning(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                return stat[(stat.LastIndexOf(')') + 2)..][0] is not ('Z' or 'X');
            }
            catch (IOException)
            {
                return false;
            }
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static int ProcessGroup(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[2], CultureInfo.InvariantCulture);
    }

    /// <summary>The host's JSON log lines (the file is still open in the host).</summary>
    private static List<JsonNode> ReadHostLog(string data)
    {
        var lines = new List<JsonNode>();
        var folder = Path.Combine(data, "logs");
        if (!Directory.Exists(folder))
        {
            return lines;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "watchpoint-*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    if (JsonNode.Parse(line) is { } node)
                    {
                        lines.Add(node);
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    // A line still being written.
                }
            }
        }

        return lines;
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Files may still be held for a moment; the temp folder is cleaned by the OS.
        }
    }
}
