using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal.Export;
using Watchpoint.Events.Internal.Privacy;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Events.Tests;

/// <summary>The requests about a person and the files of exports (spec HIS §12, EVT §9, T5.02).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "HIS")]
public sealed class SubjectRequestTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("wp-exports-").FullName;
    private readonly ShiftedTime _time = new();
    private readonly ExportFiles _files;
    private readonly Jobs _jobs = new();
    private readonly History _history = new();
    private readonly LiveState _state = new();
    private readonly Versions _versions = new();
    private readonly Audit _audit = new();
    private readonly Relay _relay = new();
    private readonly UserId _user = UserId.New();
    private readonly SubjectRequests _requests;

    public SubjectRequestTests()
    {
        _files = new ExportFiles(_directory, _time);
        _requests = new SubjectRequests(_history, _jobs, _files, new Log(), _audit, new NoUsers(), _time, _state, NullLogger<SubjectRequests>.Instance, _versions, _relay);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _files.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task HIS_U_068_A_failed_request_is_on_record_and_without_a_record_nothing_is_handed_out()
    {
        _history.Fails = true;
        _requests.StartSearch(_user, "h-1");
        await Should.ThrowAsync<TimeoutException>(_jobs.Work);
        _requests.StartExport(_user, "h-1");
        await Should.ThrowAsync<TimeoutException>(_jobs.Work);
        await _requests.StartEraseAsync(_user, "h-1", "ticket", Ct);
        await Should.ThrowAsync<TimeoutException>(_jobs.Work);

        _audit.Records.Select(r => (r.Action.Value, r.Outcome)).ShouldBe(
            [
                ("privacy.subjectSearched", AuditOutcome.Failure), ("privacy.subjectExported", AuditOutcome.Failure), ("privacy.subjectEraseRequested", AuditOutcome.Success),
                ("privacy.subjectErased", AuditOutcome.Failure),
            ]);

        // What an erase changed before it failed.
        _audit.Records[^1].Details!.Value.GetProperty("rows").GetProperty("events").GetInt64().ShouldBe(3);

        _history.Fails = false;
        _audit.Fails = true;
        _requests.StartSearch(_user, "h-1");
        await Should.ThrowAsync<InvalidOperationException>(_jobs.Work);
        _requests.StartExport(_user, "h-1");
        await Should.ThrowAsync<InvalidOperationException>(_jobs.Work);
        Directory.GetFiles(_directory).ShouldBeEmpty();
        _history.Erases = 0;
        await Should.ThrowAsync<InvalidOperationException>(() => _requests.StartEraseAsync(_user, "h-1", "ticket", Ct));
        _history.Erases.ShouldBe(0);
    }

    [Fact]
    [Trait("spec", "FED")]
    public async Task HIS_U_104_The_other_sites_are_told_before_anything_is_erased_here()
    {
        _relay.Fails = true;
        await _requests.StartEraseAsync(_user, "h-1", "ticket", Ct);
        await Should.ThrowAsync<TimeoutException>(_jobs.Work);
        (_history.Erases, _state.Persons.Count).ShouldBe((0, 0));
        _audit.Records[^1].Outcome.ShouldBe(AuditOutcome.Failure);

        // Somebody who passes a door while the erase runs.
        var meanwhile = DateTimeOffset.MinValue;
        _history.During = () => meanwhile = TimeProvider.System.GetUtcNow();
        _relay.Fails = false;
        var job = await _requests.StartEraseAsync(_user, "h-1", "ticket", Ct);
        await _jobs.Work;
        _jobs.Find(job.Id)!.Result!.Value.GetProperty("otherSites").GetInt32().ShouldBe(2);
        _relay.Told.Select(t => t.Person).ShouldBe(["h-1", "h-1"]);
        _relay.Told[0].At.ShouldBeLessThanOrEqualTo(meanwhile);
        _relay.Told[1].At.ShouldBeGreaterThanOrEqualTo(meanwhile, "what came while the erase ran is erased here too");
        _history.Erases.ShouldBe(1);

        // Said the second time or not at all: the request is not done, and is asked again.
        _history.During = () => _relay.Fails = true;
        await _requests.StartEraseAsync(_user, "h-1", "ticket", Ct);
        await Should.ThrowAsync<TimeoutException>(_jobs.Work);
        _audit.Records[^1].Outcome.ShouldBe(AuditOutcome.Failure);
    }

    [Fact]
    [Trait("spec", "EVT")]
    public async Task EVT_U_044_An_export_file_is_for_its_user_for_an_hour_and_is_then_deleted()
    {
        var job = _requests.StartExport(_user, "h-1");
        await _jobs.Work;

        using (var reader = new StreamReader(_requests.Open(job.Id, _user).ShouldNotBeNull().Stream, Encoding.UTF8))
        {
            using var json = JsonDocument.Parse(await reader.ReadToEndAsync(Ct));
            json.RootElement.GetProperty("personRef").GetString().ShouldBe("h-1");
            json.RootElement.GetProperty("events").GetArrayLength().ShouldBe(0);
            json.RootElement.GetProperty("alarmTitles").GetArrayLength().ShouldBe(0);
            json.RootElement.GetProperty("propertyChanges")[0].GetProperty("n").GetInt32().ShouldBe(1);
        }

        _requests.Open(job.Id, UserId.New()).ShouldBeNull();
        _files.Sweep();
        Directory.GetFiles(_directory).Length.ShouldBe(1);

        _time.Shift = TimeSpan.FromMinutes(61);
        _requests.Open(job.Id, _user).ShouldBeNull();
        _files.Sweep();
        Directory.GetFiles(_directory).ShouldBeEmpty();
    }

    [Fact]
    public async Task HIS_U_101_An_erase_clears_the_live_state_first_and_fails_when_that_fails()
    {
        _history.Fails = false;
        _state.During = () => _history.Erases;
        var job = await _requests.StartEraseAsync(_user, "h-1", "ticket", Ct);
        await _jobs.Work;

        _state.Persons.ShouldBe(["h-1"]);
        _state.ErasesBefore.ShouldBe(0);
        _history.Erases.ShouldBe(1);
        _jobs.Find(job.Id)!.Result!.Value.GetProperty("liveValues").GetInt32().ShouldBe(2);

        _state.Fails = true;
        await _requests.StartEraseAsync(_user, "h-1", "ticket", Ct);
        await Should.ThrowAsync<TimeoutException>(_jobs.Work);
        _history.Erases.ShouldBe(1);
        _audit.Records[^1].Outcome.ShouldBe(AuditOutcome.Failure);
    }

    [Fact]
    public void HIS_U_102_An_erase_is_refused_while_the_nodes_have_different_versions()
    {
        _requests.WhyNoErase().ShouldBeNull();

        _versions.Mixed = ["a (1.0)", "b (1.1)"];

        var error = _requests.WhyNoErase().ShouldNotBeNull();
        (error.Code.Value, error.Kind).ShouldBe(("events.erase.mixed_versions", ErrorKind.Conflict));
        error.Args["nodes"].ShouldBe("a (1.0), b (1.1)");
    }

    private sealed class Versions : INodeVersions
    {
        public IReadOnlyList<string> Mixed { get; set; } = [];
    }

    private sealed class LiveState : IStatePrivacy
    {
        public bool Fails { get; set; }

        public List<string> Persons { get; } = [];

        public Func<int>? During { get; set; }

        public int ErasesBefore { get; private set; } = -1;

        public Task<int> EraseSubjectAsync(string person, CancellationToken ct)
        {
            if (Fails)
            {
                throw new TimeoutException();
            }

            Persons.Add(person);
            ErasesBefore = During?.Invoke() ?? -1;
            return Task.FromResult(2);
        }
    }

    private sealed class Relay : ISubjectErasureRelay
    {
        public bool Fails { get; set; }

        public List<(string Person, DateTimeOffset At)> Told { get; } = [];

        public Task<int> KeepAsync(string person, CancellationToken ct)
        {
            if (Fails)
            {
                throw new TimeoutException();
            }

            Told.Add((person, TimeProvider.System.GetUtcNow()));
            return Task.FromResult(2);
        }
    }

    private sealed class ShiftedTime : TimeProvider
    {
        public TimeSpan Shift { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Shift;
    }

    /// <summary>One job at a time; its failure is seen by the test.</summary>
    private sealed class Jobs : IJobRegistry, IJobProgress
    {
        private JobInfo? _last;

        public Task Work { get; private set; } = Task.CompletedTask;

        public JobInfo Start(string kind, UserId owner, Func<IJobProgress, CancellationToken, Task<Result<JsonElement?>>> work)
        {
            _last = new JobInfo(Guid.CreateVersion7(), kind, owner, JobStatus.Running, 0, null, null, null, TimeProvider.System.GetUtcNow(), null);
            Work = RunAsync(work);
            return _last;
        }

        public JobInfo? Find(Guid id) => _last?.Id == id ? _last : null;

        public bool Cancel(Guid id) => throw new NotSupportedException();

        public IDisposable Observe(Action<JobInfo> observer) => throw new NotSupportedException();

        public void Report(int percent, string? messageKey = null)
        {
        }

        private async Task RunAsync(Func<IJobProgress, CancellationToken, Task<Result<JsonElement?>>> work)
        {
            var result = await work(this, CancellationToken.None);
            _last = _last! with { Status = JobStatus.Succeeded, Result = result.Value, FinishedAt = TimeProvider.System.GetUtcNow() };
        }
    }

    private sealed class History : IHistoryPrivacy
    {
        public bool Fails { get; set; }

        public int Erases { get; set; }

        public Action During { get; set; } = () => { };

        public Task<HistoryPurgePreview> PreviewPurgeAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<HistorySubject> FindSubjectAsync(string person, CancellationToken ct) =>
            Fails ? throw new TimeoutException() : Task.FromResult(new HistorySubject(new Dictionary<string, long>(), 0, null, null, [], []));

        public async IAsyncEnumerable<HistorySubjectRow> ReadSubjectAsync(string person, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new HistorySubjectRow("property_changes", """{"n":1}""");
            if (Fails)
            {
                throw new TimeoutException();
            }
        }

        public Task<HistoryErasure> EraseSubjectAsync(string person, Action<HistoryErasure, int> changed, CancellationToken ct)
        {
            Erases++;
            During();
            var done = new HistoryErasure(1, new Dictionary<string, long> { ["events"] = 3 });
            changed(done, 50);
            return Fails ? throw new TimeoutException() : Task.FromResult(done);
        }
    }

    private sealed class Log : IEventLogStatistics
    {
        public ValueTask<EventLogStatistics?> ReadAsync(CancellationToken ct) => ValueTask.FromResult<EventLogStatistics?>(null);
    }

    private sealed class Audit : IAuditSink
    {
        public bool Fails { get; set; }

        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            if (Fails)
            {
                throw new InvalidOperationException();
            }

            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoUsers : IUserNames
    {
        public string? NameOf(UserId? id) => null;
    }
}
