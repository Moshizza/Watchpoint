using System.Globalization;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Access;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Signing;

/// <summary>What a signed address carries.</summary>
internal sealed record SignedQuery(long Expires, Guid User, string Disposition, string KeyId, string Signature);

internal sealed class FileUrlService(FileAccessControl access, UrlSigner signer, TimeProvider time) : IFileUrls
{
    public static readonly TimeSpan SensitiveLifetime = TimeSpan.FromSeconds(60);

    public async Task<Result<string>> CreateSignedUrlAsync(FileId id, ICurrentUser user, TimeSpan lifetime, string? disposition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        var readable = await access.ReadableAsync(id, user, ct).ConfigureAwait(false);
        if (!readable.TryGetValue(out var file, out var error))
        {
            return error;
        }

        var max = file.Category.Sensitive ? SensitiveLifetime : UrlSigner.MaxLifetime;
        var expires = time.GetUtcNow().Add(lifetime < max ? lifetime : max).ToUnixTimeSeconds();
        var shown = disposition == "inline" ? "inline" : "attachment";
        var (keyId, signature) = await signer.SignAsync(Content(id.Value, expires, user.UserId.Value, shown), ct).ConfigureAwait(false);
        return string.Create(CultureInfo.InvariantCulture,
            $"/api/v1/files/{id.Value:D}/content?exp={expires}&u={user.UserId.Value:D}&disposition={shown}&kid={keyId}&sig={signature}");
    }

    /// <summary>Whether the address was made here for this file and has not expired.</summary>
    public async Task<Error?> VerifyAsync(Guid file, SignedQuery query, CancellationToken ct)
    {
        if (!await signer.VerifyAsync(query.KeyId, Content(file, query.Expires, query.User, query.Disposition), query.Signature, ct).ConfigureAwait(false))
        {
            return Error.Forbidden(FileErrors.InvalidSignature);
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        return query.Expires <= now || query.Expires > now + (long)UrlSigner.MaxLifetime.TotalSeconds ? Error.Forbidden(FileErrors.UrlExpired) : null;
    }

    private static string Content(Guid file, long expires, Guid user, string disposition) =>
        string.Create(CultureInfo.InvariantCulture, $"v1\n{file:D}\n{expires}\n{user:D}\n{disposition}");
}
