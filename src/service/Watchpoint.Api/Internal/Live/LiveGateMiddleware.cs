using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Pipeline;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live;

/// <summary>
/// Admission to <c>/hub/v1</c> (spec API §8.1, §8.7), applied to requests that open a connection (negotiate, or a direct
/// WebSocket without id): authenticated, protocol <c>?v=1</c> (400 <c>api.live.protocol_unsupported</c>), at most 4
/// connections per session (409 <c>api.live.too_many_connections</c>).
/// </summary>
internal sealed class LiveGateMiddleware(RequestDelegate next, LiveConnections connections, IOptions<LiveOptions> options)
{
    public const int ProtocolVersion = 1;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(LiveHub.Path, StringComparison.OrdinalIgnoreCase)
            || context.Request.Query.ContainsKey("id"))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var user = context.CurrentUser();
        if (!user.IsAuthenticated)
        {
            await ProblemDetailsWriter.WriteAsync(context, CommonErrors.Unauthenticated()).ConfigureAwait(false);
            return;
        }

        if (!context.Request.Query.TryGetValue("v", out var version) || version.ToString() != ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            await ProblemDetailsWriter.WriteAsync(context, ApiErrors.LiveProtocolUnsupported()).ConfigureAwait(false);
            return;
        }

        if (!connections.HasRoom(user.SessionId))
        {
            await ProblemDetailsWriter.WriteAsync(context, ApiErrors.LiveTooManyConnections(options.Value.MaxConnectionsPerSession)).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }
}
