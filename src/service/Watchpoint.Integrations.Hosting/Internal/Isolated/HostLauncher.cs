using System.Diagnostics;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>Starts host processes (the real one starts <c>Watchpoint.IntegrationHost</c>; tests run hosts in-process).</summary>
internal interface IHostLauncher
{
    /// <summary>Starts a host that connects to <paramref name="endpoint"/> as <paramref name="hostId"/> with the one-time <paramref name="token"/>.</summary>
    IHostProcess Launch(string hostId, string endpoint, string token);
}

/// <summary>A started host.</summary>
internal interface IHostProcess : IDisposable
{
    /// <summary>Gets a task completing with the exit code when the host exits.</summary>
    Task<int> Exited { get; }

    /// <summary>Gets the last lines the host wrote on stderr.</summary>
    IReadOnlyList<string> StderrTail { get; }

    /// <summary>Kills the host (its whole process tree).</summary>
    void Kill();
}

/// <summary>Runs <c>Watchpoint.IntegrationHost --isolated</c>; the token goes in its environment, never on the command line.</summary>
internal sealed class ProcessHostLauncher(HostingOptions options) : IHostLauncher
{
    public const string TokenVariable = "WATCHPOINT_HOST_TOKEN";

    /// <summary>The folder of the node holding the host program with its own dependencies (IntegrationHost.Deploy.targets).</summary>
    public const string DefaultFolder = "integration-host";

    public IHostProcess Launch(string hostId, string endpoint, string token)
    {
        var start = StartInfo(hostId, endpoint, token);
        var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {start.FileName}.");
        return new HostProcess(process);
    }

    /// <summary>How a host is started (IHO §6.2): its program, <c>--isolated --host-id --endpoint</c>, the token in its environment only.</summary>
    internal ProcessStartInfo StartInfo(string hostId, string endpoint, string token)
    {
        var (fileName, prefix) = ResolveProgram(options.HostProgram);
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var arg in prefix.Concat(["--isolated", "--host-id", hostId, "--endpoint", endpoint]))
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment[TokenVariable] = token;
        return start;
    }

    /// <summary>The program to run and the arguments before the host's own: the apphost, or <c>dotnet &lt;dll&gt;</c>.</summary>
    internal static (string FileName, string[] Prefix) ResolveProgram(string configured)
    {
        var path = configured.Length > 0 ? configured : Path.Combine(AppContext.BaseDirectory, DefaultFolder, OperatingSystem.IsWindows() ? "Watchpoint.IntegrationHost.exe" : "Watchpoint.IntegrationHost");
        if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || (!File.Exists(path) && File.Exists(Path.ChangeExtension(path, ".dll"))))
        {
            var dll = path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? path : Path.ChangeExtension(path, ".dll");
            var dotnet = Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? current : "dotnet";
            return (dotnet, [dll]);
        }

        return (path, []);
    }

    private sealed class HostProcess : IHostProcess
    {
        private const int TailLines = 200;
        private readonly Process _process;
        private readonly Queue<string> _tail = new();
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HostProcess(Process process)
        {
            _process = process;
            process.EnableRaisingEvents = true;
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } line)
                {
                    lock (_tail)
                    {
                        _tail.Enqueue(line);
                        while (_tail.Count > TailLines)
                        {
                            _tail.Dequeue();
                        }
                    }
                }
            };
            process.OutputDataReceived += (_, _) => { };
            process.Exited += (_, _) => _exited.TrySetResult(SafeExitCode(process));
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            if (process.HasExited)
            {
                _exited.TrySetResult(SafeExitCode(process));
            }
        }

        public Task<int> Exited => _exited.Task;

        public IReadOnlyList<string> StderrTail
        {
            get
            {
                lock (_tail)
                {
                    return [.. _tail];
                }
            }
        }

        public void Kill()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }

        public void Dispose() => _process.Dispose();

        private static int SafeExitCode(Process process)
        {
            try
            {
                return process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }
    }
}
