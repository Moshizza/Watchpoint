using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Time;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>Runs and their files (spec RPT §6.1).</summary>
[Collection("browser")]
public sealed class RunTests : IDisposable
{
    private static readonly Dictionary<string, JsonElement> _none = [];

    private readonly FakeSource _source = new("test", R.Columns, "alarms.view") { Rows = [.. Enumerable.Range(0, 6000).Select(i => new object?[] { null, "Door " + i, null, 1L, 1L, null })] };
    private readonly MemoryTemplates _db = new();
    private readonly TestClock _clock = new(R.Now);
    private readonly Files _files = new();
    private readonly Jobs _jobs = new();
    private readonly People _people = new();
    private readonly ReportQueue _queue = new();
    private readonly TemplateStore _store;
    private readonly ReportService _reports;
    private readonly RunStore _runs;
    private readonly RunService _service;
    private readonly OutputPolicy _policy;
    private readonly ReportExecutor _executor;
    private readonly ReportAudit _audit;

    public RunTests()
    {
        _db.Add(TestIds.User(50).Value, R.Template(new TableBlock("t", R.Data(), Title: R.Text("Doors"))));
        _store = new TemplateStore(_db);
        var executor = R.Executor([_source], _clock);
        var audit = new ReportAudit(executor, new FakeAudit(), new FakeUserNames());
        _reports = new ReportService(_store, executor, new HtmlRenderer(new ReportTexts()), _clock, audit);
        _runs = new RunStore(_db);
        _policy = new OutputPolicy(executor);
        (_executor, _audit) = (executor, audit);
        _service = Service(Environment.GetEnvironmentVariable("WATCHPOINT_PDF_BROWSER") ?? "none");
    }

    private RunService Service(string browser) => new(_reports, _executor, new HtmlRenderer(new ReportTexts()), new CsvRenderer(new ReportTexts()), new XlsxRenderer(new ReportTexts()),
            PdfTests.New(browser), _audit, _queue, _runs, _files, _jobs, _people, _people, _clock,
            new ReportsNode(TestIds.User(99).Value), NullLogger<RunService>.Instance);

    private static RunRequest Request(params ReportFormat[] formats) => new("site.test", _none, formats, "en", "Europe/Paris");

    public void Dispose()
    {
        _reports.Dispose();
        _store.Dispose();
        _queue.Dispose();
        _db.Dispose();
    }

    private async Task<(Guid Run, Task<Result<JsonElement?>> Work)> StartAsync(int user = 1, params ReportFormat[] formats)
    {
        var started = await _service.StartAsync(Request(formats is [] ? [ReportFormat.Csv] : formats), _people.Reader(user), R.Ct);
        return (started.ShouldBeSuccess().Run, _jobs.Work[^1]);
    }

    [Fact]
    public async Task RPT_U_024_The_files_of_a_run_are_stored_for_its_reader()
    {
        var (id, work) = await StartAsync(1, ReportFormat.Csv, ReportFormat.Html, ReportFormat.Xlsx, ReportFormat.Csv);
        var result = (await work).ShouldBeSuccess()!.Value;
        result.GetProperty("run").GetGuid().ShouldBe(id);
        result.GetProperty("outputs").GetArrayLength().ShouldBe(3);

        _files.Stored.Select(f => (f.Info.Name, f.Info.ContentType)).ShouldBe([("Test-report-20261224-200000.html", "text/html"),
            ("Test-report-20261224-200000.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"), ("Test-report-20261224-200000.csv", "text/csv")]);
        _files.Stored.ShouldAllBe(f => f.New.Category == "report.output" && f.New.CreatedBy == TestIds.User(1) && f.New.Retention == TimeSpan.FromDays(90) && f.New.Generated
            && f.New.Metadata!["sources"] == "test" && f.New.InitialReference!.EntityId == id);

        // A page has 5,000 rows, the files for programs all.
        var text = _files.Stored.Select(f => System.Text.Encoding.UTF8.GetString(f.Content)).ToList();
        text[0].ShouldContain("Only the first 5,000 rows are shown.");
        text[2].Split("\r\n").Length.ShouldBe(6002);
        var run = (await _runs.FindAsync(id, R.Ct)).ShouldNotBeNull();
        ((ReportRunStatus)run.Status, run.Rows, run.StartedAt, run.FinishedAt, run.Error).ShouldBe((ReportRunStatus.Succeeded, 6000, R.Now, R.Now, null));
    }

