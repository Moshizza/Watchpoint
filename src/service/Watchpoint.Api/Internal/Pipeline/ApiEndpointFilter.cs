using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Internal.Idempotency;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Api.Internal.Pipeline;

/// <summary>
/// The framework's endpoint filter (spec API §4 row 9): permission, client kind, version precondition and
/// idempotency, in that order, driven by the metadata of <see cref="EndpointConventions"/>. Installed once per endpoint.
/// </summary>
internal static partial class ApiEndpointFilter
{
    private sealed class Installed
    {
        public static readonly Installed Instance = new();
    }

    public static void Install(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.Contains(Installed.Instance))
        {
            return;
        }

        endpoint.Metadata.Add(Installed.Instance);
        endpoint.FilterFactories.Add((_, next) => context => InvokeAsync(context, next));
    }

    public static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var metadata = context.GetEndpoint()?.Metadata ?? new EndpointMetadataCollection();
        var user = context.CurrentUser();

        if (await RefusalAsync(context, metadata, user).ConfigureAwait(false) is { } refusal)
        {
            return HttpResults.Problem(refusal);
        }

        if (metadata.GetMetadata<AllowedClientKinds>() is { } kinds && !kinds.Kinds.Contains(user.ClientKind))
        {
            return HttpResults.Problem(ApiErrors.ClientKindNotAllowed(string.Join(',', kinds.Kinds.Select(k => k.ToString().ToLowerInvariant()))));
        }

        if (metadata.GetMetadata<VersionedMarker>() is not null)
        {
            var ifMatch = context.Request.Headers.IfMatch.ToString();
            if (ifMatch.Length > 0)
            {
                if (ApiRequest.ParseETag(ifMatch) is not { } expected)
                {
                    return HttpResults.Problem(ApiErrors.VersionInvalid());
                }

                context.Items[ApiRequest.ExpectedVersionKey] = expected;
            }
            else if (HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method))
            {
                return HttpResults.Problem(ApiErrors.VersionRequired());
            }
        }

        if (metadata.GetMetadata<IdempotentMarker>() is not null && context.Request.Headers.TryGetValue(IdempotencyHeader, out var keyValues))
        {
            return await IdempotentAsync(invocation, next, keyValues.ToString(), user).ConfigureAwait(false);
        }

        return await next(invocation).ConfigureAwait(false);
    }

    /// <summary>
    /// Who may not use the endpoint, and why: sign-in, permission, then the client kind of a configuration endpoint. A refused change of
    /// the configuration goes to the audit (spec API §5.3).
    /// </summary>
    internal static async ValueTask<Error?> RefusalAsync(HttpContext context, EndpointMetadataCollection metadata, ICurrentUser user)
    {
        if (metadata.GetMetadata<PermissionRequirement>() is { } required)
        {
            if (!user.IsAuthenticated)
            {
                return CommonErrors.Unauthenticated();
            }

            if (!await user.HasPermissionAsync(required.Permission, context.RequestAborted).ConfigureAwait(false))
            {
                return CommonErrors.Forbidden(required.Permission);
            }
        }

        if (metadata.GetMetadata<AuthenticationRequired>() is not null && !user.IsAuthenticated)
        {
            return CommonErrors.Unauthenticated();
        }

        if (metadata.GetMetadata<ConfigurationEndpointMarker>() is null || user.ClientKind == Identity.Contracts.ClientKind.Desktop)
        {
            return null;
        }

        // A client that only reads asks by mistake; a change is an attempt that the audit keeps.
        if (IsChange(context.Request.Method) && context.RequestServices.GetService<IRefusedRequestAudit>() is { } audit)
        {
            await audit.ConfigurationRefusedAsync(user, context.Request.Method, RouteOf(context), context.Connection.RemoteIpAddress?.ToString(), context.RequestAborted)
                .ConfigureAwait(false);
        }

        return ApiErrors.ClientKindNotAllowed("desktop");
    }

    private static bool IsChange(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    private static string RouteOf(HttpContext context) =>
        (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? context.Request.Path.Value ?? string.Empty;

    public const string IdempotencyHeader = "Idempotency-Key";

    public const string ReplayedHeader = "Idempotent-Replayed";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    private static async ValueTask<object?> IdempotentAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, string key, ICurrentUser user)
    {
        var context = invocation.HttpContext;
        if (!KeyPattern().IsMatch(key))
        {
            return HttpResults.Problem(ApiErrors.IdempotencyKeyInvalid());
        }

        var store = context.RequestServices.GetRequiredService<IIdempotencyStore>();
        var time = context.RequestServices.GetRequiredService<TimeProvider>();
        context.Request.EnableBuffering();
        string hash;
        context.Request.Body.Position = 0;
        using (var sha = SHA256.Create())
        {
            hash = Convert.ToHexStringLower(await sha.ComputeHashAsync(context.Request.Body, context.RequestAborted).ConfigureAwait(false));
        }

        context.Request.Body.Position = 0;
        var route = RouteOf(context);
        var request = new IdempotencyRequest(user.UserId, key, context.Request.Method, route + " " + context.Request.Path.Value, hash);
        IdempotencyBegin begin;
        try
        {
            begin = await store.BeginAsync(request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (UnconfirmedWrite.Is(ex))
        {
            // Only the key was written, and nothing was done: it must be free for the next try.
            return await FreeAsync(store, request).ConfigureAwait(false);
        }

        switch (begin.Kind)
        {
            case IdempotencyBeginKind.Mismatch:
                return HttpResults.Problem(ApiErrors.IdempotencyMismatch());
            case IdempotencyBeginKind.InProgress:
                return HttpResults.Problem(ApiErrors.IdempotencyInProgress());
            case IdempotencyBeginKind.Replay:
                return new ReplayResult(begin.Response!);
        }

        try
        {
            var result = await next(invocation).ConfigureAwait(false);
            var original = context.Response.Body;
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            try
            {
                await ExecuteAsync(result, context).ConfigureAwait(false);
            }
            finally
            {
                context.Response.Body = original;
            }

            var body = buffer.ToArray();

            // A write that met another one wrote nothing and may be sent again, with its key too.
            if (context.Response.StatusCode < 500 && !(result is ProblemResult refused && WriteCollision.IsAnswer(refused.Error)))
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in new[] { "Content-Type", "Location", "ETag" })
                {
                    if (context.Response.Headers.TryGetValue(name, out var value))
                    {
                        headers[name] = value.ToString();
                    }
                }

                await store.CompleteAsync(request, new StoredResponse(context.Response.StatusCode, body, headers, time.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await store.AbandonAsync(request, CancellationToken.None).ConfigureAwait(false);
            }

            await original.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
            return Results.Empty;
        }
        catch (Exception ex) when (UnconfirmedWrite.Is(ex))
        {
            // It may be there: the same key must not run it again. It gets this answer again, or "in progress" when not even that can be stored.
            await KeepUnconfirmedAsync(store, request, context, time).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await store.AbandonAsync(request, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task KeepUnconfirmedAsync(IIdempotencyStore store, IdempotencyRequest request, HttpContext context, TimeProvider time)
    {
        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await ProblemDetailsWriter.WriteAsync(context, StorageErrors.WriteUnconfirmed()).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = context.Response.ContentType ?? "application/problem+json" };
            await store.CompleteAsync(request, new StoredResponse(context.Response.StatusCode, buffer.ToArray(), headers, time.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The key stays taken: the failure of the request itself is what counts.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            context.Response.Body = original;
            context.Response.Clear();
        }
    }

    private static async Task<object?> FreeAsync(IIdempotencyStore store, IdempotencyRequest request)
    {
        try
        {
            await store.AbandonAsync(request, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (UnconfirmedWrite.Is(ex))
        {
            // Removed where the next try looks.
        }

        return HttpResults.Problem(StorageErrors.Unavailable("configuration"));
    }

    private static Task ExecuteAsync(object? result, HttpContext context) => result switch
    {
        IResult r => r.ExecuteAsync(context),
        null => Task.CompletedTask,
        string s => context.Response.WriteAsync(s, context.RequestAborted),
        _ => context.Response.WriteAsJsonAsync(result, result.GetType(), ApiJson.Options, context.RequestAborted),
    };

    private sealed class ReplayResult(StoredResponse response) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = response.Status;
            foreach (var (name, value) in response.Headers)
            {
                httpContext.Response.Headers[name] = value;
            }

            httpContext.Response.Headers[ReplayedHeader] = "true";
            await httpContext.Response.Body.WriteAsync(response.Body, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
