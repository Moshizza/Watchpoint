using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Export;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Schedules;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Time;
using Watchpoint.Testing.Logging;
using Xunit;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>The export folders (spec RPT §8.6). It is 24 December 2026, 21:00 in Paris.</summary>
public sealed class ExportTests : IDisposable
{
    private static readonly string[] _all = ["reports.run", "reports.schedule", "reports.schedule.manage", "alarms.view"];

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wp-export-");
    private readonly FakeSource _source = new("test", R.Columns, "alarms.view") { Rows = [[null, "Door 1", null, 1L, 1L, null]] };
    private readonly MemoryTemplates _db = new();
    private readonly TestClock _clock = new(R.Now);
    private readonly Files _files = new();
    private readonly People _people = new();
    private readonly FakeAudit _audit = new();
    private readonly Outbox _outbox = new();
    private readonly ReportQueue _queue = new();
    private readonly ScheduleSignal _signal = new();
    private readonly TemplateStore _templates;
    private readonly ReportService _reports;
    private readonly RunStore _runs;
    private readonly RunService _maker;
    private readonly ScheduleStore _store;
    private readonly ScheduleService _service;
    private readonly ReportDelivery _delivery;
    private readonly ExportFolders _folders;
    private readonly ExportWorker _worker;

    public ExportTests()
    {
        foreach (var rights in _people.Rights.Values)
        {
            rights.UnionWith(_all);
        }

        _people.Rights[TestIds.User(2)].Remove("reports.schedule.manage");
        _db.Add(TestIds.User(50).Value, R.Template(new TableBlock("t", R.Data())));
        _templates = new TemplateStore(_db);
        var executor = R.Executor([_source], _clock, new OpeningHours());
        var audit = new ReportAudit(executor, _audit, new FakeUserNames());
        _reports = new ReportService(_templates, executor, new HtmlRenderer(new ReportTexts()), _clock, audit);
        _runs = new RunStore(_db);
        var node = new ReportsNode(TestIds.User(99).Value);
        _maker = new RunService(_reports, executor, new HtmlRenderer(new ReportTexts()), new CsvRenderer(new ReportTexts()), new XlsxRenderer(new ReportTexts()), PdfTests.New("none"), audit, _queue, _runs, _files, new Jobs(),
            _people, _people, _clock, node, NullLogger<RunService>.Instance);
        _store = new ScheduleStore(_db);
        var options = new ExportOptions();
        foreach (var name in new[] { "Backup", "Other", "Gone" })
        {
            options.Folders[name] = PathOf(name);
        }

        options.Folders["Relative"] = "somewhere";
        Directory.CreateDirectory(PathOf("Backup"));
        Directory.CreateDirectory(PathOf("Other"));
        _folders = New(options);
        _service = new ScheduleService(_store, _runs, _reports, executor, new ScheduleTimes(new OpeningHours()), _signal, _people, _people, new FakeUserNames(), _audit, node, _clock, NullLogger<ScheduleService>.Instance, folders: _folders);
        _delivery = new ReportDelivery(_runs, _store, _files, executor, new ReportTexts(), _people, _people, _audit, _clock, NullLogger<ReportDelivery>.Instance, _outbox, new Contacts());
        _worker = Worker(_folders);
    }

    public void Dispose()
    {
        _reports.Dispose();
        _templates.Dispose();
        _queue.Dispose();
        _signal.Dispose();
        _db.Dispose();
        _root.Delete(recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_root.FullName, name.ToLowerInvariant());

    private ExportFolders New(ExportOptions options) => new(Options.Create(options), _clock, NullLogger<ExportFolders>.Instance);

    private ExportWorker Worker(ExportFolders folders) => new(new AlwaysHeldLeaseGate(), _runs, _store, _delivery, folders, _files, _audit, _clock, NullLogger<ExportWorker>.Instance);

    private string[] In(string name) => [.. Directory.GetFileSystemEntries(PathOf(name)).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)];

    private static ScheduleDocument To(string folder, string name = "Every morning", string pattern = ExportNames.Default, params int[] recipients) => new(name, "site.test", new() { ["range"] = R.Json("""{"relative":"yesterday"}""") },
        new CronTrigger("0 6 * * *"), [ReportFormat.Csv, ReportFormat.Html], null, "Europe/Paris", [.. recipients.Select(n => TestIds.User(n).Value)], Export: new ScheduleExport(folder, pattern));

