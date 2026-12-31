using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Watchpoint.Health.Internal.Bundle;
using Watchpoint.Testing.Logging;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// Knows the logs of the nodes of every running test (Architecture/specs/TST-test-infrastructure.md §5.5). An assembly that uses it
/// names it as its pipeline startup and has <see cref="ShowNodeLogsAttribute"/>.
/// </summary>
public sealed class NodeLogs : ITestPipelineStartup
{
    private const string Key = "Watchpoint.NodeLogs:";

    /// <summary>Remembers a log for the test that runs now, or for its class when a fixture starts the node.</summary>
    /// <param name="log">The log.</param>
    public static void Add(INodeLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var context = TestContext.Current;
        var owner = context.Test?.UniqueID ?? context.TestClass?.UniqueID ?? context.TestCollection?.UniqueID;
        if (owner is null)
        {
            return;
        }

        // The log of a test is let go with the test. Nothing says when a fixture ends: its log must not stay in memory because of this.
        var known = (ConcurrentQueue<Func<INodeLog?>>)context.KeyValueStorage.GetOrAdd(Key + owner, _ => new ConcurrentQueue<Func<INodeLog?>>())!;
        var weak = new WeakReference<INodeLog>(log);
        known.Enqueue(context.Test is null ? () => weak.TryGetTarget(out var target) ? target : null : () => log);
    }

    /// <inheritdoc />
    public ValueTask StartAsync(IMessageSink diagnosticMessageSink)
    {
        LogCollector.Created += Add;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask StopAsync()
    {
        LogCollector.Created -= Add;
        return ValueTask.CompletedTask;
    }

    /// <summary>The logs of a test and of the fixtures of its class and collection; those of the test are let go.</summary>
    /// <param name="test">The test.</param>
    /// <returns>The logs, in the order in which the nodes started; first those of the test.</returns>
    public static IReadOnlyList<INodeLog> Take(IXunitTest test)
    {
        ArgumentNullException.ThrowIfNull(test);
        var storage = TestContext.Current.KeyValueStorage;
        storage.TryRemove(Key + test.UniqueID, out var own);
        object?[] all = [own, .. new[] { test.TestCase.TestClass?.UniqueID, test.TestCase.TestCollection.UniqueID }.Select(id => id is null ? null : storage.GetValueOrDefault(Key + id))];
        return [.. all.OfType<ConcurrentQueue<Func<INodeLog?>>>().SelectMany(logs => logs).Select(log => log()).OfType<INodeLog>()];
    }
}

/// <summary>Writes the last lines of its nodes to the output of a test that failed: the runner prints it in the log of a CI job.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ShowNodeLogsAttribute : BeforeAfterTestAttribute
{
    private const int Lines = 150;

    /// <summary>What the log of a CI job may show, which everybody can read: without passwords, tokens and connection strings, as in a diagnostic bundle.</summary>
    /// <param name="log">The log.</param>
    /// <param name="count">How many entries at most.</param>
    /// <returns>The lines.</returns>
    public static IReadOnlyList<string> Printable(INodeLog log, int count)
    {
        ArgumentNullException.ThrowIfNull(log);
        return Redactor.MaskSecrets(string.Join('\n', log.LastLines(count))).Split('\n');
    }

    /// <inheritdoc />
    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        var logs = NodeLogs.Take(test);
        if (TestContext.Current is not { TestState.Result: TestResult.Failed, TestOutputHelper: { } output })
        {
            return;
        }

        for (var i = 0; i < logs.Count; i++)
        {
            var lines = Printable(logs[i], Lines);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"--- Node {i + 1} of {logs.Count}, {logs[i].LogName}: its last {lines.Count} lines ---"));
            output.WriteLine(string.Join(Environment.NewLine, lines));
        }
    }
}
