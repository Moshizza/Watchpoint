using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>
/// The files of comments on alarms (spec ALM §7.5). A file is sent for one alarm and belongs to it from then on: the reference is stored with
/// the file, so that it is neither collected nor used for another alarm before the comment is written.
/// </summary>
internal static class AlarmAttachments
{
    /// <summary>The category of the files (spec FIL §4).</summary>
    public const string Category = "alarm.attachment";

    /// <summary>The category of the pictures that the actions of an alarm took; video owns it (spec VID §10) and refers to the alarm.</summary>
    public const string PictureCategory = "video.snapshot";

    /// <summary>The module that owns the category and the references.</summary>
    public const string OwnerModule = "alarms";

    /// <summary>The entity type of the references.</summary>
    public const string EntityType = "alarm";

    /// <summary>The most files of one comment.</summary>
    public const int MaxPerComment = 10;

    /// <summary>The most files a person has sent for one alarm and not named in a comment yet.</summary>
    public const int MaxWaiting = 20;

    /// <summary>
    /// How old a file may be when a comment names it: a day younger than the files the daily round looks at, which does not know a comment before it
    /// is in the history.
    /// </summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromDays(6);

    /// <summary>How far the time an alarm was raised at may be from its first record: the event may be older, and clocks may differ.</summary>
    private static readonly TimeSpan _around = TimeSpan.FromDays(30);

    /// <summary>Registers the category, once the files module is there.</summary>
    /// <param name="categories">The categories.</param>
    public static void Register(IFileCategories categories) => categories.Register(new FileCategory(Category, OwnerModule, 20L * 1024 * 1024,
        new HashSet<string>(StringComparer.Ordinal) { "image/png", "image/jpeg", "application/pdf" }, Sensitive: true));

    /// <summary>The alarm a file was sent for.</summary>
    /// <param name="references">The references of the file.</param>
    /// <returns>The alarm, or <see langword="null"/>.</returns>
    public static AlarmId? AlarmOf(IEnumerable<FileRef> references) =>
        references.FirstOrDefault(r => r.OwnerModule == OwnerModule && r.EntityType == EntityType) is { } reference ? AlarmId.From(reference.EntityId) : null;

    /// <summary>When an alarm of the history was raised, which every question about it needs.</summary>
    /// <param name="history">The history.</param>
    /// <param name="alarm">The alarm.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The time, <see langword="null"/> when the history does not have the alarm, or why it could not answer.</returns>
    public static async Task<Result<DateTimeOffset?>> RaisedAtAsync(IHistoryQueries history, AlarmId alarm, CancellationToken ct)
    {
        // The timeline is found by the alarm alone; the alarm itself only near its time.
        if (!(await history.GetAlarmTimelineAsync(alarm, ct).ConfigureAwait(false)).TryGetValue(out var timeline, out var error))
        {
            return error;
        }

        return await RaisedAtAsync(history, alarm, timeline, ct).ConfigureAwait(false);
    }

    /// <summary>When an alarm of the history was raised.</summary>
    /// <param name="history">The history.</param>
    /// <param name="alarm">The alarm.</param>
    /// <param name="timeline">Its timeline.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The time, <see langword="null"/> when the history does not have the alarm, or why it could not answer.</returns>
    public static async Task<Result<DateTimeOffset?>> RaisedAtAsync(IHistoryQueries history, AlarmId alarm, IReadOnlyList<AlarmTimelineEntry> timeline, CancellationToken ct)
    {
        if (timeline.Count == 0)
        {
            return (DateTimeOffset?)null;
        }

        var first = timeline[0].Time;
        var page = await history.QueryAlarmsAsync(new AlarmHistoryQuery(first - _around, first + _around, Id: alarm), new PageRequest(1), ct).ConfigureAwait(false);
        return page.TryGetValue(out var found, out var error) ? found.Items.Count == 0 ? (DateTimeOffset?)null : found.Items[0].RaisedAt : error;
    }

    /// <summary>The files the comments of an alarm, and the answers to its photo steps, name.</summary>
    /// <param name="timeline">Its timeline.</param>
    /// <returns>The files.</returns>
    public static IReadOnlySet<FileId> Named(IEnumerable<AlarmTimelineEntry> timeline)
    {
        var named = new HashSet<FileId>();
        foreach (var entry in timeline.Where(e => e.Kind is "alarm.commented" or "alarm.procedureAnswered"))
        {
            if (entry.Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object
                && detail.TryGetProperty("attachments", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                named.UnionWith(files.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String && f.TryGetGuid(out _)).Select(f => FileId.From(f.GetGuid())));
            }
        }

        return named;
    }
}

/// <summary>
/// Who may send, open and delete the files of alarms (spec ALM §7.5, FIL §6.1): whoever may comment on the alarm, or answer the steps of its procedure, sends, whoever sees the alarm
/// opens, and nobody deletes.
/// </summary>
/// <param name="runtime">The alarms.</param>
/// <param name="rights">The rights.</param>
/// <param name="history">The history, which closed alarms are read from.</param>
/// <param name="reader">The history as one person sees it.</param>
/// <param name="used">The files of an alarm.</param>
internal sealed class AlarmAttachmentPolicy(AlarmRuntime runtime, AlarmActionRights rights, IHistoryQueries history, IAlarmHistoryReader reader, IFileReferences used) : IFileAccessPolicy
{
    /// <inheritdoc />
    public string Category => AlarmAttachments.Category;

