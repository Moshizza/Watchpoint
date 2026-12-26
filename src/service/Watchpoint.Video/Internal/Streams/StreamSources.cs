using Watchpoint.Integration.Abstractions.Features.Video;

namespace Watchpoint.Video.Internal.Streams;

/// <summary>
/// The only place that makes the address go2rtc gets (spec VID §4). go2rtc knows kinds of address that start programs or read files, and reads options after a
/// <c>#</c>: what a connector gives is let through only when it is a plain address of a stream.
/// </summary>
internal static class StreamSources
{
    private static readonly HashSet<string> _kinds = new(StringComparer.Ordinal) { "rtsp", "rtsps", "http", "https" };

    /// <summary>The address for go2rtc, or <see langword="null"/> when it is not one of a stream. It holds the password: never logged.</summary>
    /// <param name="source">What the connector gave.</param>
    /// <returns>The address.</returns>
    public static string? For(StreamSource source)
    {
        if (source.Url is not { IsAbsoluteUri: true } url || !_kinds.Contains(url.Scheme) || url.Host.Length == 0 || url.UserInfo.Length > 0 || url.Fragment.Length > 0
            || url.OriginalString.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '{' or '}' or '\\'))
        {
            return null;
        }

        var sign = source.Credentials is { } c ? Uri.EscapeDataString(c.User) + ":" + Uri.EscapeDataString(c.Password) + "@" : string.Empty;

        // Nobody speaks through a camera here: go2rtc opens no sound channel towards it.
        return $"{url.Scheme}://{sign}{url.Authority}{url.PathAndQuery}{(url.Scheme.StartsWith("rtsp", StringComparison.Ordinal) ? "#backchannel=0" : string.Empty)}";
    }
}
