using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Streams;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Video.Internal.Pictures;

/// <summary>What the asking node says about a picture to the one that stores it.</summary>
/// <param name="Camera">The camera.</param>
/// <param name="Name">Its name, for the name of the file.</param>
/// <param name="By">The person, or <see langword="null"/> for an alarm action.</param>
/// <param name="Recorded">Whether it is from a recording.</param>
/// <param name="Alarm">The alarm it belongs to.</param>
internal sealed record PictureNote(Guid Camera, string Name, Guid? By, bool Recorded, Guid? Alarm);

/// <summary>The stored pictures (spec VID §10): on the node that runs the connection of the camera, in the files of the site.</summary>
internal sealed class PictureFiles(IFileStore files, VideoSettings settings) : IVideoPictures
{
    /// <summary>The category (spec FIL §4).</summary>
    public const string Category = "video.snapshot";

    /// <summary>The module that stores them.</summary>
    public const string Module = "video";

    /// <summary>How the files of an alarm are referenced (spec ALM §7.5).</summary>
    public const string AlarmsModule = "alarms";
    public const string AlarmEntity = "alarm";
    public const string AlarmRole = "snapshot";

    private const string CameraKey = "camera";
    private const string AtKey = "at";
    private const string RecordedKey = "recorded";

    /// <summary>Makes the kind of file known. The category has no retention of its own: the picture of an alarm goes with the alarm.</summary>
    /// <param name="categories">The categories.</param>
    public static void Register(IFileCategories categories) => categories.Register(new FileCategory(Category, Module, Watchpoint.Integration.Abstractions.Features.Video.VideoSnapshot.MaxBytes,
        new HashSet<string>(StringComparer.Ordinal) { "image/jpeg", "image/png" }, Sensitive: true));

    /// <summary>What a stored picture shows.</summary>
    /// <param name="file">The file.</param>
    /// <returns>The camera, the time, and whether it is from a recording; <see langword="null"/> for a file that does not say so.</returns>
    public static (DeviceId Camera, DateTimeOffset At, bool Recorded)? Of(FileInfo file) =>
        file.Metadata.TryGetValue(CameraKey, out var camera) && Guid.TryParse(camera, out var id)
        && file.Metadata.TryGetValue(AtKey, out var text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? (DeviceId.From(id), at, file.Metadata.TryGetValue(RecordedKey, out var recorded) && recorded == "true")
            : null;

    public async Task<Result<FileId>> StoreAsync(VideoMessage answer, JsonElement note, CancellationToken ct)
    {
        var about = note.Deserialize(PictureJson.Default.PictureNote) ?? throw new JsonException("The note is null.");
        return VideoCalls.PictureOf(answer).TryGetValue(out var picture, out var error) ? await StoreAsync(picture, about, ct).ConfigureAwait(false) : error;
    }

    /// <summary>Stores a picture.</summary>
    /// <param name="picture">The picture.</param>
    /// <param name="about">What it is of.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The file.</returns>
    public async Task<Result<FileId>> StoreAsync(VideoSnapshot picture, PictureNote about, CancellationToken ct)
    {
        var file = new NewFile(NameOf(about.Name, picture.At, picture.ContentType), picture.ContentType, Category, about.By is { } by ? UserId.From(by) : null, Module,
            about.Alarm is null ? settings.SnapshotRetention : null,
            new Dictionary<string, string>
            {
                [CameraKey] = about.Camera.ToString("D"), [AtKey] = picture.At.ToString("o", CultureInfo.InvariantCulture), [RecordedKey] = about.Recorded ? "true" : "false",
            },
            about.Alarm is { } alarm ? new FileRef(default, AlarmsModule, AlarmEntity, alarm, AlarmRole) : null);
        using var content = new MemoryStream(picture.Image.ToArray(), writable: false);
        return (await files.PutAsync(file, content, ct).ConfigureAwait(false)).TryGetValue(out var stored, out var error) ? stored.Id : error;
    }

    /// <summary>The name of a camera in the name of a file, in characters that every system takes.</summary>
    public static string Safe(string camera)
    {
        var name = new string([.. camera.Where(c => !char.IsControl(c) && !"/\\:*?\"<>|".Contains(c, StringComparison.Ordinal)).Take(100)]).Trim(' ', '.');
        return name.Length == 0 ? "camera" : name;
    }

    /// <summary>The camera and the time.</summary>
    private static string NameOf(string camera, DateTimeOffset at, string contentType) =>
        string.Create(CultureInfo.InvariantCulture, $"{Safe(camera)} {at.UtcDateTime:yyyy-MM-dd HH-mm-ss}{(contentType == "image/png" ? ".png" : ".jpg")}");
}

/// <summary>
/// Who may see a stored picture (spec VID §10): whoever may see the camera live, for a picture that was taken live, and whoever may look back that far now,
/// for one from a recording. That an alarm is visible does not open its picture.
/// </summary>
internal sealed class PicturePolicy(VideoRights rights) : IFileAccessPolicy
{
    public string Category => PictureFiles.Category;

    public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);

    public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (PictureFiles.Of(file) is not var (camera, at, recorded))
        {
            return ValueTask.FromResult(false);
        }

        var requester = new VideoRequester(user.UserId, user.SessionId, user.ClientKind, string.Empty);
        return ValueTask.FromResult(recorded ? rights.CheckPlayback(camera, requester, at).IsSuccess : rights.Check(camera, requester, VideoRights.Live).IsSuccess);
    }

    public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PictureNote))]
internal sealed partial class PictureJson : JsonSerializerContext;
