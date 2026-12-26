using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Questions between nodes over the event log servers of a cluster (spec PIP §8.4).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class NodeCallsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_I_033_The_node_that_listens_answers_and_nobody_is_told_apart_from_no_answer()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        await using var a = Node(nats.ClientUrl(0));
        await using var b = Node(nats.ClientUrl(1));
        var (here, there) = (a.GetRequiredService<INodeCalls>(), b.GetRequiredService<INodeCalls>());
        var key = TestIds.Uuid(1);
        var patience = TimeSpan.FromSeconds(10);
        Task<Watchpoint.Kernel.Results.Result<byte[]>> AskAsync(string text, TimeSpan wait) => there.CallAsync("test", key, Encoding.UTF8.GetBytes(text), wait, Ct);

        (await AskAsync("early", patience)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotTakenCode);

        var silent = new TaskCompletionSource<byte[]>();
        await using (await here.ListenAsync("test", key, async question =>
        {
            var text = Encoding.UTF8.GetString(question.Span);
            return text == "silent" ? await silent.Task : Encoding.UTF8.GetBytes("re: " + text);
        }, Ct))
        {
            await Watchpoint.Testing.Async.Eventually.UntilAsync(async () => (await AskAsync("hello", patience)).IsSuccess, because: "the servers know the listener", ct: Ct);
            var waiting = AskAsync("silent", TimeSpan.FromSeconds(1));
            Encoding.UTF8.GetString((await AskAsync("hello", patience)).Value).ShouldBe("re: hello", "one question does not hold up another");
            (await waiting).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
            (await there.CallAsync("test", TestIds.Uuid(2), "x"u8.ToArray(), patience, Ct)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotTakenCode, "another key");
            silent.SetResult([]);
        }

        // A question that is on its way while the listener closes gets no answer (PIP §8.4), so each waits for a short time only and the next one is told.
        await Watchpoint.Testing.Async.Eventually.UntilAsync(
            async () => await AskAsync("late", TimeSpan.FromMilliseconds(500)) is { IsSuccess: false } none && none.Error.Code.Value == PipelineErrors.OperationNotTakenCode, because: "nobody listens any more", ct: Ct);
    }

    private static ServiceProvider Node(string url)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new EventLogEndpoint(url, null));
        services.AddPipeline(new PipelineOptions());
        return services.BuildServiceProvider();
    }
}
