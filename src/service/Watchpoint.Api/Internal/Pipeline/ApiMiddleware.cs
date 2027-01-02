using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Api.Internal.Pipeline;

/// <summary>
/// Exception handler (spec API §4 row 3): an unhandled exception answers 500 <c>common.internal</c> with the trace id
/// and logs 2001; a write that met another one in the database (<see cref="WriteCollision"/>) answers 409 <c>storage.write.busy</c>
/// and logs 2038; one that only one of two database servers has (<see cref="UnconfirmedWrite"/>) answers 503 <c>storage.write.unconfirmed</c>
/// and logs 2040; <see cref="BadHttpRequestException"/> (malformed body, JSON depth &gt; 32, binding) answers 400
/// <c>api.request.invalid</c>, or 413 <c>api.request.too_large</c>.
/// </summary>
internal sealed class ExceptionHandlerMiddleware(RequestDelegate next, ILogger<ExceptionHandlerMiddleware> logger, IOptions<ApiOptions> options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            var error = ex.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? ApiErrors.RequestTooLarge(MaxBodyOf(context, options.Value))
                : ApiErrors.RequestInvalid();
            context.Response.Clear();
            await ProblemDetailsWriter.WriteAsync(context, error).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away: nothing to answer.
        }
        catch (Exception ex) when (!context.Response.HasStarted && WriteCollision.Is(ex))
        {
            // Not repeated here: only the person knows whether the request may run twice.
            ApiLog.WriteCollided(logger, context.Request.Method, RouteOf(context), ProblemDetailsWriter.TraceIdOf(context), ex);
            context.Response.Clear();
            await ProblemDetailsWriter.WriteAsync(context, StorageErrors.WriteBusy()).ConfigureAwait(false);
        }
        catch (Exception ex) when (!context.Response.HasStarted && UnconfirmedWrite.Is(ex))
        {
            ApiLog.WriteUnconfirmed(logger, context.Request.Method, RouteOf(context), ProblemDetailsWriter.TraceIdOf(context), ex);
            context.Response.Clear();
            await ProblemDetailsWriter.WriteAsync(context, StorageErrors.WriteUnconfirmed()).ConfigureAwait(false);
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            var traceId = ProblemDetailsWriter.TraceIdOf(context);
            ApiLog.UnhandledException(logger, context.Request.Method, RouteOf(context), traceId, ex);
            context.Response.Clear();
            await ProblemDetailsWriter.WriteAsync(context, Error.Internal(ex.GetType().Name)).ConfigureAwait(false);
        }
    }

    internal static long MaxBodyOf(HttpContext context, ApiOptions options) =>
        context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? options.MaxBodyBytes;

    internal static string RouteOf(HttpContext context) =>
        (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
}

/// <summary>
/// Request logging and metrics (spec API §4 row 4): one line per request — method, route template (never the raw path
/// or query string), status, duration, user, session, client kind; Information for mutating methods, Debug for GET.
/// </summary>
internal sealed class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger, ApiMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var route = ExceptionHandlerMiddleware.RouteOf(context);
            var status = context.Response.StatusCode;
            var user = context.Features.Get<ICurrentUser>();
            var level = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) ? LogLevel.Debug : LogLevel.Information;
            if (logger.IsEnabled(level))
            {
                var authenticated = user is { IsAuthenticated: true };
                var userId = authenticated ? user!.UserId.ToString() : "-";
                var sessionId = authenticated ? user!.SessionId.ToString() : "-";
                var clientKind = authenticated ? user!.ClientKind.ToString().ToLowerInvariant() : "-";
                var duration = Math.Round(elapsed, 1);
                ApiLog.Request(logger, level, context.Request.Method, route, status, duration, userId, sessionId, clientKind);
            }

            var tags = new TagList { { "route", route }, { "status", status } };
            metrics.Requests.Add(1, tags);
            metrics.Duration.Record(elapsed, new KeyValuePair<string, object?>("route", route));
        }
    }
}

/// <summary>
/// Request body limit (API §4.1): a declared <c>Content-Length</c> above the limit answers 413 before the endpoint runs.
/// A caller who is not signed in, or an endpoint open to all, gets the small limit: bodies are read before permissions are checked.
/// </summary>
internal sealed class BodyLimitMiddleware(RequestDelegate next, IOptions<ApiOptions> options, ILogger<BodyLimitMiddleware> logger, TimeProvider time)
{
    private long _lastLogged = long.MinValue;

    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        var max = endpoint?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize ?? options.Value.MaxBodyBytes;
        var open = endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null || context.Features.Get<ICurrentUser>() is not { IsAuthenticated: true };
        if (open)
        {
            max = Math.Min(max, ApiConventions.UnauthenticatedBodyLimit(endpoint));
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = max;
        }

