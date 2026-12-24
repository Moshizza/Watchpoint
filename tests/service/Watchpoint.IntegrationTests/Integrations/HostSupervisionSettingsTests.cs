using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>The node's side of isolated host supervision: <c>Hosts:*</c> settings (IHO §11) and the crash loop system event (IHO §6.2).</summary>
public sealed class HostSupervisionSettingsTests
{
    [Fact]
    public void IHO_U_021_Hosts_settings_bind_the_supervisor_options()
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Hosts:Isolated:ReadyTimeout"] = "PT20S",
            ["Hosts:Isolated:LivenessTimeout"] = "PT45S",
            ["Hosts:Isolated:IdleStopDelay"] = "PT2M",
            ["Hosts:Isolated:HostProgramX86"] = "C:/wp/x86/Watchpoint.IntegrationHost.exe",
            ["Hosts:Isolated:CgroupRoot"] = "/sys/fs/cgroup/watchpoint.slice/hosts",
            ["Hosts:CrashLoop:Count"] = "3",
            ["Hosts:CrashLoop:Window"] = "PT5M",
            ["Hosts:CrashLoop:Cooldown"] = "PT15M",
            ["Hosts:FailoverDelay"] = "PT30S",
            ["Hosts:BufferMaxMb"] = "64",
            ["Hosts:BufferMaxAge"] = "P1D",
            ["Hosts:Remote:Urls:0"] = "https://10.0.0.5:7444",
            ["Hosts:Remote:PublicAddresses:0"] = "https://wp.example.test:7444",
        }).Build().GetSection("Hosts");

        var options = IntegrationRuntimeModule.BindHosts(section);

        options.ReadyTimeout.ShouldBe(TimeSpan.FromSeconds(20));
        options.LivenessTimeout.ShouldBe(TimeSpan.FromSeconds(45));
        options.IdleStopDelay.ShouldBe(TimeSpan.FromMinutes(2));
        options.HostProgramX86.ShouldBe("C:/wp/x86/Watchpoint.IntegrationHost.exe");
        options.CgroupRoot.ShouldBe("/sys/fs/cgroup/watchpoint.slice/hosts");
        (options.CrashLoopCount, options.CrashLoopWindow, options.CrashLoopCooldown).ShouldBe((3, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)));

        (options.FailoverDelay, options.RemoteBufferMaxBytes, options.RemoteBufferMaxAge).ShouldBe((TimeSpan.FromSeconds(30), 64L * 1024 * 1024, TimeSpan.FromDays(1)));
        options.RemoteUrls.ShouldBe(["https://10.0.0.5:7444"]);
        options.RemotePublicAddresses.ShouldBe(["https://wp.example.test:7444"]);

        // Lists compare by reference in a record: compared by content, then taken over.
        var defaults = IntegrationRuntimeModule.BindHosts(new ConfigurationBuilder().Build().GetSection("Hosts"));
        var expected = new HostingOptions();
        defaults.RemoteUrls.ShouldBe(expected.RemoteUrls);
        defaults.RemotePublicAddresses.ShouldBe(expected.RemotePublicAddresses);
        defaults.ShouldBe(expected with
        {
            RestartDelays = defaults.RestartDelays,
            RemoteUrls = defaults.RemoteUrls,
            RemotePublicAddresses = defaults.RemotePublicAddresses,
        });
    }

    [Fact]
    public async Task IHO_U_021_Crash_loop_publishes_the_alarmable_system_event()
    {
        var publisher = new RecordingPublisher();
        var observer = new HostCrashLoopEvents(() => publisher, TimeSpan.FromMinutes(10), NullLogger<HostCrashLoopEvents>.Instance);
        var at = DateTimeOffset.UtcNow;

        observer.OnHostEvent("h1", "pkg:vendor.test@1.0.0", HostState.Backoff, new HostTimelineEvent(at, "exited", "exited, exit code 1"));
        observer.OnHostEvent("h1", "pkg:vendor.test@1.0.0", HostState.Faulted, new HostTimelineEvent(at, "crashLoop", "5 failures"));

        var (kind, payload, origin) = await publisher.Published.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        kind.ShouldBe("integrations.hostCrashLoop");
        payload["host"].ShouldBe(WpValue.String("h1"));
        payload["group"].ShouldBe(WpValue.String("pkg:vendor.test@1.0.0"));
        payload["cooldownSeconds"].ShouldBe(WpValue.Int(600));
        origin.ShouldBe(RecordOrigin.System);
        publisher.Count.ShouldBe(1, "only the crash loop is an event");

        // Without the events module, nothing is published (and nothing fails).
        new HostCrashLoopEvents(() => null, TimeSpan.FromMinutes(10), NullLogger<HostCrashLoopEvents>.Instance)
            .OnHostEvent("h1", "g", HostState.Faulted, new HostTimelineEvent(at, "crashLoop", "5 failures"));
    }

    private sealed class RecordingPublisher : ISystemEventPublisher
    {
        private int _count;

        public TaskCompletionSource<(string Kind, IReadOnlyDictionary<string, WpValue> Payload, RecordOrigin Origin)> Published { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => _count;

        public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
            PublishAsync(kind, payload, relatedEntity, origin, ct);

        public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            Published.TrySetResult((kind, payload, origin));
            return ValueTask.CompletedTask;
        }
    }
}
