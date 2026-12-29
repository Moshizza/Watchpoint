using System.Globalization;
using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Streams;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Video.Internal.Pictures;

/// <summary><see cref="IVideoPictureService"/>: rights first, then the limit, then the connector.</summary>
internal sealed class PictureService(VideoRights rights, ICameras cameras, IConnectionVideoChannel channel, PictureFiles pictures, Frames frames, IFileStore files, IAuditSink audit, IUserNames names, TimeProvider time)
    : IVideoPictureService
{
    /// <summary>The most pictures of a person from one camera in <see cref="LimitTime"/>.</summary>
    public const int Limit = 10;
    public static readonly TimeSpan LimitTime = TimeSpan.FromMinutes(1);

    private const int MaxText = 500;
    private static readonly TimeSpan _longestMark = TimeSpan.FromHours(2);

    /// <summary>How late a recorder may be, and how often it is asked.</summary>
    private static readonly TimeSpan _recorderDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _askAgain = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly Dictionary<(UserId User, DeviceId Camera), Queue<DateTimeOffset>> _taken = [];

    public async Task<Result<FileInfo>> TakeAsync(DeviceId camera, DateTimeOffset? at, VideoRequester requester, AlarmId? alarm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (MayNot(camera, at, requester) is { } refused)
        {
            return refused;
        }

        if (at >= time.GetUtcNow())
        {
            return VideoProviderErrors.NoRecordingError();
        }

        if ((alarm is null || requester.Run is not null) && !TryCount(requester.User, camera))
        {
            return VideoErrors.SnapshotLimitReachedError(Limit);
        }

        if (!cameras.Find(camera).TryGetValue(out var found, out var error))
        {
            return cameras.Shown(camera, error);
        }

        var about = new PictureNote(camera.Value, cameras.NameOf(camera) ?? string.Empty, alarm is null ? requester.User.Value : null, at is not null, alarm?.Value);

        // To its end, whoever leaves meanwhile: another node may have stored the picture already, and then the trail must say so.
        var kept = await channel.StoreAsync(found.Connection, VideoCalls.Picture(found.Handle.Key, at), JsonSerializer.SerializeToElement(about, PictureJson.Default.PictureNote), CancellationToken.None).ConfigureAwait(false);
        if (at is null && kept is { IsSuccess: false, Error.Code.Value: VideoProviderErrors.Unsupported } && frames.Available)
        {
            // The stream comes to this node, so this one stores the picture.
            kept = (await frames.TakeAsync(camera).ConfigureAwait(false)).TryGetValue(out var frame, out error) ? await pictures.StoreAsync(frame, about, CancellationToken.None).ConfigureAwait(false) : error;
        }

        if (!kept.TryGetValue(out var id, out error))
        {
            // Why a file was not taken (no space, not a picture) is for the person; it says nothing about the connector.
            return error.Code.Value.StartsWith("files.", StringComparison.Ordinal) || error.Code.Value == VideoErrors.GatewayUnavailable ? error : cameras.Shown(camera, error);
        }

        if (alarm is null || requester.Run is not null)
        {
            // The timeline of the alarm says what its actions did.
            await WriteAsync("video.snapshotTaken", camera, requester, new() { ["file"] = id.Value.ToString("D"), ["at"] = (at ?? time.GetUtcNow()).ToString("o", CultureInfo.InvariantCulture), ["recorded"] = at is null ? "false" : "true" })
                .ConfigureAwait(false);
        }

        return await files.GetInfoAsync(id, ct).ConfigureAwait(false);
    }

    public async Task<Result> MarkAsync(DeviceId camera, DateTimeOffset at, TimeSpan? duration, string text, VideoRequester requester, AlarmId? alarm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        ArgumentNullException.ThrowIfNull(text);
        var later = alarm is not null || requester.Run is not null;
        if (later && time.GetUtcNow() is var now && at > now)
        {
            // The clock of a device, or of another node, is a little ahead.
            at = now;
        }

        if (!rights.CheckPlayback(camera, requester, at).TryGetValue(out _, out var error))
        {
            return error;
        }

        List<FieldError> wrong = [];
        if (text.Trim().Length is 0 or > MaxText)
        {
            wrong.Add(FieldError.Create("/text", CommonErrorCodes.ValueOutOfRange));
        }

        if (duration is { } length && (length <= TimeSpan.Zero || length > _longestMark))
        {
            wrong.Add(FieldError.Create("/duration", CommonErrorCodes.ValueOutOfRange));
        }

        if (at > time.GetUtcNow())
        {
            wrong.Add(FieldError.Create("/at", CommonErrorCodes.ValueOutOfRange));
        }

        if (wrong.Count > 0)
        {
            return CommonErrors.ValidationFailed(wrong);
        }

        if (!cameras.Find(camera).TryGetValue(out var found, out error))
        {
            return cameras.Shown(camera, error);
        }

        var marked = await found.Provider.CreateBookmarkAsync(found.Handle, at, duration, text.Trim(), ct).ConfigureAwait(false);
        while (later && !marked.IsSuccess && marked.Error.Code.Value == VideoProviderErrors.NoRecording && time.GetUtcNow() - at < _recorderDelay)
        {
            // The recorder has not written the moment of the alarm yet.
            await Task.Delay(_askAgain, time, ct).ConfigureAwait(false);
            marked = await found.Provider.CreateBookmarkAsync(found.Handle, at, duration, text.Trim(), ct).ConfigureAwait(false);
        }

        if (!marked.IsSuccess)
        {
            return cameras.Shown(camera, marked.Error);
        }

        if (alarm is null)
        {
            await WriteAsync("video.bookmarkCreated", camera, requester, new() { ["at"] = at.ToString("o", CultureInfo.InvariantCulture), ["text"] = text.Trim() }).ConfigureAwait(false);
        }

        return Result.Success();
    }

    private Error? MayNot(DeviceId camera, DateTimeOffset? at, VideoRequester requester)
    {
        if (at is { } past)
        {
            return rights.CheckPlayback(camera, requester, past).TryGetValue(out _, out var tooOld) ? null : tooOld;
        }

        return rights.Check(camera, requester, VideoRights.Live).TryGetValue(out _, out var error) ? null : error;
    }

    private bool TryCount(UserId user, DeviceId camera)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _taken.Where(t => now - t.Value.Last() >= LimitTime).Select(t => t.Key).ToList())
            {
                _taken.Remove(old);
            }

            if (!_taken.TryGetValue((user, camera), out var times))
            {
                _taken[(user, camera)] = times = new Queue<DateTimeOffset>();
            }

            while (times.TryPeek(out var first) && now - first >= LimitTime)
            {
                times.Dequeue();
            }

            if (times.Count >= Limit)
            {
                return false;
            }

            times.Enqueue(now);
            return true;
        }
    }

    private async Task WriteAsync(string action, DeviceId camera, VideoRequester requester, Dictionary<string, string> details)
    {
        if (requester.Run is { } run)
        {
            details["run"] = run.Value.ToString("D");
        }

        AuditClientKind? client = Enum.TryParse<AuditClientKind>(requester.Client?.ToString(), out var kind) ? kind : null;
        await audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success,
            AuditActor.User(requester.User.Value, names.NameOf(requester.User) ?? requester.User.Value.ToString("D"), client, requester.Workstation, requester.Address),
            [new AuditObjectRef("registry.device", camera.Value, cameras.NameOf(camera))], null,
            JsonSerializer.SerializeToElement(details, VideoJson.Default.DictionaryStringString)), CancellationToken.None).ConfigureAwait(false);
    }
}
