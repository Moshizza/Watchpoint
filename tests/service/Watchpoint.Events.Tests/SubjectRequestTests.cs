using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Export;
using Watchpoint.Events.Internal.Privacy;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;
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
    private readonly UserId _user = UserId.New();
    private readonly SubjectRequests _requests;

    public SubjectRequestTests()
    {
        _files = new ExportFiles(_directory, _time);
        _requests = new SubjectRequests(_history, _jobs, _files, new Log(), _audit, new NoUsers(), _time, _state, NullLogger<SubjectRequests>.Instance, _versions);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _files.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task EVT_U_069_Who_looks_at_personal_data_is_in_the_audit_once_in_an_hour_whatever_node_answers()
    {
        var clock = new TestClock();
        await using var here = new EventAccessAudit(clock, NullLogger<EventAccessAudit>.Instance, _audit);
        var there = new Audit();
        await using var other = new EventAccessAudit(clock, NullLogger<EventAccessAudit>.Instance, there);
        var personal = T.Event(payload: new Dictionary<string, WpValue> { ["holderName"] = WpValue.String("Ann Example") }, personal: ["holderName"]);

        for (var i = 0; i < 3; i++)
        {
            here.PersonViewed(_user, "h-1");
            here.EventViewed(_user, personal);
        }

        other.EventViewed(_user, personal);
        here.EventViewed(_user, personal with { Masked = true });
        here.EventViewed(_user, T.Event(personal: ["holderName"]));
        here.EventViewed(_user, T.Event());
        here.PersonViewed(UserId.New(), "h-1");
        clock.Advance(TimeSpan.FromHours(1));
        here.PersonViewed(_user, "h-1");

        await here.DisposeAsync();
        await other.DisposeAsync();
        _audit.Records.Count.ShouldBe(4, "the person, the event, somebody else, and the next hour");
        _audit.Records.ShouldAllBe(r => r.Action.Value == "privacy.personalDataViewed" && r.Severity == AuditSeverity.Normal && r.RecordId != null);
        _audit.Records.Select(r => r.RecordId).Distinct().Count().ShouldBe(4);
        there.Records.ShouldHaveSingleItem().RecordId.ShouldBe(_audit.Records[1].RecordId, "the audit keeps one of them");
        _audit.Records[1].Objects.ShouldHaveSingleItem().Id.ShouldBe(personal.Id);
        _audit.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains("Ann", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EVT_U_070_An_export_is_on_record_also_when_it_fails_and_without_a_record_there_is_no_file()
    {
        var history = new FakeHistory();
        var exporter = new EventExporter(new EventJournal(history, new OperatorNotes(new RecordingLog(), T.Registry(), new TestClock())));
        await using var audit = new EventAccessAudit(_time, NullLogger<EventAccessAudit>.Instance, _audit);
        var exports = new EventExportService(exporter, _jobs, _time, NullLogger<EventExportService>.Instance, _files, audit);
        var month = new Contracts.EventQuery(T.Now.AddDays(-30), T.Now, Text: "Ann Example");

        history.Events.Add(T.Row(time: T.Now.AddDays(-1)));
        var job = exports.Start(_user, month, ExportFormat.Csv, "en");
        await _jobs.Work;
        using (var file = exports.Open(job.Id, _user).ShouldNotBeNull().Stream)
        {
            file.Length.ShouldBeGreaterThan(0);
        }

        var done = _audit.Records.ShouldHaveSingleItem();
        (done.Action.Value, done.Outcome, done.Severity, done.Actor.Id).ShouldBe(("privacy.eventsExported", AuditOutcome.Success, AuditSeverity.Sensitive, _user.Value));
        var details = done.Details!.Value.GetRawText();
        details.ShouldContain("\"rows\":1");
        details.ShouldContain("\"filters\":[\"text\"]");
        details.ShouldNotContain("Ann");

        var files = Directory.GetFiles(_directory).Length;
        exports.Start(_user, month with { From = T.Now.AddDays(-400) }, ExportFormat.Csv, "en");
        (await Record.ExceptionAsync(() => _jobs.Work)).ShouldNotBeNull("the job of this test takes no error for an answer");
        _audit.Records[^1].Outcome.ShouldBe(AuditOutcome.Failure);
        _audit.Records[^1].Details!.Value.GetProperty("code").GetString().ShouldBe("events.query.range_too_large");

        _audit.Fails = true;
        exports.Start(_user, month, ExportFormat.Csv, "en");
        await Should.ThrowAsync<InvalidOperationException>(_jobs.Work);
        Directory.GetFiles(_directory).Length.ShouldBe(files, "what is not on record is not kept");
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