        if (context.Request.ContentLength is { } length && length > max)
        {
            if (open)
            {
                LogRefused(max, context);
            }

            await ProblemDetailsWriter.WriteAsync(context, ApiErrors.RequestTooLarge(max)).ConfigureAwait(false);
            return;
        }

        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (open && ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // A body without a declared length ran over the limit while it was read.
            LogRefused(max, context);
            throw;
        }
    }

    // Once a minute: anyone who reaches the port can cause it.
    private void LogRefused(long max, HttpContext context)
    {
        var now = time.GetUtcNow().Ticks;
        var last = Interlocked.Read(ref _lastLogged);
        if ((last == long.MinValue || now - last >= TimeSpan.TicksPerMinute) && Interlocked.CompareExchange(ref _lastLogged, now, last) == last)
        {
            ApiLog.UnauthenticatedBodyTooLarge(logger, max, ExceptionHandlerMiddleware.RouteOf(context));
        }
    }
}

/// <summary>
/// The client kind rule of the configuration (spec API §5.3) before the body is read: an endpoint filter runs after it, and a body that
/// does not fit would be answered first.
/// </summary>
internal sealed class ConfigurationClientMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var user = context.CurrentUser();
        if (user.IsAuthenticated && user.ClientKind != Identity.Contracts.ClientKind.Desktop
            && context.GetEndpoint()?.Metadata is { } metadata && metadata.GetMetadata<ConfigurationEndpointMarker>() is not null
            && await ApiEndpointFilter.RefusalAsync(context, metadata, user).ConfigureAwait(false) is { } refusal)
        {
            await ProblemDetailsWriter.WriteAsync(context, refusal).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// Read-only mode (spec API §4, CLU §4): while an <see cref="IApiWriteGate"/> refuses, mutating requests under <c>/api/</c>
/// except <c>/api/v1/auth/</c> answer its error, and every response carries <see cref="IApiWriteGate.ReadOnlyHeader"/>. A gate
/// with <see cref="IApiWriteGate.OperationReadsOnly"/> leaves signed-in users only the reads of the operation side and sign-out.
/// </summary>
internal sealed class WriteGateMiddleware(RequestDelegate next, IEnumerable<IApiWriteGate> gates)
{
    private const string SignOutPath = "/api/v1/auth/sign-out";
    private const string RefreshPath = "/api/v1/auth/refresh";

    private readonly IApiWriteGate[] _gates = [.. gates];

    public async Task InvokeAsync(HttpContext context)
    {
        Error? refusal = null;
        Error? readsOnly = null;
        foreach (var gate in _gates)
        {
            if (gate.Refusal is { } error)
            {
                refusal ??= error;
                readsOnly ??= gate.OperationReadsOnly ? error : null;
            }
        }

        if (refusal is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // The stricter gate names itself in the banner.
        refusal = readsOnly ?? refusal;
        context.Response.Headers[IApiWriteGate.ReadOnlyHeader] = refusal.Code.Value;
        if (IsRefused(context, readsOnly is not null))
        {
            await ProblemDetailsWriter.WriteAsync(context, refusal).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static bool IsRefused(HttpContext context, bool operationReadsOnly)
    {
        var request = context.Request;
        var metadata = context.GetEndpoint()?.Metadata;
        var operationRead = metadata?.GetMetadata<OperationReadMarker>() is not null && !(operationReadsOnly && AsksForConfiguration(request));
        if (!request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || operationRead)
        {
            return false;
        }

        var mutating = !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method));
        if (operationReadsOnly && request.Path.Equals(RefreshPath, StringComparison.OrdinalIgnoreCase))
        {
            // It carries no access token, but it continues a session that may be revoked.
            return true;
        }

        if (operationReadsOnly && metadata?.GetMetadata<OwnRightMarker>() is not null)
        {
            return true;
        }

        if (operationReadsOnly && context.CurrentUser().IsAuthenticated)
        {
            // What anyone may read without a token reveals nothing to a revoked session.
            return !request.Path.Equals(SignOutPath, StringComparison.OrdinalIgnoreCase) && (mutating || metadata?.GetMetadata<IAllowAnonymous>() is null);
        }

        return mutating && !request.Path.StartsWithSegments("/api/v1/auth", StringComparison.OrdinalIgnoreCase);
    }

    // ?view=configuration shows more than the operation side does (REG §11), on the same endpoints.
    private static bool AsksForConfiguration(HttpRequest request) =>
        request.Query["view"].Contains("configuration", StringComparer.OrdinalIgnoreCase);
}
