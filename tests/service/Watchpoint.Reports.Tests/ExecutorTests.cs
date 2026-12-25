using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Reports.Tests;

/// <summary>Reading the data of a report (spec RPT §6.1).</summary>
public sealed class ExecutorTests
{
    private static TableBlock Table(string id, string arguments = """{"range":"{{param.range}}"}""", string source = "test") => new(id, R.Data(source, arguments));

    private static ReportRequest Request(ReportTemplate template, int rows = 200) => new(template, new Dictionary<string, JsonElement>(), "en", "Europe/Paris", rows);

    [Fact]
    public async Task RPT_U_003_The_same_question_is_asked_once_and_four_sources_at_most_at_the_same_time()
    {
        var source = new FakeSource("test", R.Columns);
        var (running, full) = (0, new TaskCompletionSource());
        source.Answer = async (_, ct) =>
        {
            if (Interlocked.Increment(ref running) == ReportExecutor.MaxParallel)
            {
                full.TrySetResult();
            }

            await full.Task.WaitAsync(ct);
            return new DataSet(R.Columns, []);
        };
        var blocks = Enumerable.Range(0, 12).Select(i => Table("t" + i, $$$"""{"range":"{{param.range}}","top":{{{i / 2}}}}""")).ToArray<ReportBlock>();
        var data = (await R.Executor([source]).RunAsync(Request(R.Template(blocks)), new Reader(), R.Ct)).ShouldBeSuccess();
        source.Asked.Count.ShouldBe(6);
        data.Data.Count.ShouldBe(6);
        source.MostAtOnce.ShouldBe(ReportExecutor.MaxParallel);
    }

    [Fact]
    public async Task RPT_U_010_Every_source_reads_for_the_reader_with_the_rights_of_now()
    {
        var source = new FakeSource("test", R.Columns, "alarms.view");
        var reader = new Reader("alarms.view");
        var executor = R.Executor([source]);
        (await executor.RunAsync(Request(R.Template(Table("t"))), reader, R.Ct)).ShouldBeSuccess();
        source.Contexts.ShouldHaveSingleItem().Reader.ShouldBeSameAs(reader);

        // The right is gone before the next run.
        reader.Permissions.Clear();
        (await executor.RunAsync(Request(R.Template(Table("t"))), reader, R.Ct)).ShouldFailWith("reports.datasource.forbidden");
        source.Asked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RPT_U_011_A_source_the_reader_may_not_use_is_named_and_nothing_is_read()
    {
        var open = new FakeSource("test", R.Columns);
        var closed = new FakeSource("audit", R.Columns, "alarms.view", "admin.audit.view");
        var template = R.Template(Table("t"), new GroupBlock("g", R.Data(), "source", [Table("inner", source: "audit")]));
        var error = (await R.Executor([open, closed]).RunAsync(Request(template), new Reader("alarms.view"), R.Ct)).ShouldFailWith("reports.datasource.forbidden");
        error.Args["source"].ShouldBe("audit");
        open.Asked.ShouldBeEmpty();
        closed.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_012_Rows_above_the_limit_are_cut_and_the_data_says_so()
    {
        var source = new FakeSource("test", R.Columns) { Rows = [.. Enumerable.Range(0, 30).Select(i => new object?[] { null, "Door " + i, null, 1L, 1L, null })] };
        var executor = R.Executor([source]);
        var set = (await executor.RunAsync(Request(R.Template(Table("t")), 10), new Reader(), R.Ct)).ShouldBeSuccess().Data.Values.ShouldHaveSingleItem();
        (set.Rows.Count, set.Truncated).ShouldBe((10, true));
        source.Contexts[0].RowLimit.ShouldBe(10);
        (await executor.RunAsync(Request(R.Template(Table("t")), 30), new Reader(), R.Ct)).ShouldBeSuccess().Data.Values.ShouldHaveSingleItem().Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task RPT_U_013_A_source_that_takes_too_long_ends_the_report()
    {
        var slow = new FakeSource("test", R.Columns);
        var asked = new TaskCompletionSource();
        slow.Answer = R.Never(asked);
        var clock = new TestClock(R.Now);
        var run = R.Executor([slow], clock).RunAsync(Request(R.Template(Table("t"))), new Reader(), R.Ct);
        await asked.Task.WaitAsync(R.Ct);
        clock.Advance(TimeSpan.FromSeconds(60));
        (await run).ShouldFailWith("reports.timeout");

        // Nobody waits any more: that is not an answer.
        using var gone = new CancellationTokenSource();
        var left = R.Executor([slow]).RunAsync(Request(R.Template(Table("t"))), new Reader(), gone.Token);
        await gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(left);
    }

    [Fact]
    public async Task RPT_U_013_The_first_error_stops_the_other_sources()
    {
        var failing = new FakeSource("failing", R.Columns) { Answer = (_, _) => Task.FromResult<Result<DataSet>>(Error.Create(ErrorKind.Unavailable, "history.query.timeout")) };
        var slow = new FakeSource("test", R.Columns);
        slow.Answer = R.Never();
        (await R.Executor([slow, failing]).RunAsync(Request(R.Template(Table("a"), Table("b", source: "failing"))), new Reader(), R.Ct)).ShouldFailWith("history.query.timeout");
    }

    [Fact]
    public async Task RPT_U_017_A_comparison_asks_for_the_period_before_of_the_same_length()
    {
        var source = new FakeSource("test", R.Columns);
        var template = R.Template(new KpiBlock("k", [new(R.Text("Alarms"), R.Data(), "raised", Compare: true)]));
        (await R.Executor([source]).RunAsync(Request(template), new Reader(), R.Ct)).ShouldBeSuccess();
        var ranges = source.Asked.Select(a => (From: a["range"].GetProperty("from").GetDateTimeOffset(), To: a["range"].GetProperty("to").GetDateTimeOffset())).OrderBy(r => r.From).ToList();
        ranges.Count.ShouldBe(2);
        ranges[0].To.ShouldBe(ranges[1].From);
        (ranges[1].To - ranges[1].From).ShouldBe(TimeSpan.FromDays(7));
        (ranges[0].To - ranges[0].From).ShouldBe(TimeSpan.FromDays(7));
    }
}
