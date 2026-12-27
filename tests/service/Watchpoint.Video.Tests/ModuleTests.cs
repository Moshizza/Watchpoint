using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Rights.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Storage;
using Watchpoint.Video.Internal.Streams;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>The module as a node starts and stops it.</summary>
public sealed class ModuleTests
{
    [Fact]
    public async Task VID_U_002_The_module_starts_the_gateway_and_stops_with_the_node()
    {
        using var go2rtc = new FakeGo2rtc();
        var services = new ServiceCollection().AddLogging().AddWatchpointVideo(new VideoSettings(), "node-1", "/nowhere", "/nowhere");
        services.AddSingleton<IGatewayProcess>(go2rtc).AddSingleton<IGatewayFiles>(go2rtc).AddSingleton<IGatewayClient>(go2rtc);
        services.AddSingleton<ICameras>(new FakeCameras()).AddSingleton<IRightsEvaluator>(new FakeGrants());
        services.AddSingleton<ISessionRegistry>(new FakeSessions()).AddSingleton<IAuditSink>(new FakeAudit());
        services.AddSingleton<Watchpoint.Integrations.Contracts.IPtzChannel>(new FakePtz()).AddSingleton<IUserNames>(new FakeNames()).AddSingleton(new RefreshTokenOptions(TimeSpan.FromHours(12), default, default, default));
        await using var exports = new ExportHarness();
        services.AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<VideoDbContext>>(exports).AddSingleton<IFileStore>(exports.Files).AddSingleton<ISecretVault>(exports.Vault);
        services.AddSingleton<IStepUpProofs>(exports.Proofs).AddSingleton<IWorkOwnership>(new SingleNodeWorkOwnership());
        var node = services.BuildServiceProvider();

        VideoModule.Start(node);
        await Watchpoint.Testing.Async.Eventually.UntilAsync(() => node.GetRequiredService<IVideoGateways>().List().Single().Up, ct: TestContext.Current.CancellationToken);
        await VideoModule.StopAsync(node);

        // The container stops everything a second time.
        await node.DisposeAsync();
        go2rtc.Starts.ShouldBe(1);
    }
}
