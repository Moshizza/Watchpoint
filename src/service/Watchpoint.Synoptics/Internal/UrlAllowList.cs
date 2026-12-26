namespace Watchpoint.Synoptics.Internal;

/// <summary>Which addresses a document may hold (<c>Synoptics:AllowedUrls</c>): the same scheme, host and port, at or below the path.</summary>
internal static class UrlAllowList
{
    public static bool Allows(IEnumerable<string> allowed, string? url)
    {
        if (!TryWeb(url, out var address))
        {
            return false;
        }

        return allowed.Any(entry => TryWeb(entry, out var allow)
            && string.Equals(allow.Scheme, address.Scheme, StringComparison.Ordinal)
            && string.Equals(allow.IdnHost, address.IdnHost, StringComparison.OrdinalIgnoreCase)
            && allow.Port == address.Port
            && Below(address.AbsolutePath, allow.AbsolutePath.TrimEnd('/')));
    }

    /// <summary>The https entries of the list: what a web page widget may show.</summary>
    public static IReadOnlyList<Uri> Pages(IEnumerable<string> allowed) =>
        [.. allowed.Select(entry => TryWeb(entry, out var address) ? address : null).OfType<Uri>().Where(a => a.Scheme == Uri.UriSchemeHttps)];

    private static bool Below(string path, string root) =>
        root.Length == 0 || path.Equals(root, StringComparison.Ordinal) || path.StartsWith(root + "/", StringComparison.Ordinal);

    private static bool TryWeb(string? url, out Uri address)
    {
        // A backslash is read as a slash by browsers and as a character by others: refused.
        if (url is not null && !url.Contains('\\', StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) && parsed.UserInfo.Length == 0)
        {
            address = parsed;
            return true;
        }

        address = null!;
        return false;
    }
}
