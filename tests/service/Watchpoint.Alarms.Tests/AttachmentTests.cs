using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Storage.Contracts;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Alarms.Tests;

/// <summary>The files of comments on alarms (spec ALM §7.5).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class AttachmentTests : AlarmRig
{
    private static readonly UserId _me = _op.User!.Value;
    private readonly FakeFiles _files = new();
    private readonly FakeHistory _history = new();
    private readonly FakeTimeProvider _time = new(_t0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AlarmAttachmentPolicy Policy => new(_runtime, _rights, _history, _history, _files);

    private AlarmService Service(bool files = true) =>
        new(_runtime, new FakeOperations(new AlarmActionHandler(_runtime, _rights, _time), _partitions), _rights, _time, files ? _files : null, files ? _files : null);

    private void Hold(params string[] permissions) => _granted.Grants = (_, permission, _) => new AlarmRight(permissions.Contains(permission));

    [Fact]
    public async Task ALM_U_248_A_comment_takes_only_files_its_author_sent_for_this_alarm()
    {
        var alarm = Raise(Load(), Ids.D1);
        var other = Raise(Load("other"), Ids.D2);
        var mine = _files.Add(alarm.Id, _me);
        var service = Service();

        (await service.CommentAsync(alarm.Id, _op, "seen", [mine], Ct)).IsSuccess.ShouldBeTrue();
        var records = _partitions.Records.Count;

        // One entry for each file that is refused, and the same one whatever the reason.
        FileId[] bad =
        [
            _files.Add(other.Id, _me), _files.Add(alarm.Id, UserId.New()), _files.Add(alarm.Id, _me, category: "report.output"),
            _files.Add(alarm.Id, _me, state: FileState.Quarantined), _files.Add(null, _me), FileId.New(),
            _files.Add(alarm.Id, _me, _t0.AddDays(-6)),
        ];
        var refused = (await service.CommentAsync(alarm.Id, _op, "seen", [mine, .. bad], Ct)).Error;
        refused.Kind.ShouldBe(ErrorKind.Validation);
        refused.FieldErrors!.Select(f => f.Path).ShouldBe(Enumerable.Range(1, bad.Length).Select(i => $"/attachments/{i}"));
        refused.FieldErrors!.Select(f => f.Code.Value).Distinct().ShouldBe([AlarmErrors.AttachmentInvalid]);

        // Younger than six days: the daily round looks at those of seven, and may not know the comment yet.
        AlarmAttachments.MaxWait.ShouldBeLessThan(AlarmAttachmentCleaner.MinAge);
        (await service.CommentAsync(alarm.Id, _op, "seen", [_files.Add(alarm.Id, _me, _t0.AddDays(-6).AddMinutes(1))], Ct)).IsSuccess.ShouldBeTrue();
        records = _partitions.Records.Count;

        // At most ten.
        FileId[] ten = [.. Enumerable.Range(0, 10).Select(_ => _files.Add(alarm.Id, _me))];
        (await service.CommentAsync(alarm.Id, _op, "seen", [.. ten, mine], Ct)).Error.FieldErrors!.ShouldHaveSingleItem().Path.ShouldBe("/attachments");
        _partitions.Records.Count.ShouldBe(records, "nothing was written");
        (await service.CommentAsync(alarm.Id, _op, "seen", ten, Ct)).IsSuccess.ShouldBeTrue();

        // Without the files module there is no file to name.
        (await Service(files: false).CommentAsync(alarm.Id, _op, "seen", [mine], Ct)).Error.Code.Value.ShouldBe(AlarmErrors.AttachmentInvalid);
        (await Service(files: false).CommentAsync(alarm.Id, _op, "seen", [], Ct)).IsSuccess.ShouldBeTrue();

        // The right to comment is asked first: files are not looked at for whoever does not hold it.
        Hold("alarms.view");
        _files.Asked = 0;
        (await service.CommentAsync(alarm.Id, _op, "seen", bad, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        _files.Asked.ShouldBe(0);
    }

    [Fact]
    public async Task ALM_U_249_Whoever_may_comment_sends_and_whoever_sees_the_alarm_opens()
    {
        var alarm = Raise(Load(policy: new LifecyclePolicy(AllowCloseWhileActive: true)), Ids.D1);
        var user = new LiveOrderTests.User();
        var target = new UploadTarget("alarms", "alarm", alarm.Id.Value, "attachment");
        var file = (await _files.GetInfoAsync(_files.Add(alarm.Id, UserId.New()), Ct)).Value;
        var used = await _files.GetAsync(file.Id, Ct);

        async Task<(bool Send, bool Open, bool Delete)> MayAsync() => (await Policy.CanUploadAsync(target, user, Ct), await Policy.CanReadAsync(file, used, user, Ct), await Policy.CanDeleteAsync(file, used, user, Ct));

        Hold("alarms.view", "alarms.comment");
        (await MayAsync()).ShouldBe((true, true, false));
        Hold("alarms.view");
        (await MayAsync()).ShouldBe((false, true, false));
        Hold("alarms.comment");
        (await MayAsync()).ShouldBe((false, false, false));

        // A file is sent for one open alarm.
        Hold("alarms.view", "alarms.comment");
        (await Policy.CanUploadAsync(null, user, Ct)).ShouldBeFalse();
        (await Policy.CanUploadAsync(target with { EntityId = Guid.NewGuid() }, user, Ct)).ShouldBeFalse();
        (await Policy.CanUploadAsync(target with { EntityType = "alarm-rule" }, user, Ct)).ShouldBeFalse();
        (await Policy.CanReadAsync(file, [], user, Ct)).ShouldBeFalse();

        // Nothing is sent for a closed alarm; what it has is still opened.
        _granted.Grants = (_, _, _) => new AlarmRight(true);
        (await _service.AcknowledgeAsync(alarm.Id, _op, Ct)).IsSuccess.ShouldBeTrue();
        (await _service.CloseAsync(alarm.Id, _op, "done", Ct)).IsSuccess.ShouldBeTrue();
        (await MayAsync()).ShouldBe((false, true, false));
    }

    [Fact]
    public async Task ALM_U_250_The_files_of_a_closed_alarm_open_for_whoever_sees_it_in_the_history()
    {
        var user = new LiveOrderTests.User();
        var closed = AlarmId.New();
        var file = (await _files.GetInfoAsync(_files.Add(closed, _me), Ct)).Value;
        var used = await _files.GetAsync(file.Id, Ct);

        // However long the alarm was open before its file was sent; the reader is asked for its exact time.
        foreach (var raised in new[] { _t0.AddHours(-1), _t0.AddDays(-1500) })
        {
            _history.Alarms[closed] = raised;
            _history.Visible = true;
            (await Policy.CanReadAsync(file, used, user, Ct)).ShouldBeTrue();
            (_history.Asked!.From, _history.Asked.To).ShouldBe((raised, raised.AddMilliseconds(1)));
            _history.Visible = false;
            (await Policy.CanReadAsync(file, used, user, Ct)).ShouldBeFalse();
        }

        // Without an answer of the history nothing is opened.
        _history.Visible = true;
        _history.Fails = true;
        (await Policy.CanReadAsync(file, used, user, Ct)).ShouldBeFalse();
        _history.Fails = false;
        _history.Alarms.Clear();
        (await Policy.CanReadAsync(file, used, user, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task ALM_U_251_The_daily_round_lets_go_of_what_no_comment_names_and_of_what_the_history_no_longer_has()
    {
        var open = Raise(Load(), Ids.D1).Id;
        var unwritten = Raise(Load("other"), Ids.D2).Id;
        var (closed, gone) = (AlarmId.New(), AlarmId.New());
        _history.Alarms[open] = _t0;
        _history.Alarms[closed] = _t0.AddDays(-40);
        var old = _t0.AddDays(-39);
        FileId[] files =
        [
            _files.Add(open, _me, old), _files.Add(open, _me, old), _files.Add(open, _me, _t0.AddDays(-6)),
            _files.Add(closed, _me, old), _files.Add(closed, _me, old),
            _files.Add(gone, _me, old), _files.Add(gone, _me, old),
            _files.Add(unwritten, _me, old),
        ];
        _history.Named.AddRange([files[0], files[3], files[5]]);

        // A picture that an action of the alarm took stays with it, although no comment names it.
        FileId[] pictures = [_files.Add(open, _me, old, AlarmAttachments.PictureCategory), _files.Add(closed, _me, old, AlarmAttachments.PictureCategory), _files.Add(gone, _me, old, AlarmAttachments.PictureCategory)];
        var alone = AlarmId.New();
        var last = _files.Add(alone, _me, old, AlarmAttachments.PictureCategory);
        var cleaner = new AlarmAttachmentCleaner(_runtime, new AlwaysHeldLeaseGate(), _time, NullLogger<AlarmAttachmentCleaner>.Instance, _history, _files, _files);

        async Task<bool[]> UsedAsync() => [.. await Task.WhenAll(files.Select(async f => (await _files.GetAsync(f, Ct)).Count > 0))];

        // The history does not answer: nothing is known, nothing is let go.
        _history.Fails = true;
        (await cleaner.CleanAsync(Ct)).ShouldBe(0);
        (await UsedAsync()).ShouldAllBe(u => u);

        // An open alarm the history does not have yet keeps everything.
        _history.Fails = false;
        (await cleaner.CleanAsync(Ct)).ShouldBe(6);
        (await Task.WhenAll(pictures.Append(last).Select(async f => (await _files.GetAsync(f, Ct)).Count > 0))).ShouldBe([true, true, false, false]);
        (await UsedAsync()).ShouldBe([true, false, true, true, false, false, false, true]);
        (await cleaner.CleanAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task ALM_U_252_Only_so_many_files_of_a_person_wait_for_a_comment()
    {
        var alarm = Raise(Load(), Ids.D1).Id;
        var user = new LiveOrderTests.User();
        var target = new UploadTarget("alarms", "alarm", alarm.Value);
        async Task<Error?> RefusedAsync() => await Policy.RefuseUploadAsync(target, user, Ct);
        _history.Alarms[alarm] = _t0;

        // Those of others, and those for another alarm, do not count.
        for (var i = 0; i < 19; i++)
        {
            _files.Add(alarm, user.UserId);
            _files.Add(alarm, UserId.New());
            _files.Add(AlarmId.New(), user.UserId);
        }

        (await RefusedAsync()).ShouldBeNull();
        var last = _files.Add(alarm, user.UserId);
        var refused = (await RefusedAsync()).ShouldNotBeNull();
        (refused.Kind, refused.Code.Value, refused.Args["max"]).ShouldBe((ErrorKind.Conflict, AlarmErrors.AttachmentsWaiting, 20));

        // One that a comment names no longer waits; without an answer of the history all of them do.
        _history.Named.Add(last);
        (await RefusedAsync()).ShouldBeNull();
        _history.Fails = true;
        (await RefusedAsync()).ShouldNotBeNull();
    }

    [Fact]
    public async Task ALM_U_253_The_files_of_a_closed_alarm_keep_to_the_window_of_the_history()
    {
        var user = new LiveOrderTests.User();
        _granted.Sights[user.UserId] = [new AlarmSight(null, true, 1, 1000)];
        using var rules = new AlarmRuleService(new InMemoryAlarmRuleStore(), _h.Compiler, new RuleSet(), _h.Overrides);
        var closed = AlarmId.New();
        _history.Alarms[closed] = _t0.AddDays(-10);
        var file = (await _files.GetInfoAsync(_files.Add(closed, _me), Ct)).Value;
        var used = await _files.GetAsync(file.Id, Ct);
        ValueTask<bool> OpensAsync(DateTimeOffset? oldest) => new AlarmAttachmentPolicy(_runtime, _rights, _history,
            new AlarmHistoryReader(_history, rules, _granted, _rights, _bands, new Window(oldest)), _files).CanReadAsync(file, used, user, Ct);

        (await OpensAsync(null)).ShouldBeTrue();
        (await OpensAsync(_t0.AddDays(-11))).ShouldBeTrue();
        (await OpensAsync(_t0.AddDays(-9))).ShouldBeFalse();
    }

    [Fact]
    public async Task ALM_U_261_The_photo_of_a_procedure_step_is_a_file_of_the_alarm()
    {
        var step = new ProcedureStep("photo", ProcedureStepKind.Input, LocalizedName.Of("Photo"), true, JsonDocument.Parse("""{ "type": "photo" }""").RootElement, null);
        var procedure = (await _procedures.SaveAsync(new Procedure(default, LocalizedName.Of("Door"), [step], 0), create: true, Ct)).Value;
        _h.Environment.Procedures.Add(procedure.Id);
        var alarm = Raise(Use(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()), key: "photo") with { Procedure = procedure.Id }), Ids.D1);
        var service = Service();
        Task<Result> AnswerAsync(string value) => service.AnswerProcedureStepAsync(alarm.Id, _op, "photo", new ProcedureAnswer(value), Ct);

        // Whoever answers the steps sends the photo, also without the right to comment.
        var user = new LiveOrderTests.User();
        Hold("alarms.view", "alarms.acknowledge");
        (await Policy.CanUploadAsync(new UploadTarget("alarms", "alarm", alarm.Id.Value), user, Ct)).ShouldBeTrue();

        (await AnswerAsync("door.jpg")).Error.Code.Value.ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        foreach (var bad in new[] { _files.Add(alarm.Id, UserId.New()), _files.Add(AlarmId.New(), _me), _files.Add(alarm.Id, _me, _t0.AddDays(-6)), FileId.New() })
        {
            var refused = (await AnswerAsync(bad.ToString())).Error.FieldErrors!.ShouldHaveSingleItem();
            (refused.Path, refused.Code.Value).ShouldBe(("/value", AlarmErrors.AttachmentInvalid));
        }

        var photo = _files.Add(alarm.Id, _me);
        (await AnswerAsync(photo.ToString())).IsSuccess.ShouldBeTrue();
        _runtime.Find(alarm.Id)!.ProcedureAnswers["photo"].Value.ShouldBe(photo.ToString());

        // The timeline names it as a comment names its files, so that it stays.
        AlarmAttachments.Named([new AlarmTimelineEntry(_t0, Guid.NewGuid(), "alarm.procedureAnswered", null, null, null,
            JsonSerializer.SerializeToElement(new { detail = new { step = "photo", answer = photo.ToString(), attachments = new[] { photo.ToString() } } }))]).ShouldBe([photo]);

        // The right comes first: files are not looked at for whoever does not hold it.
        Hold("alarms.view", "alarms.comment");
        _files.Asked = 0;
        (await AnswerAsync(photo.ToString())).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        _files.Asked.ShouldBe(0);
    }

    private sealed record Window(DateTimeOffset? OldestShown) : IHistoryWindow;

    private sealed class FakeFiles : IFileStore, IFileReferences
    {
        private readonly Dictionary<FileId, FileInfo> _all = [];
        private readonly List<FileRef> _references = [];

        public int Asked { get; set; }

        public FileId Add(AlarmId? alarm, UserId by, DateTimeOffset? at = null, string category = AlarmAttachments.Category, FileState state = FileState.Available)
        {
            var id = FileId.New();
            _all[id] = new FileInfo(id, "photo.png", "image/png", 1, new string('0', 64), new FileCategory(category, "alarms", 1, new HashSet<string>()), by, null, at ?? _t0, null,
                new Dictionary<string, string>(), state);
            if (alarm is { } a)
            {
                _references.Add(new FileRef(id, AlarmAttachments.OwnerModule, AlarmAttachments.EntityType, a.Value, "attachment"));
            }

            return id;
        }

        public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult<Result<FileInfo>>(_all.TryGetValue(id, out var file) ? file : Error.NotFound(FileErrors.FileNotFound, ("id", id.ToString())));
        }

        public Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FileInfo>>([.. _all.Values.Where(f => f.Category.Code == category)]);

        public Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct) => Task.FromResult<IReadOnlyList<FileRef>>([.. _references.Where(r => r.File == file)]);

        public Task<Result> ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references, DbConnection? connection, DbTransaction? transaction, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> AddAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileInfo>> FilesOfAsync(string ownerModule, string entityType, Guid entityId, CancellationToken ct) => Task.FromResult<IReadOnlyList<FileInfo>>(
            [.. _references.Where(r => r.OwnerModule == ownerModule && r.EntityType == entityType && r.EntityId == entityId).Select(r => _all[r.File]).Where(f => f.State == FileState.Available)]);

        public Task<Result> RemoveAsync(FileRef reference, CancellationToken ct)
        {
            _references.Remove(reference);
            return Task.FromResult(Result.Success());
        }
    }

    /// <summary>The history, and the history as one reader sees it.</summary>
    private sealed class FakeHistory : IHistoryQueries, IAlarmHistoryReader
    {
        public Dictionary<AlarmId, DateTimeOffset> Alarms { get; } = [];

        /// <summary>Gets the files the comment of every alarm names.</summary>
        public List<FileId> Named { get; } = [];

        public bool Visible { get; set; } = true;

        public bool Fails { get; set; }

        /// <summary>Gets what the reader was asked last.</summary>
        public AlarmHistoryQuery? Asked { get; private set; }

        public IReadOnlyList<(string Name, int From)> Bands => [];

        public Task<Result<Page<AlarmHistoryRow>>> QueryAlarmsAsync(AlarmHistoryQuery query, PageRequest page, CancellationToken ct)
        {
            if (Fails)
            {
                return Task.FromResult<Result<Page<AlarmHistoryRow>>>(Error.Create(ErrorKind.Unavailable, "history.unavailable"));
            }

            (query.To - query.From).ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(366));
            var id = query.Id!.Value;
            return Task.FromResult<Result<Page<AlarmHistoryRow>>>(new Page<AlarmHistoryRow>(
                Alarms.TryGetValue(id, out var at) && at >= query.From && at < query.To
                    ? [new AlarmHistoryRow(id.Value, at, Guid.NewGuid(), "rule", 1, null, null, null, null, AlarmHistoryState.Closed, 1, 1, 1, at, null, null, null, at, null, null, 0, null)]
                    : [],
                null));
        }

        public Task<Result<Page<AlarmHistoryRow>>> QueryAsync(ICurrentUser reader, AlarmHistoryQuery query, PageRequest page, CancellationToken ct)
        {
            Asked = query;
            return Visible ? QueryAlarmsAsync(query, page, ct) : Task.FromResult<Result<Page<AlarmHistoryRow>>>(new Page<AlarmHistoryRow>([], null));
        }

        public LocalizedName? RuleName(string ruleKey) => null;

        public Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> StatsAsync(ICurrentUser reader, AlarmStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<Page<JournalEvent>>> QueryEventsAsync(EventQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

        /// <summary>The first record may be a little younger than the alarm.</summary>
        public Task<Result<IReadOnlyList<AlarmTimelineEntry>>> GetAlarmTimelineAsync(AlarmId id, CancellationToken ct) => Task.FromResult<Result<IReadOnlyList<AlarmTimelineEntry>>>(
            Fails ? Error.Create(ErrorKind.Unavailable, "history.unavailable")
            : Alarms.TryGetValue(id, out var at) ?
                new List<AlarmTimelineEntry>
                {
                    new(at.AddHours(2), Guid.NewGuid(), "alarm.raised", null, null, null, default),
                    new(at.AddHours(3), Guid.NewGuid(), "alarm.commented", null, null, null, JsonSerializer.SerializeToElement(new { state = "active", detail = new { text = "seen", attachments = Named.Select(f => f.ToString()) } })),
                }
            : new List<AlarmTimelineEntry>());

        public Task<Result<Page<CommandHistoryRow>>> QueryCommandsAsync(CommandHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<SeriesPoint>>> QuerySeriesAsync(SeriesQuery query, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> QueryAlarmStatsAsync(AlarmStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<HistoryEventStatsRow>>> QueryEventStatsAsync(EventStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<BucketCount>>> CountAsync(CountQuery query, CancellationToken ct) => throw new NotSupportedException();
    }
}
