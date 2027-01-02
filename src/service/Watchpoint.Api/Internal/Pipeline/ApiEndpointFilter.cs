using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

        // The request is here as a whole. From now on a client that goes away ends nothing.
        var client = context.RequestAborted;
        client.ThrowIfCancellationRequested();
        using var work = new WorkToken(client, context.RequestServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None);
        context.RequestAborted = work.Token;
        for (var i = 0; i < invocation.Arguments.Count; i++)
        {
            // The handler's token was bound before the filters ran.
            if (invocation.Arguments[i] is CancellationToken bound && bound == client)
            {
                invocation.Arguments[i] = work.Token;
            }
        }

        try
        {
            return await RunAsync(invocation, next, store, request, time, work.Token, client).ConfigureAwait(false);
        }
        finally
        {
            context.RequestAborted = client;
        }
    }

    private static async ValueTask<object?> RunAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, IIdempotencyStore store, IdempotencyRequest request, TimeProvider time,
        CancellationToken work, CancellationToken client)
    {
        var context = invocation.HttpContext;
        var begin = await store.BeginAsync(request, work).ConfigureAwait(false);
        switch (begin.Kind)
        {
            case IdempotencyBeginKind.Mismatch:
                return HttpResults.Problem(ApiErrors.IdempotencyMismatch());
            case IdempotencyBeginKind.InProgress:
                return HttpResults.Problem(ApiErrors.IdempotencyInProgress());
            case IdempotencyBeginKind.Replay:
                return new ReplayResult(begin.Response!);
        }

        byte[] body;
        var done = false;
        try
        {
            var result = await next(invocation).ConfigureAwait(false);
            done = true;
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

            body = buffer.ToArray();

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
        }
        catch (Exception ex) when (done || work.IsCancellationRequested || LostConnection.Is(ex))
        {
            // It may be written (also when the node stopped in the middle of it): the same key must not run it again. It gets this answer again, or "in progress" when not even that can be stored.
            await KeepAsync(store, request, context, Error.Internal(ex.GetType().Name), time).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await store.AbandonAsync(request, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (!client.IsCancellationRequested)
        {
            await context.Response.Body.WriteAsync(body, client).ConfigureAwait(false);
        }

        return Results.Empty;
    }

    /// <summary>
    /// What ends the work of a request with a key: not that its client went away, but that the connection is gone <em>and</em> the node stops. A stopping node lets its
    /// requests finish and drops their connections only when its time is over.
    /// </summary>
    private sealed class WorkToken : IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationTokenRegistration _gone;
        private readonly CancellationTokenRegistration _stopping;

        public WorkToken(CancellationToken client, CancellationToken stopping)
        {
            void End()
            {
                if (client.IsCancellationRequested && stopping.IsCancellationRequested)
                {
                    _source.Cancel();
                }
            }

            _gone = client.Register(End);
            _stopping = stopping.Register(End);
        }

        public CancellationToken Token => _source.Token;

        public void Dispose()
        {
            // Waits for a callback that runs, so that it does not meet a disposed source.
            _gone.Dispose();
            _stopping.Dispose();
            _source.Dispose();
        }
    }

    private static async Task KeepAsync(IIdempotencyStore store, IdempotencyRequest request, HttpContext context, Error error, TimeProvider time)
    {
        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        // The answer is written although the work was ended.
        var ended = context.RequestAborted;
        context.RequestAborted = CancellationToken.None;
        try
        {
            await ProblemDetailsWriter.WriteAsync(context, error).ConfigureAwait(false);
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
            context.RequestAborted = ended;
            context.Response.Body = original;
            context.Response.Clear();
        }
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
