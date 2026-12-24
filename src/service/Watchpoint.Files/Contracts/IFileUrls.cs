using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Contracts;

/// <summary>Short-lived download addresses for browsers (spec FIL §6.2).</summary>
public interface IFileUrls
{
    /// <summary>Signs an address for one file, after checking that the user may read it.</summary>
    /// <param name="id">The file.</param>
    /// <param name="user">The user who will use it.</param>
    /// <param name="lifetime">How long; at most 15 minutes, 60 seconds for a sensitive category.</param>
    /// <param name="disposition"><c>inline</c> to show a PNG or JPEG; otherwise it downloads.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A relative address.</returns>
    Task<Result<string>> CreateSignedUrlAsync(FileId id, ICurrentUser user, TimeSpan lifetime, string? disposition, CancellationToken ct);
}