    [Fact]
    public async Task RPT_U_046_A_run_makes_a_PDF_with_its_own_limit_of_rows()
    {
        PdfTests.Browser();
        var (_, work) = await StartAsync(1, ReportFormat.Pdf);
        (await work).ShouldBeSuccess();
        var file = _files.Stored.ShouldHaveSingleItem();
        (file.Info.Name, file.Info.ContentType).ShouldBe(("Test-report-20261224-200000.pdf", "application/pdf"));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(file.Content);
        var text = string.Concat(pdf.GetPages().Select(p => p.Text)).Replace(" ", string.Empty, StringComparison.Ordinal);
        text.ShouldContain("Door1999");
        text.ShouldNotContain("Door2000");
        text.ShouldContain("Onlythefirst2,000rowsareshown.");
    }

    [Fact]
    public async Task RPT_U_047_Without_a_browser_a_PDF_is_refused_at_once()
    {
        var service = Service("none");
        (await service.StartAsync(Request(ReportFormat.Html, ReportFormat.Pdf), _people.Reader(1), R.Ct)).ShouldFailWith("reports.pdf.unavailable").Args["reason"].ShouldBe("not_installed");
        _jobs.Work.ShouldBeEmpty();
        await using var db = _db.CreateDbContext();
        (await db.Runs.AnyAsync(R.Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task RPT_U_010_A_run_has_the_rights_of_the_moment_it_is_made()
    {
        // Another report is being made; meanwhile the first person loses the right, the second is disabled.
        using var place = _queue.Enter(TestIds.User(9)).ShouldBeSuccess();
        await place.WaitAsync(R.Ct);
        var (first, firstWork) = await StartAsync(1);
        var (_, secondWork) = await StartAsync(2);
        ((ReportRunStatus)(await _runs.FindAsync(first, R.Ct))!.Status).ShouldBe(ReportRunStatus.Queued);
        _people.Rights[TestIds.User(1)].Clear();
        _people.Disabled.Add(TestIds.User(2));
        place.Dispose();

        (await firstWork).ShouldFailWith("reports.datasource.forbidden");
        (await secondWork).ShouldFailWith("reports.datasource.forbidden");
        _source.Asked.ShouldBeEmpty();
        _files.Stored.ShouldBeEmpty();
        var run = (await _runs.FindAsync(first, R.Ct))!;
        ((ReportRunStatus)run.Status, run.Error).ShouldBe((ReportRunStatus.Failed, "reports.datasource.forbidden"));
    }

    [Fact]
    public async Task RPT_U_013_One_report_at_a_time_and_nobody_fills_the_queue_alone()
    {
        var asked = new TaskCompletionSource();
        _source.Answer = R.Never(asked);
        var works = new List<Task<Result<JsonElement?>>> { (await StartAsync(1)).Work, (await StartAsync(1)).Work, (await StartAsync(1)).Work };
        await asked.Task.WaitAsync(R.Ct);
        (await _service.StartAsync(Request(ReportFormat.Csv), _people.Reader(1), R.Ct)).ShouldFailWith("reports.busy");
        for (var i = 0; i < 18; i++)
        {
            works.Add((await StartAsync(2 + (i / 3))).Work);
        }

        (await _service.StartAsync(Request(ReportFormat.Csv), _people.Reader(20), R.Ct)).ShouldFailWith("reports.queue_full");
        _source.Asked.Count.ShouldBe(1);

        // The first one's time is up; the others get their turn, each with its own time.
        _source.Answer = null;
        _clock.Advance(_service.Timeout);
        (await works[0]).ShouldFailWith("reports.timeout");
        foreach (var work in works.Skip(1))
        {
            (await work).ShouldBeSuccess();
        }

        _source.MostAtOnce.ShouldBe(1);
        (await (await StartAsync(1)).Work).ShouldBeSuccess();
    }

    [Fact]
    public async Task RPT_U_024_A_wrong_request_is_refused_at_once()
    {
        (await _service.StartAsync(Request(ReportFormat.Csv) with { Template = "site.none" }, _people.Reader(1), R.Ct)).ShouldFailWith("reports.template.not_found");
        (await _service.StartAsync(Request(ReportFormat.Csv) with { Parameters = new Dictionary<string, JsonElement> { ["range"] = R.Json("1") } }, _people.Reader(1), R.Ct)).ShouldFailWith("reports.parameter.invalid");
        (await _service.StartAsync(Request(ReportFormat.Csv) with { TimeZone = "Mars" }, _people.Reader(1), R.Ct)).ShouldFailWith("reports.parameter.invalid");
        (await _runs.ListAsync(null, new PageRequest(10), R.Ct)).ShouldBeSuccess().Items.ShouldBeEmpty();
        _jobs.Work.ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_024_A_file_is_only_for_its_reader_who_still_has_the_rights()
    {
        await (await StartAsync(1)).Work;
        var file = _files.Stored.ShouldHaveSingleItem().Info;
        async Task<bool> CanRead(ICurrentUser user, FileInfo? other = null) => await _policy.CanReadAsync(other ?? file, [], user, R.Ct);
        (await CanRead(new Reader("reports.run", "alarms.view"))).ShouldBeTrue();
        (await CanRead(new Reader("reports.run", "alarms.view") { UserId = TestIds.User(2) })).ShouldBeFalse();
        (await CanRead(new Reader("reports.run"))).ShouldBeFalse();
        (await CanRead(new Reader("alarms.view"))).ShouldBeFalse();

        // A file that does not say what it holds, or holds what does not exist any more, is for nobody.
        (await CanRead(new Reader("reports.run", "alarms.view"), file with { Metadata = new Dictionary<string, string>() })).ShouldBeFalse();
        (await CanRead(new Reader("reports.run", "alarms.view"), file with { Metadata = new Dictionary<string, string> { ["sources"] = "test,gone", ["byPerson"] = "false" } })).ShouldBeFalse();

        // By person it needs the right to see the work of the operators.
        var byPerson = file with { Metadata = new Dictionary<string, string> { ["sources"] = "test", ["byPerson"] = "true" } };
        (await CanRead(new Reader("reports.run", "alarms.view"), byPerson)).ShouldBeFalse();
        (await CanRead(new Reader("reports.run", "alarms.view", "reports.operators"), byPerson)).ShouldBeTrue();
        (await _policy.CanUploadAsync(null, new Reader("reports.run", "alarms.view"), R.Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task RPT_U_025_Runs_are_listed_and_a_restart_ends_those_it_cut()
    {
        for (var i = 0; i < 3; i++)
        {
            await (await StartAsync(1)).Work;
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        await (await StartAsync(2)).Work;
        var page = (await _runs.ListAsync(TestIds.User(1), new PageRequest(2), R.Ct)).ShouldBeSuccess();
        page.Items.Select(r => r.QueuedAt).ShouldBe([R.Now.AddMinutes(2), R.Now.AddMinutes(1)]);
        (await _runs.ListAsync(TestIds.User(1), new PageRequest(2, page.NextCursor), R.Ct)).ShouldBeSuccess().Items.ShouldHaveSingleItem().QueuedAt.ShouldBe(R.Now);
        (await _runs.ListAsync(null, new PageRequest(10), R.Ct)).ShouldBeSuccess().Items.Count.ShouldBe(4);
        (await _runs.ListAsync(null, new PageRequest(10, "x"), R.Ct)).ShouldFailWith("common.cursor.invalid");

        var asked = new TaskCompletionSource();
        _source.Answer = R.Never(asked);
        var (cut, _) = await StartAsync(1);
        await asked.Task.WaitAsync(R.Ct);
        await _runs.CleanAsync(TestIds.User(98).Value, R.Now.AddHours(1), RunService.Retention, R.Ct);
        (await _runs.FindAsync(cut, R.Ct))!.FinishedAt.ShouldBeNull();
        await _runs.CleanAsync(TestIds.User(99).Value, R.Now.AddHours(1), RunService.Retention, R.Ct);
        var run = (await _runs.FindAsync(cut, R.Ct))!;
        ((ReportRunStatus)run.Status, run.Error).ShouldBe((ReportRunStatus.Failed, "reports.interrupted"));
        await _runs.PurgeAsync(R.Now.AddDays(91), RunService.Retention, R.Ct);
        (await _runs.ListAsync(null, new PageRequest(10), R.Ct)).ShouldBeSuccess().Items.ShouldBeEmpty();
    }

    /// <summary>The users 1 to 30, who may see alarms, and the rights of now.</summary>
    private sealed class People : IUserDirectory, IPermissionEvaluator
    {
        public event EventHandler<UserChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public Dictionary<UserId, HashSet<string>> Rights { get; } = Enumerable.Range(1, 30).ToDictionary(n => TestIds.User(n), _ => new HashSet<string> { "alarms.view" });

        public HashSet<UserId> Disabled { get; } = [];

        public Reader Reader(int user) => new([.. Rights[TestIds.User(user)]]) { UserId = TestIds.User(user) };

        public Result<User> Get(UserId id) => new User(id, "u", "U", null, null, "en", null, UserKind.Person, !Disabled.Contains(id), false, AuthSource.Local, null, null, null, null, new HashSet<ClientKind>(), [],
            SessionPolicy.Default, MfaPolicy.NotRequired, null, false, null, null, 1);

        public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(Rights[user.UserId].Contains(permission.Value));

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);

        public Result<User> FindByLogin(string login) => throw new NotSupportedException();

        public Page<User> Query(UserQuery query, PageRequest page) => throw new NotSupportedException();

        public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Jobs : IJobRegistry, IJobProgress
    {
        public List<Task<Result<JsonElement?>>> Work { get; } = [];

        public JobInfo Start(string kind, UserId owner, Func<IJobProgress, CancellationToken, Task<Result<JsonElement?>>> work)
        {
            Work.Add(work(this, CancellationToken.None));
            return new JobInfo(Guid.CreateVersion7(), kind, owner, JobStatus.Running, 0, null, null, null, R.Now, null);
        }

        public void Report(int percent, string? messageKey = null) => percent.ShouldBeInRange(0, 100);

        public JobInfo? Find(Guid id) => throw new NotSupportedException();

        public bool Cancel(Guid id) => throw new NotSupportedException();

        public IDisposable Observe(Action<JobInfo> observer) => throw new NotSupportedException();
    }

    private sealed class Files : IFileStore
    {
        public List<(FileInfo Info, NewFile New, byte[] Content)> Stored { get; } = [];

        public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct)
        {
            using var memory = new MemoryStream();
            await content.CopyToAsync(memory, ct);
            var info = new FileInfo(FileId.From(Guid.CreateVersion7()), file.Name, file.ContentType!, memory.Length, "0", new FileCategory(file.Category, "Reports", 1, new HashSet<string>()), file.CreatedBy, file.CreatedByModule,
                R.Now, null, file.Metadata!, FileState.Available);
            Stored.Add((info, file, memory.ToArray()));
            return info;
        }

        public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();
    }
}
