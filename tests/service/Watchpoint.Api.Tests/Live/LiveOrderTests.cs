using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Api.Internal.Live.Topics;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

/// <summary>The <c>jobs</c> and <c>system</c> topics lose no update (spec API §8.4; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_064_Jobs_changing_together_all_reach_the_client()
    {
        await using var h = new LiveHarness([]);
        var jobs = new Jobs(2, h.User.UserId);
        var client = new LiveClientModel(i => ((JobStatusDto)i).Id.ToString());
        await using var subscription = await StartAsync(new JobsTopic(jobs), h.User, client, jobs.Filter);

        using var held = client.HoldNextDelta();
        var first = Task.Run(() => jobs.Raise(jobs.Set(0, 50)), Ct);
        await held.ReachedAsync();
        jobs.Raise(jobs.Set(1, 50));
        held.Release();
        await first;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 2, ct: Ct);
        client.Overtaken.ShouldBe(0);
        client.View.Values.Cast<JobStatusDto>().ShouldAllBe(j => j.Progress == 50);
    }

    [Fact]
    public async Task API_U_064_A_job_announced_with_an_older_state_is_shown_as_it_is_now()
    {
        // The registry announces a change after leaving the lock of the job: the last announcement may hold an older state.
        await using var h = new LiveHarness([]);
        var jobs = new Jobs(1, h.User.UserId);
        var client = new LiveClientModel(i => ((JobStatusDto)i).Id.ToString());
        await using var subscription = await StartAsync(new JobsTopic(jobs), h.User, client, jobs.Filter);

        var older = jobs.Set(0, 50);
        jobs.Raise(jobs.Set(0, 100));
        jobs.Raise(older);

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 2, ct: Ct);
        client.View.Values.Cast<JobStatusDto>().Single().Progress.ShouldBe(100);
    }

    [Fact]
    public async Task API_U_065_A_job_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        await using var h = new LiveHarness([]);
        var jobs = new Jobs(1, h.User.UserId);
        var client = new LiveClientModel(i => ((JobStatusDto)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(() => StartAsync(new JobsTopic(jobs), h.User, client, jobs.Filter), Ct);
        await held.ReachedAsync();
        jobs.Raise(jobs.Set(0, 50));
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.View.Values.Cast<JobStatusDto>().Single().Progress.ShouldBe(50);
    }

    [Fact]
    public async Task API_U_064_System_changes_made_together_all_reach_the_client()
    {
        await using var h = new LiveHarness([]);
        var system = new LiveSystemState(_info, new LiveConnections(h.Options, h.Metrics));
        var client = new LiveClientModel(_ => "system");
        await using var subscription = await StartAsync(new SystemTopic(system), h.User, client, "{}");

        using var held = client.HoldNextDelta();
        var first = Task.Run(() => system.SetMaintenance(true), Ct);
        await held.ReachedAsync();
        system.SetLicenceBanner("licence.expiring");
        held.Release();
        await first;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 2, ct: Ct);
        client.Overtaken.ShouldBe(0);
        client.Shown<SystemStateDto>("system").ShouldBe(new SystemStateDto(_info.NodeId, "node", "1.0", true, "licence.expiring"));
    }

    [Fact]
    public async Task API_U_065_A_system_change_during_the_snapshot_is_shown()
    {
        await using var h = new LiveHarness([]);
        var system = new LiveSystemState(_info, new LiveConnections(h.Options, h.Metrics));
        var client = new LiveClientModel(_ => "system");

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(() => StartAsync(new SystemTopic(system), h.User, client, "{}"), Ct);
        await held.ReachedAsync();
        system.SetMaintenance(true);
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.Shown<SystemStateDto>("system")!.Maintenance.ShouldBeTrue();
    }

    private static readonly SystemInfo _info = new(Guid.NewGuid(), "node", "development", "1.0", [], []);

    private static async Task<ILiveSubscription> StartAsync(ILiveTopic topic, ICurrentUser user, LiveClientModel client, string filter)
    {
        var subscription = (await topic.CreateAsync(user, JsonDocument.Parse(filter).RootElement, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);
        return subscription;
    }

    /// <summary>Jobs whose state and announcements the test controls.</summary>
    private sealed class Jobs : IJobRegistry
    {
        private readonly JobInfo[] _jobs;
        private Action<JobInfo>? _observers;

        public Jobs(int count, UserId owner) => _jobs = [.. Enumerable.Range(0, count).Select(_ =>
            new JobInfo(Guid.NewGuid(), "test.job", owner, JobStatus.Running, 0, null, null, null, DateTimeOffset.UnixEpoch, null))];

        public string Filter => JsonSerializer.Serialize(new { ids = _jobs.Select(j => j.Id) });

        public JobInfo Set(int index, int progress) => _jobs[index] = _jobs[index] with { Progress = progress };

        public void Raise(JobInfo job) => _observers?.Invoke(job);

        public JobInfo Start(string kind, UserId owner, Func<IJobProgress, CancellationToken, Task<Result<JsonElement?>>> work) => throw new NotSupportedException();

        public JobInfo? Find(Guid id) => _jobs.FirstOrDefault(j => j.Id == id);

        public bool Cancel(Guid id) => throw new NotSupportedException();

        public IDisposable Observe(Action<JobInfo> observer)
        {
            _observers += observer;
            return new Observation(() => _observers -= observer);
        }

        private sealed class Observation(Action stop) : IDisposable
        {
            public void Dispose() => stop();
        }
    }
}
