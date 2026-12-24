using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Retention;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>HIS-U-057: the passes of the node and the policy jobs, as the health item reads them.</summary>
public sealed class HistoryMaintenanceTests
{
    [Fact]
    public async Task HIS_U_057_failing_passes_are_counted_and_unreadable_statistics_are_not_thrown()
    {
        var time = new FakeTimeProvider();
        var store = new FakeHistoryStore();
        var passes = new HistoryPassLog(new HistorySettings(), time);
        var maintenance = new HistoryMaintenance(store, passes);
        var ct = TestContext.Current.CancellationToken;

        passes.Succeeded(HistoryJobKind.Retention);
        time.Advance(TimeSpan.FromDays(3));
        passes.Failed(HistoryJobKind.Retention, new InvalidOperationException("a row value"));
        passes.Failed(HistoryJobKind.Retention, new InvalidOperationException("a row value"));

        var status = await maintenance.GetAsync(ct);
        status.PolicyJobs.ShouldBe(HistoryPolicyJobs.None);
        status.Jobs.ShouldBeEmpty();
        var job = maintenance.Passes().ShouldHaveSingleItem();
        (job.ConsecutiveFailures, job.SinceSuccess, job.Error).ShouldBe((2, TimeSpan.FromDays(3), "InvalidOperationException"));

        passes.Succeeded(HistoryJobKind.Retention);
        store.PolicyJobsError = new InvalidOperationException("permission denied");
        status = await maintenance.GetAsync(ct);
        status.PolicyJobs.ShouldBe(HistoryPolicyJobs.Unreadable);
        maintenance.Passes().ShouldHaveSingleItem().ConsecutiveFailures.ShouldBe(0);
    }
}
