using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>Applies the resource limits of isolated hosts (IHO §6.3).</summary>
internal interface IResourceLimiter
{
    /// <summary>Gets the name shown in the host's details and logs.</summary>
    string Name { get; }

    /// <summary>The capability probe: whether this limiter works on this machine.</summary>
    bool Probe();

    /// <summary>Prepares the start of a host (environment) before it is started.</summary>
    void Prepare(ProcessStartInfo start, HostResourceLimits limits);

    /// <summary>Puts a started host under its limits.</summary>
    void Apply(Process process, string hostId, HostResourceLimits limits);

    /// <summary><c>memoryLimit</c> when the host ended because it went over its memory limit; otherwise <see langword="null"/>.</summary>
    string? ExitReason(string hostId, IReadOnlyList<string> stderrTail);

    /// <summary>Releases what the limiter keeps for an exited host.</summary>
    void Release(string hostId);
}

/// <summary>Chooses the limiter of the machine by capability probe (IHO §6.3).</summary>
internal static class ResourceLimiters
{
    /// <summary>The exit reason of a host that went over its memory limit.</summary>
    public const string MemoryLimit = "memoryLimit";

    /// <summary>The limiters to try, preferred first: Job Object on Windows, cgroup v2 on Linux; the managed heap limit last.</summary>
    public static IReadOnlyList<IResourceLimiter> ForPlatform(HostingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (OperatingSystem.IsWindows())
        {
            return [new JobObjectLimiter(), new HeapLimitLimiter()];
        }

        return OperatingSystem.IsLinux() ? [new CgroupV2Limiter(options.CgroupRoot.Length > 0 ? options.CgroupRoot : CgroupV2Limiter.OwnCgroup()), new HeapLimitLimiter()] : [new HeapLimitLimiter()];
    }

    /// <summary>The first limiter whose probe succeeds; falling back past the preferred one is logged (event 1955).</summary>
    public static IResourceLimiter Select(IReadOnlyList<IResourceLimiter> candidates, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        foreach (var candidate in candidates)
        {
            bool available;
            try
            {
                available = candidate.Probe();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                available = false;
            }

            if (available)
            {
                if (!ReferenceEquals(candidate, candidates[0]))
                {
                    HostingLog.LimiterFallback(logger, candidates[0].Name, candidate.Name);
                }

                return candidate;
            }
        }

        HostingLog.LimiterFallback(logger, candidates.Count > 0 ? candidates[0].Name : "none", "none");
        return new HeapLimitLimiter();
    }

    /// <summary>Whether the host's last stderr lines show it ran out of memory.</summary>
    public static bool RanOutOfMemory(IReadOnlyList<string> stderrTail) =>
        stderrTail.Any(l => l.Contains("OutOfMemoryException", StringComparison.Ordinal) || l.Contains("Out of memory", StringComparison.OrdinalIgnoreCase));

    /// <summary>Lowers the priority of a host with low CPU weight (the fallback of every limiter for CPU).</summary>
    public static void LowerPriority(Process process, HostResourceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.CpuWeight == CpuWeight.Low)
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Exited already, or not allowed: the host runs at normal priority.
            }
        }
    }
}

/// <summary>
/// The fallback: the .NET managed heap hard limit (<c>DOTNET_GCHeapHardLimit</c>) at the memory limit, process priority for CPU.
/// The host fails with <c>OutOfMemoryException</c> beyond it. (An <c>RLIMIT_AS</c> cap does not fit .NET, whose GC reserves far
/// more address space than it uses.)
/// </summary>
internal sealed class HeapLimitLimiter : IResourceLimiter
{
    public const string Variable = "DOTNET_GCHeapHardLimit";

    public string Name => "gcHeapHardLimit";

    public bool Probe() => true;

    public void Prepare(ProcessStartInfo start, HostResourceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(limits);
        start.Environment[Variable] = "0x" + limits.MemoryBytes.ToString("X", CultureInfo.InvariantCulture);
    }

    public void Apply(Process process, string hostId, HostResourceLimits limits) => ResourceLimiters.LowerPriority(process, limits);

    public string? ExitReason(string hostId, IReadOnlyList<string> stderrTail) => ResourceLimiters.RanOutOfMemory(stderrTail) ? ResourceLimiters.MemoryLimit : null;

    public void Release(string hostId)
    {
    }
}

/// <summary>
/// Linux cgroup v2: each host gets <c>&lt;root&gt;/wp-host-&lt;id&gt;</c> with <c>memory.max</c> (the kernel kills it beyond) and
/// <c>cpu.weight</c> (50 for low, 100). The root must be a cgroup delegated to the service with the memory controller available to
/// its children.
/// </summary>
internal sealed class CgroupV2Limiter(string root) : IResourceLimiter
{
    private const string Mount = "/sys/fs/cgroup";

    public string Name => "cgroupV2";

    public string Root => root;

