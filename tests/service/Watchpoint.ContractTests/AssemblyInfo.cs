using Watchpoint.Testing.Containers;
using Xunit;
using Xunit.v3;

// Each test runs a whole node (every module, its own NATS container): a few at a time, so that the suites CI runs
// alongside keep their timing (TST §8).
[assembly: Parallelization(MaxThreads = 4)]
[assembly: AssemblyFixture(typeof(PostgresContainerFixture))]
[assembly: TestPipelineStartup(typeof(NodeLogs))]
[assembly: ShowNodeLogs]
