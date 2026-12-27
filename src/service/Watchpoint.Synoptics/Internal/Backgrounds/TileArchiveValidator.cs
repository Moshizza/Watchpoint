using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>
/// A tile archive that came with a plan of another site is read before it is kept, as an uploaded picture is (FIL §6.3). One made here is not.
/// </summary>
internal sealed class TileArchiveValidator : IFileValidator
{
    public IReadOnlySet<string> ContentTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { TileArchive.ContentType };

    public string? Category => SynopticTypes.TilesCategory;

    public async ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct) =>
        file.Generated || await TileArchive.IsWellFormedAsync(Of(content), content.Length, ct).ConfigureAwait(false)
            ? new ValidatedFile(null, new Dictionary<string, string>())
            : Error.Unprocessable(FileErrors.ContentInvalid, ("check", "tiles"));

    private static ReadAt Of(Stream content) => async (offset, length, ct) =>
    {
        // No memory for what is not there: the length may come from the file itself.
        if (offset + length > content.Length)
        {
            return null;
        }

        var bytes = new byte[length];
        content.Position = offset;
        await content.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    };
}