    /// <inheritdoc />
    public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(
        target is { OwnerModule: AlarmAttachments.OwnerModule, EntityType: AlarmAttachments.EntityType }
        && runtime.Find(AlarmId.From(target.EntityId)) is { State: not AlarmState.Closed } alarm
        && (May(AlarmActionVerb.Comment, alarm, user) || May(AlarmActionVerb.AnswerStep, alarm, user)));

    private bool May(AlarmActionVerb verb, Alarm alarm, ICurrentUser user) => rights.Check(new AlarmAction(verb, [alarm.Id], AlarmEndpoints.Actor(user)), alarm).IsSuccess;

    /// <inheritdoc />
    public async ValueTask<Error?> RefuseUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var sent = (await used.FilesOfAsync(AlarmAttachments.OwnerModule, AlarmAttachments.EntityType, target.EntityId, ct).ConfigureAwait(false)).Where(f => f.CreatedBy == user.UserId).ToList();
        if (sent.Count < AlarmAttachments.MaxWaiting)
        {
            return null;
        }

        // Without an answer of the history all of them count as waiting.
        var timeline = await history.GetAlarmTimelineAsync(AlarmId.From(target.EntityId), ct).ConfigureAwait(false);
        var named = AlarmAttachments.Named(timeline.TryGetValue(out var entries, out _) ? entries : []);
        return sent.Count(f => !named.Contains(f.Id)) < AlarmAttachments.MaxWaiting
            ? null
            : Error.Conflict(AlarmErrors.AttachmentsWaiting, ("max", AlarmAttachments.MaxWaiting));
    }

    /// <inheritdoc />
    public async ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (AlarmAttachments.AlarmOf(references) is not { } id)
        {
            return false;
        }

        if (runtime.Find(id) is { } alarm)
        {
            return rights.Sees(user.UserId, AlarmEndpoints.Workstation(user), alarm);
        }

        if (!(await AlarmAttachments.RaisedAtAsync(history, id, ct).ConfigureAwait(false)).TryGetValue(out var raisedAt, out _) || raisedAt is not { } at)
        {
            return false;
        }

        // As the history itself: the same rights, the same window.
        var page = await reader.QueryAsync(user, new AlarmHistoryQuery(at, at.AddMilliseconds(1), Id: id), new PageRequest(1), ct).ConfigureAwait(false);
        return page.TryGetValue(out var found, out _) && found.Items.Count > 0;
    }

    /// <inheritdoc />
    public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);
}

/// <summary>Checks the files a comment names (spec ALM §7.5).</summary>
/// <param name="files">The files; <see langword="null"/> without the files module.</param>
/// <param name="references">The entities that use them.</param>
/// <param name="time">The clock.</param>
internal sealed class AlarmAttachmentCheck(IFileStore? files, IFileReferences? references, TimeProvider time)
{
    /// <summary>Whether a comment of this person on this alarm may name these files.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="user">Who comments.</param>
    /// <param name="attachments">The files.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Why not, one entry for each refused file; <see langword="null"/> when all are accepted.</returns>
    public async Task<Error?> RefuseAsync(AlarmId alarm, UserId? user, IReadOnlyList<FileId> attachments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count > AlarmAttachments.MaxPerComment)
        {
            return Error.Validation(AlarmErrors.AttachmentsTooMany,
                [new FieldError("/attachments", ErrorCode.FromTrusted(AlarmErrors.AttachmentsTooMany), new Dictionary<string, object?> { ["max"] = AlarmAttachments.MaxPerComment })]);
        }

        var refused = new List<FieldError>();
        for (var i = 0; i < attachments.Count; i++)
        {
            if (!await AcceptsAsync(alarm, user, attachments[i], ct).ConfigureAwait(false))
            {
                refused.Add(new FieldError($"/attachments/{i}", ErrorCode.FromTrusted(AlarmErrors.AttachmentInvalid), new Dictionary<string, object?>()));
            }
        }

        return refused.Count == 0 ? null : Error.Validation(AlarmErrors.AttachmentInvalid, refused);
    }

    /// <summary>Whether a comment or an answer of this person on this alarm may name a file; for every reason the same: whether a file exists is not said.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="user">Who comments or answers.</param>
    /// <param name="id">The file.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="true"/> when accepted.</returns>
    public async Task<bool> AcceptsAsync(AlarmId alarm, UserId? user, FileId id, CancellationToken ct) =>
        files is not null && references is not null && user is not null
        && (await files.GetInfoAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var file, out _)
        && file.State == FileState.Available
        && file.Category.Code == AlarmAttachments.Category
        && file.CreatedBy == user
        && time.GetUtcNow() - file.CreatedAt < AlarmAttachments.MaxWait
        && AlarmAttachments.AlarmOf(await references.GetAsync(id, ct).ConfigureAwait(false)) == alarm;
}
