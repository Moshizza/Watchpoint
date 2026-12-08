using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>Starts host processes (the real one starts <c>Watchpoint.IntegrationHost</c>; tests run hosts in-process).</summary>
internal interface IHostLauncher
{
    /// <summary>Starts a host that connects to <paramref name="endpoint"/> as <paramref name="hostId"/> with the one-time <paramref name="token"/>.</summary>
    IHostProcess Launch(string hostId, string endpoint, string token, HostStart start);
}

/// <summary>What a host is started with besides its link: its resource limits and build (IHO §6.2, §6.3).</summary>
/// <param name="Limits">The resource limits.</param>
/// <param name="Architecture"><c>any</c>, or <c>x86</c> for the 32-bit build.</param>
internal sealed record HostStart(HostResourceLimits Limits, string Architecture)
{
    /// <summary>Gets the defaults: default limits, the default build.</summary>
    public static HostStart Default { get; } = new(HostResourceLimits.Default, IsolationGroups.AnyArchitecture);
}

/// <summary>A started host.</summary>
internal interface IHostProcess : IDisposable
{
    /// <summary>Gets a task completing with the exit code when the host exits.</summary>
    Task<int> Exited { get; }

    /// <summary>Gets the last lines the host wrote on stderr.</summary>
    IReadOnlyList<string> StderrTail { get; }

    /// <summary>Gets why the host ended when its limiter knows (<c>memoryLimit</c>), once it has exited.</summary>
    string? ExitReason => null;

    /// <summary>Kills the host (its whole process tree).</summary>
    void Kill();
}

/// <summary>Runs <c>Watchpoint.IntegrationHost --isolated</c>; the token goes in its environment, never on the command line.</summary>
internal sealed class ProcessHostLauncher(HostingOptions options, IResourceLimiter? limiter = null, ILogger? logger = null) : IHostLauncher
{
    private readonly IResourceLimiter _limiter = limiter ?? new HeapLimitLimiter();
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public const string TokenVariable = "WATCHPOINT_HOST_TOKEN";

    /// <summary>The folder of the node holding the host program with its own dependencies (IntegrationHost.Deploy.targets).</summary>
    public const string DefaultFolder = "integration-host";

    /// <summary>The folder of the node holding the 32-bit host build (Windows).</summary>
    public const string X86Folder = "integration-host-x86";

    /// <summary>Gets the limiter chosen for this machine.</summary>
    public IResourceLimiter Limiter => _limiter;

    public IHostProcess Launch(string hostId, string endpoint, string token, HostStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var info = StartInfo(hostId, endpoint, token, start);
        _limiter.Prepare(info, start.Limits);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {info.FileName}.");
        try
        {
            _limiter.Apply(process, hostId, start.Limits);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // The host runs, without the limits this time.
            HostingLog.LimitsNotApplied(_logger, hostId, _limiter.Name, ex.Message);
        }

        return new HostProcess(process, tail => _limiter.ExitReason(hostId, tail), () => _limiter.Release(hostId));
    }

    /// <summary>How a host is started (IHO §6.2): its program, <c>--isolated --host-id --endpoint</c>, the token in its environment only.</summary>
    internal ProcessStartInfo StartInfo(string hostId, string endpoint, string token, HostStart? host = null)
    {
        var x86 = string.Equals(host?.Architecture, IsolationGroups.X86, StringComparison.OrdinalIgnoreCase);
        if (x86 && !OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Packages that need the x86 host build run on Windows only.");
        }

        var (fileName, prefix) = x86 ? ResolveProgram(options.HostProgramX86, X86Folder) : ResolveProgram(options.HostProgram);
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
    internal static (string FileName, string[] Prefix) ResolveProgram(string configured, string folder = DefaultFolder)
    {
        var path = configured.Length > 0 ? configured : Path.Combine(AppContext.BaseDirectory, folder, OperatingSystem.IsWindows() ? "Watchpoint.IntegrationHost.exe" : "Watchpoint.IntegrationHost");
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
        private readonly Func<IReadOnlyList<string>, string?> _exitReason;
        private readonly Action _release;

        public HostProcess(Process process, Func<IReadOnlyList<string>, string?> exitReason, Action release)
        {
            _process = process;
            _exitReason = exitReason;
            _release = release;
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

        public string? ExitReason => _exited.Task.IsCompleted ? _exitReason(StderrTail) : null;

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

        public void Dispose()
        {
            _release();
            _process.Dispose();
        }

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
