using MessagePack;

namespace Watchpoint.Configuration.Contracts;

/// <summary>
/// One draft on the <c>drafts</c> topic (spec CFG §6.1): the summary of <c>GET /api/v1/drafts</c> as JSON written
/// with the API options, so the client reads one shape for live and REST.
/// </summary>
/// <param name="Json">The draft summary.</param>
[MessagePackObject]
public sealed record DraftLiveItem([property: Key(0)] string Json);