    private async Task<Schedule> CreateAsync(ScheduleDocument document, int user = 9) => (await _service.CreateAsync(document, true, _people.Reader(user), R.Ct)).ShouldBeSuccess();

    /// <summary>Makes the reports of the schedules at the same time of the next day.</summary>
    private async Task MakeAsync(params Schedule[] schedules)
    {
        _clock.Advance(TimeSpan.FromDays(1));
        foreach (var schedule in schedules)
        {
            await _service.DueAsync(schedule.Id, new ScheduleDue(_clock.GetUtcNow(), _clock.GetUtcNow(), false), R.Ct);
        }

        while (await _runs.NextScheduledAsync(R.Ct) is { } run)
        {
            await _maker.MakeAsync(run, R.Ct);
        }
    }

    private async Task ExportAsync(ExportWorker? worker = null)
    {
        await (worker ?? _worker).RoundAsync(R.Ct);
        await (worker ?? _worker).IdleAsync();
    }

    private async Task<string?> ProblemOf(Schedule schedule) => (await _store.FindAsync(schedule.Id, R.Ct))!.Problem;

    private static ExportFile File(string name, string content, string extension = ".csv") => new(name, extension, _ => Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content))));

    [Theory]
    [InlineData("{schedule} {date}", "Night shift", "Night shift 2026-12-24")]
    [InlineData("{template}_{date}_{time}", "x", "site.test_2026-12-24_2100")]
    [InlineData("{schedule}", "../../etc/passwd", "-.-etc-passwd")]
    [InlineData("{schedule}", "..\\..\\Windows\\win.ini", "-.-Windows-win.ini")]
    [InlineData("{schedule}", "C:\\x:stream", "C-x-stream")]
    [InlineData("{schedule}", "/", "-")]
    [InlineData("{schedule}", "...", "report")]
    [InlineData("{schedule}", " .hidden. . ", "hidden")]
    [InlineData("{schedule}", "nul", "_nul")]
    [InlineData("{schedule}", "COM1.log", "_COM1.log")]
    [InlineData("{schedule}", "lpt9 .x", "_lpt9 .x")]
    [InlineData("{schedule}", "a\0b\nc\u202Ed", "a-b-c-d")]
    [InlineData("{schedule}", "<|>?*\"", "-")]
    [InlineData("{schedule}", "\ud800x", "-x")]
    [InlineData("{schedule}", "~root $HOME %TEMP%", "-root -HOME -TEMP-")]
    [InlineData("{schedule}", "{date}", "-date-")]
    [InlineData("{schedule}", "تقرير الليل", "تقرير الليل")]
    [InlineData("Équipe {date}", "x", "Équipe 2026-12-24")]
    public void RPT_U_038_A_pattern_becomes_one_name_that_stays_in_the_folder(string pattern, string schedule, string expected)
    {
        var name = ExportNames.Of(pattern, schedule, "site.test", new DateTime(2026, 12, 24, 21, 0, 0));
        name.ShouldBe(expected);
        Path.GetFullPath(Path.Combine(_root.FullName, name + ".csv")).ShouldBe(Path.Combine(_root.FullName, name + ".csv"));
    }

    [Fact]
    public void RPT_U_038_A_long_name_is_cut_with_room_for_a_number()
    {
        foreach (var letter in new[] { "a", "é", "ت", "語" })
        {
            var name = ExportNames.Of("{schedule}", string.Concat(Enumerable.Repeat(letter, 400)), "t", default);
            System.Text.Encoding.UTF8.GetByteCount(name).ShouldBeInRange(190, 200);
        }
    }

    [Theory]
    [InlineData("{schedule}", true)]
    [InlineData("Report (1), {date}", true)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("../{date}", false)]
    [InlineData("a\\{date}", false)]
    [InlineData("C:{date}", false)]
    [InlineData("{owner}", false)]
    [InlineData("{date", false)]
    [InlineData("date}", false)]
    public void RPT_U_038_A_pattern_with_anything_else_is_refused(string pattern, bool valid) => ExportNames.IsValid(pattern).ShouldBe(valid);

    [Fact]
    public async Task RPT_U_038_Only_who_manages_the_schedules_chooses_a_folder_of_the_settings()
    {
        async Task Refused(ScheduleDocument document, string code, int user = 9) => (await _service.CreateAsync(document, true, _people.Reader(user), R.Ct)).ShouldFailWith(code);
        await Refused(To("Backup"), "common.forbidden", 2);
        await Refused(To("/etc"), "reports.export.folder_not_allowed");
        await Refused(To(""), "reports.export.folder_not_allowed");
        await Refused(To("Backup", pattern: "../{date}"), "common.validation.failed");
        await Refused(To("Backup") with { Export = null }, "common.validation.failed");
        await CreateAsync(To("backup"));
    }

    [Fact]
    public async Task RPT_U_076_The_report_of_the_owner_is_in_the_folder_once_and_in_the_audit_trail()
    {
        var schedule = await CreateAsync(To("Backup", recipients: 1));
        await MakeAsync(schedule);
        await ExportAsync();
        await ExportAsync();

        In("Backup").ShouldBe(["Every morning 2026-12-25.csv", "Every morning 2026-12-25.html"]);
        var mine = _files.Stored.Single(f => f.New.CreatedBy == TestIds.User(9) && f.Info.Name.EndsWith(".csv", StringComparison.Ordinal));
        (await System.IO.File.ReadAllBytesAsync(Path.Combine(PathOf("Backup"), "Every morning 2026-12-25.csv"), R.Ct)).ShouldBe(mine.Content);
        var entry = _audit.Written.Single(r => r.Action.Value == "reports.exported");
        var details = entry.Details!.Value.GetRawText();
        details.ShouldContain("Backup");
        details.ShouldContain("Every morning 2026-12-25.csv");
        details.ShouldNotContain(_root.FullName, customMessage: "the path is only in the settings");
        (await ProblemOf(schedule)).ShouldBeNull();

        // The user has a report of their own and a message, as without a folder.
        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.ShouldHaveSingleItem().Kind.ShouldBe(NotificationKind.ReportReady);
    }

    [Fact]
    public async Task RPT_U_076_Nothing_is_overwritten_and_nothing_is_written_twice()
    {
        await System.IO.File.WriteAllTextAsync(Path.Combine(PathOf("Backup"), "a.csv"), "theirs", R.Ct);
        async Task<IReadOnlyList<string>> Write(string content)
        {
            var (files, problem) = await _folders.PrepareAsync("Backup", [File("a", content)], R.Ct);
            problem.ShouldBeNull();
            if (files!.Count == 0)
            {
                return [];
            }

            In("Backup").ShouldAllBe(n => !n.EndsWith(".csv", StringComparison.Ordinal) || !System.IO.File.ReadAllText(Path.Combine(PathOf("Backup"), n)).Contains(content), "not before it is complete");
            return (await _folders.CommitAsync("Backup", files, R.Ct)).Names!;
        }

        (await Write("one")).ShouldBe(["a (2).csv"]);
        (await Write("two")).ShouldBe(["a (3).csv"]);
        (await Write("one")).ShouldBeEmpty("it is there: a node that stopped had written it");
        In("Backup").ShouldBe(["a (2).csv", "a (3).csv", "a.csv"]);
        (await System.IO.File.ReadAllTextAsync(Path.Combine(PathOf("Backup"), "a.csv"), R.Ct)).ShouldBe("theirs");

        // The name is taken by somebody else in the moment between.
        var (prepared, _) = await _folders.PrepareAsync("Backup", [File("b", "mine")], R.Ct);
        await System.IO.File.WriteAllTextAsync(Path.Combine(PathOf("Backup"), "b.csv"), "theirs", R.Ct);
        (await _folders.CommitAsync("Backup", prepared!, R.Ct)).Names.ShouldBe(["b (2).csv"]);
        (await System.IO.File.ReadAllTextAsync(Path.Combine(PathOf("Backup"), "b.csv"), R.Ct)).ShouldBe("theirs");
    }

    [Fact]
    public async Task RPT_U_076_A_link_to_another_place_is_not_followed()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // A link needs a right there.
        }

        System.IO.File.CreateSymbolicLink(Path.Combine(PathOf("Backup"), "a.csv"), Path.Combine(PathOf("Other"), "not-there"));
        var (files, _) = await _folders.PrepareAsync("Backup", [File("a", "x")], R.Ct);
        (await _folders.CommitAsync("Backup", files!, R.Ct)).Names.ShouldBe(["a (2).csv"]);
        In("Other").ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_077_A_folder_that_is_gone_is_told_to_every_owner_and_holds_nothing_else_up()
    {
        var gone = await CreateAsync(To("Gone", "First", recipients: 1));
        var also = await CreateAsync(To("Gone", "Second"), 3);
        var other = await CreateAsync(To("Other", "Third"));
        await MakeAsync(gone, also, other);
        await ExportAsync();
        In("Other").Length.ShouldBe(2);
        foreach (var schedule in new[] { gone, also })
        {
            (await ProblemOf(schedule)).ShouldBe("reports.export.folder_missing");
        }

        _folders.Problems.ShouldContain(("Gone", "reports.export.folder_missing"));
        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.Count(s => s.Kind == NotificationKind.ReportReady).ShouldBe(1);
        _outbox.Sent.Where(s => s.Kind == NotificationKind.ReportFailed).Select(s => s.Recipients.Single()).ShouldBe([new RecipientRef.User(TestIds.User(9)), new RecipientRef.User(TestIds.User(3))], ignoreOrder: true);
        _audit.Written.Count(r => r.Action.Value == "reports.exported").ShouldBe(1, "nothing left the application for the folder that is gone");

        // It is back: written within five minutes, and the schedules have no problem any more.
        Directory.CreateDirectory(PathOf("Gone"));
        await ExportAsync();
        In("Gone").ShouldBeEmpty("left alone for a while");
        _clock.Advance(ExportWorker.Pause);
        await ExportAsync();
        In("Gone").Length.ShouldBe(4);
        (await ProblemOf(gone)).ShouldBeNull();
        (await ProblemOf(also)).ShouldBeNull();
        await _folders.CheckAsync([], R.Ct);
        _folders.Problems.ShouldContain(("Gone", null));
    }

    [Fact]
    public async Task RPT_U_077_After_a_day_a_report_is_given_up()
    {
        var schedule = await CreateAsync(To("Gone"));
        await MakeAsync(schedule);
        await ExportAsync();
        (await _runs.ToExportAsync(R.Ct)).Count.ShouldBe(1);
        _clock.Advance(ReportDelivery.GiveUp + TimeSpan.FromMinutes(1));
        await ExportAsync();
        (await _runs.ToExportAsync(R.Ct)).ShouldBeEmpty();
        (await ProblemOf(schedule)).ShouldBe("reports.export.folder_missing");
    }

    [Fact]
    public async Task RPT_U_077_A_folder_that_does_not_answer_costs_its_time_limit_once()
    {
        var hangs = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = _folders.PrepareAsync("Backup", [new ExportFile("a", ".csv", _ =>
        {
            asked.SetResult();
            return hangs.Task;
        })], R.Ct);
        await asked.Task.WaitAsync(R.Ct);
        await Eventually.UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            return slow.IsCompleted;
        }, TimeSpan.FromSeconds(10), "the limit ends it", ct: R.Ct);
        (await slow).Problem.ShouldBe("reports.export.too_slow");
        _folders.Problems.ShouldContain(("Backup", "reports.export.too_slow"));

        // Nobody else waits for it, and the other folders work.
        (await _folders.PrepareAsync("Backup", [File("b", "x")], R.Ct)).Problem.ShouldBe("reports.export.too_slow");
        (await _folders.PrepareAsync("Other", [File("b", "x")], R.Ct)).Problem.ShouldBeNull();

        // It answers after all: what was not wanted any more leaves nothing behind.
        hangs.SetResult(new MemoryStream([1]));
        await Eventually.UntilAsync(async () => (await _folders.PrepareAsync("Backup", [File("b", "x")], R.Ct)).Files is { } files && files.Count == 1, TimeSpan.FromSeconds(10), "it is used again", ct: R.Ct);
        Directory.GetFiles(PathOf("Backup")).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(28, "reports.export.full")]
    [InlineData(122, "reports.export.full")]
    [InlineData(unchecked((int)0x80070070), "reports.export.full")]
    [InlineData(30, "reports.export.not_writable")]
    [InlineData(5, "reports.export.failed")]
    public void RPT_U_077_What_the_system_says_is_told_in_words(int code, string problem) => ExportFolders.ProblemOf(new IOException("x", code)).ShouldBe(problem);

    [Fact]
    public async Task RPT_U_077_The_log_says_why()
    {
        using var logs = new LogCollector();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var folders = new ExportFolders(Options.Create(new ExportOptions { Folders = { ["Backup"] = PathOf("Backup"), ["Gone"] = PathOf("Gone") } }), _clock, factory.CreateLogger<ExportFolders>());
        (await folders.PrepareAsync("Gone", [File("b", "x")], R.Ct)).Problem.ShouldBe("reports.export.folder_missing");
        var (files, _) = await folders.PrepareAsync("Backup", [File(new string('x', 300), "x")], R.Ct); // Longer than a file system takes.
        (await folders.CommitAsync("Backup", files!, R.Ct)).Problem.ShouldBe("reports.export.failed");

        var said = logs.WithEventId(3282).ToList();
        said.Count.ShouldBe(2);
        said[0].Exception.ShouldBeOfType<DirectoryNotFoundException>().Message.ShouldContain(PathOf("Gone"));
        said[1].Exception.ShouldBeAssignableTo<IOException>();
    }

    [Fact]
    public async Task RPT_U_077_The_check_names_the_folders_of_the_settings_and_those_a_schedule_misses()
    {
        await _folders.CheckAsync(["Backup", "Elsewhere"], R.Ct);
        _folders.Problems.ShouldBe([("Backup", null), ("Gone", "reports.export.folder_missing"), ("Other", null), ("Relative", "reports.export.folder_missing"), ("Elsewhere", "reports.export.folder_not_allowed")]);
        In("Backup").ShouldBeEmpty();
        ExportFolders.ProblemOf(new UnauthorizedAccessException()).ShouldBe("reports.export.not_writable");
    }

    [Fact]
    public async Task RPT_U_078_A_node_without_the_folder_says_so_and_the_next_node_writes()
    {
        var schedule = await CreateAsync(To("Backup"));
        await MakeAsync(schedule);
        var without = Worker(New(new ExportOptions()));
        await ExportAsync(without);
        (await ProblemOf(schedule)).ShouldBe("reports.export.folder_not_allowed");
        await ExportAsync();
        In("Backup").Length.ShouldBe(2);
        (await ProblemOf(schedule)).ShouldBeNull();
    }

    [Fact]
    public async Task RPT_U_078_What_a_node_left_behind_is_removed_after_a_day()
    {
        var old = Path.Combine(PathOf("Backup"), ".watchpoint-old.tmp");
        await System.IO.File.WriteAllTextAsync(old, "half", R.Ct);
        System.IO.File.SetLastWriteTimeUtc(old, _clock.GetUtcNow().UtcDateTime.AddDays(-2));
        var young = Path.Combine(PathOf("Backup"), ".watchpoint-young.tmp");
        await System.IO.File.WriteAllTextAsync(young, "half", R.Ct);
        System.IO.File.SetLastWriteTimeUtc(young, _clock.GetUtcNow().UtcDateTime);
        await _folders.PrepareAsync("Backup", [], R.Ct);
        In("Backup").ShouldBe([".watchpoint-young.tmp"]);
    }

    [Fact]
    public async Task RPT_U_079_A_report_with_sensitive_data_or_about_persons_does_not_go_to_a_folder()
    {
        _source.Sensitive = true;
        (await _service.CreateAsync(To("Backup"), true, _people.Reader(9), R.Ct)).ShouldFailWith("reports.delivery.personal_data_external");

        // One that became so later: when it is due, and after it was made.
        _source.Sensitive = false;
        var schedule = await CreateAsync(To("Backup", recipients: 1));
        _source.Sensitive = true;
        await MakeAsync(schedule);
        (await _runs.ToExportAsync(R.Ct)).ShouldBeEmpty();
        (await ProblemOf(schedule)).ShouldBe("reports.delivery.personal_data_external");
        _source.Sensitive = false;
        await MakeAsync(schedule);
        _source.Sensitive = true;
        await ExportAsync();
        In("Backup").ShouldBeEmpty();
        (await ProblemOf(schedule)).ShouldBe("reports.delivery.personal_data_external");
        (await _runs.ToExportAsync(R.Ct)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("reports.schedule.manage")]
    [InlineData("alarms.view")]
    public async Task RPT_U_079_The_owner_needs_the_rights_until_it_is_written(string lost)
    {
        var schedule = await CreateAsync(To("Backup"));
        await MakeAsync(schedule);
        _people.Rights[TestIds.User(9)].Remove(lost);
        await ExportAsync();
        In("Backup").ShouldBeEmpty();
        (await ProblemOf(schedule)).ShouldBe("reports.schedule.owner_rights");
    }
}
