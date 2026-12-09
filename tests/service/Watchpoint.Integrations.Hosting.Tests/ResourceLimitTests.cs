using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>Resource limits (IHO §6.3) and the x86 host build (IHO §6.1, §6.2).</summary>
public sealed class ResourceLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void IHO_U_024_The_first_limiter_whose_probe_succeeds_is_chosen()
    {
        var (logs, logger) = Logger();
        var preferred = new FakeLimiter("preferred", () => true);
        var fallback = new FakeLimiter("fallback", () => true);

        ResourceLimiters.Select([preferred, fallback], logger).ShouldBeSameAs(preferred);

        logs.WithEventId(1955).ShouldBeEmpty("the preferred limiter is no fallback");
        fallback.Probed.ShouldBeFalse();
    }

    [Fact]
    public void IHO_U_024_Limiter_whose_probe_fails_or_throws_falls_back_and_is_logged()
    {
        var (logs, logger) = Logger();
        var failing = new FakeLimiter("cgroupV2", () => throw new UnauthorizedAccessException("read-only cgroup"));
        var unavailable = new FakeLimiter("other", () => false);
        var fallback = new FakeLimiter("gcHeapHardLimit", () => true);

        ResourceLimiters.Select([failing, unavailable, fallback], logger).ShouldBeSameAs(fallback);

        var entry = logs.WithEventId(1955).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Properties["Limiter"].ShouldBe("cgroupV2");
        entry.Properties["Fallback"].ShouldBe("gcHeapHardLimit");
    }

    [Fact]
    public void IHO_U_024_Without_any_working_limiter_the_heap_limit_is_used()
    {
        var (logs, logger) = Logger();

        ResourceLimiters.Select([new FakeLimiter("jobObject", () => false)], logger).ShouldBeOfType<HeapLimitLimiter>();

        logs.WithEventId(1955).ShouldHaveSingleItem();
    }

    [Fact]
    public void IHO_U_024_Platform_candidates_end_with_the_heap_limit()
    {
        var candidates = ResourceLimiters.ForPlatform(new HostingOptions { CgroupRoot = "/sys/fs/cgroup/watchpoint" });

        candidates[^1].ShouldBeOfType<HeapLimitLimiter>();
        if (OperatingSystem.IsWindows())
        {
            candidates[0].ShouldBeOfType<JobObjectLimiter>();
        }
        else if (OperatingSystem.IsLinux())
        {
            candidates[0].ShouldBeOfType<CgroupV2Limiter>().Root.ShouldBe("/sys/fs/cgroup/watchpoint");
        }
    }

    [Fact]
    public void IHO_U_024_Heap_limit_sets_the_gc_hard_limit_and_reads_out_of_memory_from_stderr()
    {
        var limiter = new HeapLimitLimiter();
        var start = new ProcessStartInfo("host");

        limiter.Prepare(start, new HostResourceLimits(MemoryLimitMb: 256));

        start.Environment[HeapLimitLimiter.Variable].ShouldBe("0x10000000");
        limiter.ExitReason("h1", ["Unhandled exception. System.OutOfMemoryException: Exception of type 'System.OutOfMemoryException' was thrown."])
            .ShouldBe(ResourceLimiters.MemoryLimit);
        limiter.ExitReason("h1", ["Unhandled exception. System.InvalidOperationException: boom"]).ShouldBeNull();
    }

    [Fact]
    public void IHO_U_024_Cgroup_v2_limiter_puts_each_host_in_its_own_cgroup_with_its_limits()
    {
        var root = Directory.CreateTempSubdirectory("wp-cgroup-");
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "cgroup.controllers"), "cpuset cpu io memory pids\n");
            File.WriteAllText(Path.Join(root.FullName, "cgroup.subtree_control"), "cpu memory\n");
            var limiter = new CgroupV2Limiter(root.FullName);

            limiter.Probe().ShouldBeTrue();
            Directory.Exists(Path.Join(root.FullName, "wp-host-probe")).ShouldBeFalse("the probe cgroup is removed");

            using var process = Process.GetCurrentProcess();
            limiter.Apply(process, "h1", new HostResourceLimits(MemoryLimitMb: 128, CpuWeight: CpuWeight.Low));

            var group = Path.Join(root.FullName, "wp-host-h1");
            File.ReadAllText(Path.Join(group, "memory.max")).ShouldBe((128L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.ReadAllText(Path.Join(group, "cpu.weight")).ShouldBe("50");
            File.ReadAllText(Path.Join(group, "cgroup.procs")).ShouldBe(process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

            limiter.ExitReason("h1", []).ShouldBeNull();
            File.WriteAllText(Path.Join(group, "memory.events"), "low 0\nhigh 0\nmax 12\noom 1\noom_kill 1\n");
            limiter.ExitReason("h1", []).ShouldBe(ResourceLimiters.MemoryLimit, "the kernel killed it for its memory limit");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void IHO_U_024_Cgroup_v2_is_unavailable_without_the_memory_controller_or_a_root()
    {
        var root = Directory.CreateTempSubdirectory("wp-cgroup-");
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "cgroup.controllers"), "cpu pids\n");

            new CgroupV2Limiter(root.FullName).Probe().ShouldBeFalse();
            new CgroupV2Limiter(string.Empty).Probe().ShouldBeFalse();
            new CgroupV2Limiter(Path.Join(root.FullName, "missing")).Probe().ShouldBeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void IHO_U_024_Limits_come_from_the_manifest_and_a_shared_host_gets_the_larger()
    {
        HostResourceLimits.From(null, null).ShouldBe(HostResourceLimits.Default);
        HostResourceLimits.Default.ShouldBe(new HostResourceLimits(1024, CpuWeight.Normal));
        HostResourceLimits.From(256, "low").ShouldBe(new HostResourceLimits(256, CpuWeight.Low));

        new HostResourceLimits(256, CpuWeight.Low).Merge(new HostResourceLimits(512, CpuWeight.Low)).ShouldBe(new HostResourceLimits(512, CpuWeight.Low));
        new HostResourceLimits(256, CpuWeight.Low).Merge(new HostResourceLimits(128, CpuWeight.Normal)).ShouldBe(new HostResourceLimits(256, CpuWeight.Normal));
    }

    [Fact]
    public void IHO_U_025_x86_packages_run_in_their_own_host()
    {
        var spec = HostHarness.Spec();

        IsolationGroups.KeyOf(spec).ShouldBe("pkg:vendor.test@1.0.0");
        IsolationGroups.KeyOf(spec with { HostArchitecture = IsolationGroups.X86 }).ShouldBe("pkg:vendor.test@1.0.0|x86");
    }

    [Fact]
    public void IHO_U_025_x86_host_build_is_started_on_Windows_and_refused_elsewhere()
    {
        var launcher = new ProcessHostLauncher(new HostingOptions { HostProgram = "C:/wp/integration-host/Watchpoint.IntegrationHost.exe" });
        var x86 = new HostStart(HostResourceLimits.Default, IsolationGroups.X86);

        if (!OperatingSystem.IsWindows())
        {
            Should.Throw<InvalidOperationException>(() => launcher.StartInfo("h1", "pipe", "token", x86));
            return;
        }

        var start = launcher.StartInfo("h1", "pipe", "token", x86);
        start.FileName.ShouldBe(Path.Combine(AppContext.BaseDirectory, ProcessHostLauncher.X86Folder, "Watchpoint.IntegrationHost.exe"));
        start.ArgumentList.ShouldBe(["--isolated", "--host-id", "h1", "--endpoint", "pipe"]);

        var configured = new ProcessHostLauncher(new HostingOptions { HostProgramX86 = "C:/wp/x86/Watchpoint.IntegrationHost.exe" });
        configured.StartInfo("h1", "pipe", "token", x86).FileName.ShouldBe("C:/wp/x86/Watchpoint.IntegrationHost.exe");
    }

    [Fact]
    public async Task IHO_U_025_Host_is_launched_with_its_build_and_limits()
    {
        await using var harness = await HostHarness.StartAsync(host: (_, _) => Task.FromResult(1));
        var low = new HostResourceLimits(256, CpuWeight.Low);
        harness.Manager.CreateConnector(HostHarness.Spec() with { HostArchitecture = IsolationGroups.X86, Limits = low });
        harness.Manager.CreateConnector(HostHarness.Spec() with { HostArchitecture = IsolationGroups.X86, Limits = new HostResourceLimits(512, CpuWeight.Low) });
        harness.Manager.CreateConnector(HostHarness.Spec());

        harness.Manager.Hosts.Select(h => h.Key).Order(StringComparer.Ordinal).ShouldBe(["pkg:vendor.test@1.0.0", "pkg:vendor.test@1.0.0|x86"]);
        var host = harness.Manager.Host("pkg:vendor.test@1.0.0|x86");
        host.Limits.ShouldBe(new HostResourceLimits(512, CpuWeight.Low));

        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));

        var launch = harness.Launcher.Launches.ShouldHaveSingleItem();
        launch.Start.ShouldBe(new HostStart(new HostResourceLimits(512, CpuWeight.Low), IsolationGroups.X86));
    }

    private static (TestLogCollector Logs, ILogger Logger) Logger()
    {
        var logs = new TestLogCollector();
        return (logs, logs.CreateLogger("limiters"));
    }

    private sealed class FakeLimiter(string name, Func<bool> probe) : IResourceLimiter
    {
        public string Name => name;

        public bool Probed { get; private set; }

        public bool Probe()
        {
            Probed = true;
            return probe();
        }

        public void Prepare(ProcessStartInfo start, HostResourceLimits limits)
        {
        }

        public void Apply(Process process, string hostId, HostResourceLimits limits)
        {
        }

        public string? ExitReason(string hostId, IReadOnlyList<string> stderrTail) => null;

        public void Release(string hostId)
        {
        }
    }
}
