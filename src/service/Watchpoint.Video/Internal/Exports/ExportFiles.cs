using System.Globalization;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Pictures;
using Watchpoint.Video.Internal.Storage;
using Watchpoint.Video.Internal.Streams;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>
/// The files of exports, and who may open them (spec VID §10): whoever has the right to export and to look back for every camera in it, now. For the person who asked, how far back counts
/// from when they asked: what they were given does not grow too old for them.
/// </summary>
internal sealed class ExportFiles(ExportStore store, VideoRights rights) : IFileAccessPolicy
{
    /// <summary>The category (spec FIL §4).</summary>
    public const string Category = "video.export";
    public const string Module = "video";
    public const string ExportKey = "export";
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    string IFileAccessPolicy.Category => Category;

    public static void Register(IFileCategories categories) =>
        categories.Register(new FileCategory(Category, Module, 4L * 1024 * 1024 * 1024, new HashSet<string>(StringComparer.Ordinal) { "video/mp4", "application/zip" }, Retention, Sensitive: true));

    /// <summary>The first camera and the start, in characters that every system takes.</summary>
    public static string NameOf(string? camera, ExportRecord export, string contentType)
    {
        var name = PictureFiles.Safe(camera ?? string.Empty);
        return string.Create(CultureInfo.InvariantCulture, $"{name}{(export.Cameras.Length > 1 ? $" +{export.Cameras.Length - 1}" : string.Empty)} {export.From.UtcDateTime:yyyy-MM-dd HH-mm-ss}{(contentType == "video/mp4" ? ".mp4" : ".zip")}");
    }

    public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);

    public async ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!file.Metadata.TryGetValue(ExportKey, out var text) || !Guid.TryParse(text, out var id) || await store.FindAsync(id, ct).ConfigureAwait(false) is not { } export || export.File != file.Id.Value)
        {
            return false;
        }

        var requester = new VideoRequester(user.UserId, user.SessionId, user.ClientKind, string.Empty);
        return rights.CheckExport(export.Cameras.Select(DeviceId.From), requester, export.From, export.Requester == user.UserId.Value ? export.RequestedAt : null).IsSuccess;
    }

    public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);
}
