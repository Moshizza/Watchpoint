using Watchpoint.Api.Contracts;
using Watchpoint.Synoptics.Contracts;

namespace Watchpoint.Synoptics.Internal;

/// <summary>The origins a web page widget may be framed from: what the content security policy of the UI names in <c>frame-src</c>.</summary>
internal sealed class WebPageSources(SynopticsSettings settings) : IFrameSources
{
    public IReadOnlyList<string> Origins { get; } =
        [.. UrlAllowList.Pages(settings.AllowedUrls).Select(a => a.GetLeftPart(UriPartial.Authority)).Distinct(StringComparer.OrdinalIgnoreCase)];
}
