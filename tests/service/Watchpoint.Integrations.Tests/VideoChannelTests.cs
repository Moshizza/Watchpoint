using Shouldly;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using ConnectionState = Watchpoint.Integrations.Contracts.ConnectionState;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Tests;

/// <summary>Video calls on a running connection (IRT §7.1, VID §5).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class VideoChannelTests
{
    private static readonly DeviceHandle _camera = new(new("srv", "cam-1"), "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_062_The_provider_of_a_running_connection_answers_and_the_others_say_why_not()
    {
        await using var h = new ConnectionHarness();
        var connector = new CameraConnector();
        h.Host.OtherFactory = () => connector;
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "srv"), "cam-1");

        (await CapabilitiesAsync(h, ConnectionId.New())).Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotFound);
        (await CapabilitiesAsync(h, id)).Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotRunning);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        (await CapabilitiesAsync(h, id)).Value.Ptz.ShouldBe(ScriptedVideoProvider.Capabilities.Ptz);
        (await AskAsync(h, id, _camera with { Key = new("srv", "cam-2") }, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoProvider);

        await using var plain = new ConnectionHarness();
        var other = await plain.CreateAsync();
        await plain.Manager.ActivateAsync(Ct);
        await plain.WaitForAsync(other, ConnectionState.Connected);
        (await CapabilitiesAsync(plain, other)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoProvider);
    }

    [Fact]
    public async Task VID_U_062_A_provider_that_does_not_answer_costs_the_call_and_one_that_throws_the_connection()
    {
        await using var h = new ConnectionHarness();
        var connector = new CameraConnector();
        h.Host.OtherFactory = () => connector;
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "srv"), "cam-1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);

        // It does not even look at the cancellation.
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connector.Before = _ =>
        {
            asked.TrySetResult();
            return new TaskCompletionSource().Task;
        };
        var call = CapabilitiesAsync(h, id);
        await asked.Task.WaitAsync(Ct);
        h.Clock.Advance(IConnectionVideoChannel.Timeout);
        (await call).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);

        // A caller who leaves gets no answer; a provider that throws is a fault as in every other call.
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var left = AskAsync(h, id, _camera, gone.Token);
        await gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => left);
        connector.Before = _ => throw new InvalidOperationException("broken");
        (await CapabilitiesAsync(h, id)).Error.Kind.ShouldBe(ErrorKind.Internal);
        await h.WaitForAsync(id, ConnectionState.Faulted);
    }

    private static Task<Result<VideoCapabilities>> CapabilitiesAsync(ConnectionHarness h, ConnectionId id) => AskAsync(h, id, _camera, Ct);

    private static async Task<Result<VideoCapabilities>> AskAsync(ConnectionHarness h, ConnectionId id, DeviceHandle camera, CancellationToken cancelled)
    {
        Error? refused = null;
        try
        {
            return await VideoCalls.Remote(async (call, ct) =>
            {
                var answer = await ((IConnectionVideoChannel)h.Manager).CallAsync(id, call, ct);
                refused = answer.IsSuccess ? null : answer.Error;
                return answer.IsSuccess ? answer.Value : throw new OperationCanceledException();
            }).GetCapabilitiesAsync(camera, cancelled);
        }
        catch (OperationCanceledException) when (refused is not null)
        {
            return refused;
        }
    }

    internal sealed class CameraConnector : ScriptedVideoProvider, IConnector
    {
        private IConnectorContext _context = null!;

        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            _context = context;
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(new ConnectionTestResult(true, null, null, null));

        public ValueTask StartAsync(CancellationToken ct)
        {
            _context.Health.Report(ConnectorStatus.Connected);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(new InventorySnapshot([], [], true));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