    /// <summary>The service's own cgroup v2 folder (<c>0::/path</c> of <c>/proc/self/cgroup</c>), or empty.</summary>
    public static string OwnCgroup()
    {
        try
        {
            var line = File.ReadLines("/proc/self/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal));
            return line is null ? string.Empty : Path.Join(Mount, line[3..]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public bool Probe()
    {
        if (root.Length == 0 || !File.Exists(Path.Join(root, "cgroup.controllers"))
            || !File.ReadAllText(Path.Join(root, "cgroup.controllers")).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains("memory"))
        {
            return false;
        }

        var subtree = Path.Join(root, "cgroup.subtree_control");
        if (!Controllers(subtree).Contains("memory"))
        {
            File.WriteAllText(subtree, "+memory");
        }

        // Writable: a child can be made and removed.
        var probe = Path.Join(root, "wp-host-probe");
        Directory.CreateDirectory(probe);
        Remove(probe);
        return Controllers(subtree).Contains("memory");
    }

    public void Prepare(ProcessStartInfo start, HostResourceLimits limits)
    {
    }

    public void Apply(Process process, string hostId, HostResourceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        var group = Group(hostId);
        Directory.CreateDirectory(group);
        File.WriteAllText(Path.Join(group, "memory.max"), limits.MemoryBytes.ToString(CultureInfo.InvariantCulture));
        if (Controllers(Path.Join(root, "cgroup.subtree_control")).Contains("cpu"))
        {
            File.WriteAllText(Path.Join(group, "cpu.weight"), limits.CpuWeight == CpuWeight.Low ? "50" : "100");
        }
        else
        {
            ResourceLimiters.LowerPriority(process, limits);
        }

        File.WriteAllText(Path.Join(group, "cgroup.procs"), process.Id.ToString(CultureInfo.InvariantCulture));
    }

    public string? ExitReason(string hostId, IReadOnlyList<string> stderrTail)
    {
        var events = Path.Join(Group(hostId), "memory.events");
        try
        {
            var killed = File.Exists(events) && File.ReadLines(events).Any(l => l.StartsWith("oom_kill ", StringComparison.Ordinal) && l[9..].Trim() != "0");
            return killed || ResourceLimiters.RanOutOfMemory(stderrTail) ? ResourceLimiters.MemoryLimit : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Release(string hostId) => Remove(Group(hostId));

    private string Group(string hostId) => Path.Join(root, "wp-host-" + hostId);

    private static string[] Controllers(string file) =>
        File.Exists(file) ? File.ReadAllText(file).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];

    private static void Remove(string group)
    {
        try
        {
            // A cgroup is removed with rmdir, its interface files with it.
            Directory.Delete(group);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use, or not a real cgroup: left for the next start of the service.
        }
    }
}

/// <summary>
/// Windows: each host in its own Job Object with <c>JOB_OBJECT_LIMIT_PROCESS_MEMORY</c> (allocations beyond fail, the host dies of
/// it) and kill-on-close (the host dies with the node); process priority for CPU.
/// </summary>
internal sealed class JobObjectLimiter : IResourceLimiter
{
    private readonly Dictionary<string, IDisposable> _jobs = new(StringComparer.Ordinal);

    public string Name => "jobObject";

    public bool Probe() => OperatingSystem.IsWindows();

    public void Prepare(ProcessStartInfo start, HostResourceLimits limits)
    {
    }

    public void Apply(Process process, string hostId, HostResourceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Job Objects are Windows only.");
        }

        var job = HostJob.Create(limits.MemoryBytes);
        try
        {
            job.Assign(process.Handle);
        }
        catch
        {
            job.Dispose();
            throw;
        }

        lock (_jobs)
        {
            _jobs[hostId] = job;
        }

        ResourceLimiters.LowerPriority(process, limits);
    }

    public string? ExitReason(string hostId, IReadOnlyList<string> stderrTail) => ResourceLimiters.RanOutOfMemory(stderrTail) ? ResourceLimiters.MemoryLimit : null;

    public void Release(string hostId)
    {
        IDisposable? job;
        lock (_jobs)
        {
            _jobs.Remove(hostId, out job);
        }

        job?.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private sealed class HostJob : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint LimitProcessMemory = 0x100;
        private const uint KillOnJobClose = 0x2000;
        private readonly SafeFileHandle _handle;

        private HostJob(SafeFileHandle handle) => _handle = handle;

        public static HostJob Create(long memoryBytes)
        {
            var handle = CreateJobObjectW(0, 0);
            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed");
            }

            var info = new ExtendedLimitInformation
            {
                BasicLimitInformation = { LimitFlags = LimitProcessMemory | KillOnJobClose },
                ProcessMemoryLimit = (nuint)memoryBytes,
            };
            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(error, "SetInformationJobObject failed");
            }

            return new HostJob(handle);
        }

        public void Assign(nint process)
        {
            if (!AssignProcessToJobObject(_handle, process))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "AssignProcessToJobObject failed");
            }
        }

        public void Dispose() => _handle.Dispose();

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern SafeFileHandle CreateJobObjectW(nint securityAttributes, nint name);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation info, uint length);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }
    }
}
