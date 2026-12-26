using System.Diagnostics;
using NATS.Client.Core;
using Shouldly;
using Watchpoint.Host.Nats;
using Watchpoint.Hosting;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Questions to an event log whose cluster has no leader for a moment (spec CLU §4.4). The server runs without JetStream, the test answers in its place.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
public sealed class JetStreamApiTests
{
    private const string Subject = "$JS.API.STREAM.LIST";
    private const string Unavailable = """{"error":{"code":503,"err_code":10008,"description":"JetStream system temporarily unavailable"}}""";
    private const string Refused = """{"error":{"code":400,"err_code":10025,"description":"bad request"}}""";
    private const string Streams = """
        {"total":1,"streams":[{"config":{"name":"LOG","num_replicas":3},"created":"2026-12-26T00:00:00Z","state":{"first_seq":1,"last_seq":9}}]}
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_032_A_question_that_a_cluster_without_a_leader_drops_is_asked_again()
    {
        var port = TestPorts.Free();
        using var server = Process.Start(new ProcessStartInfo(await NatsServerBinary.GetAsync(Ct), ["-a", "127.0.0.1", "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture)])
        {
            RedirectStandardError = true,
        })!;
        server.ErrorDataReceived += (_, _) => { };
        server.BeginErrorReadLine();
        try
        {
            var endpoint = new NatsEndpoint($"nats://127.0.0.1:{port}", null);
            await ListensAsync(endpoint.Url);
            await using var connection = new NatsConnection(NatsOpts.Default with { Url = endpoint.Url });
            await using var questions = await connection.SubscribeCoreAsync<byte[]>(Subject, cancellationToken: Ct);
            await connection.PingAsync(Ct);
            await using var api = new JetStreamApi(endpoint);

            // Dropped, unavailable, then answered.
            var asked = api.ListAsync(Ct);
            await questions.Msgs.ReadAsync(Ct);
            await (await questions.Msgs.ReadAsync(Ct)).ReplyAsync(Unavailable, cancellationToken: Ct);
            await (await questions.Msgs.ReadAsync(Ct)).ReplyAsync(Streams, cancellationToken: Ct);
            (await asked).ShouldHaveSingleItem().ShouldSatisfyAllConditions(s => s.Name.ShouldBe("LOG"), s => s.LastSequence.ShouldBe(9));

            // Whatever else it says is the answer.
            asked = api.ListAsync(Ct);
            await (await questions.Msgs.ReadAsync(Ct)).ReplyAsync(Refused, cancellationToken: Ct);
            (await Should.ThrowAsync<InvalidOperationException>(asked)).Message.ShouldContain("bad request");
            questions.Msgs.TryRead(out _).ShouldBeFalse();
        }
        finally
        {
            server.Kill();
            await server.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static Task ListensAsync(string url) => Eventually.UntilAsync(
        async () =>
        {
            try
            {
                await using var connection = new NatsConnection(NatsOpts.Default with { Url = url });
                await connection.ConnectAsync();
                return true;
            }
            catch (NatsException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(20), "the server listens", ct: Ct);
}
