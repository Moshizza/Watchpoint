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
}
