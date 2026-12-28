using Shouldly;
using Watchpoint.Host.Modules;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "HLT")]
public sealed class WatchedVolumesTests
{
    [Fact]
    public void HLT_U_112_The_disk_of_the_event_log_is_watched_also_when_it_has_one_of_its_own()
    {
        HealthModule.Volumes("/data", "/logs", new NatsSection()).ShouldBe(["/data", "/logs"]);
        HealthModule.Volumes("/data", "/data", new NatsSection { StorePath = "/fast/nats" }).ShouldBe(["/data", "/fast/nats"]);
        HealthModule.Volumes("/data", "/logs", new NatsSection { Mode = NatsMode.External, StorePath = "/fast/nats" }).ShouldBe(["/data", "/logs"], "nothing is written there");
    }
}
