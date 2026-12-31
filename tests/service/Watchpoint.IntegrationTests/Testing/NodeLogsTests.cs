using Shouldly;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Logging;
using Xunit;
using Xunit.v3;

namespace Watchpoint.IntegrationTests.Testing;

/// <summary>A fixture with a node of its own, as many classes have one.</summary>
public sealed class NodeLogsFixture
{
    public LogCollector Logs { get; } = new();
}

[Trait("layer", "I")]
[Trait("spec", "TST")]
public sealed class NodeLogsTests(NodeLogsFixture fixture) : IClassFixture<NodeLogsFixture>
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TST_I_012_A_test_knows_the_logs_of_its_own_nodes_and_of_its_fixture(int nodes)
    {
        await Task.Yield();
        INodeLog[] own = [.. Enumerable.Range(0, nodes).Select(_ => new LogCollector())];
        var test = TestContext.Current.Test.ShouldBeAssignableTo<IXunitTest>()!;

        NodeLogs.Take(test).ShouldBe([.. own, fixture.Logs], "not those of the other tests, which run at the same time");
        NodeLogs.Take(test).ShouldBe([fixture.Logs], "those of a test are let go with it");
    }

    [Fact]
    public void TST_I_013_What_a_failed_test_prints_of_a_node_holds_no_secret()
    {
        var log = new Lines(
        [
            "Database Host=db;Username=wp;Password=Hidden-1;Port=5432",
            "Request with Authorization: Bearer Hidden-2",
            """Camera rtsp://admin:Hidden-3@camera/1, {"clientSecret":"Hidden-4","name":"kept"}""",
            "InvalidOperationException: token=Hidden-5 refused",
        ]);

        var printed = string.Join('\n', ShowNodeLogsAttribute.Printable(log, 10));

        printed.ShouldNotContain("Hidden");
        printed.ShouldContain("Host=db;Username=wp;Password=***;Port=5432");
        printed.ShouldContain("\"name\":\"kept\"");
        printed.ShouldContain("refused");
    }

    private sealed class Lines(string[] lines) : INodeLog
    {
        public string LogName => "node";

        public IReadOnlyList<string> LastLines(int count) => lines;
    }
}
