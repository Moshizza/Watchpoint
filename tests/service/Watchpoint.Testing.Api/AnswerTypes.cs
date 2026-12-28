using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Watchpoint.Api.Contracts;
using Watchpoint.Testing.Json;

namespace Watchpoint.Testing.Api;

/// <summary>
/// Compares every good JSON answer of the test hosts with the type its endpoint names (<c>Produces&lt;T&gt;()</c>, spec API §5.7). A wrong type would mislead
/// the clients that are generated from it; so the answer becomes a 500 that says what differs, and the test that asked fails.
/// </summary>
public static class AnswerTypes
{
    private static int _on;

    /// <summary>Switches the check on for every host that this process builds from now on; called by the module initializer of a test project.</summary>
    public static void Check()
    {
        if (Interlocked.Exchange(ref _on, 1) == 0)
        {
            DiagnosticListener.AllListeners.Subscribe(new Listeners());
        }
    }

    /// <summary>Adds the check to one host.</summary>
    /// <param name="services">The services of the host.</param>
    public static void Add(IServiceCollection services) => services.AddSingleton<IStartupFilter, Filter>();

    internal static async Task RunAsync(HttpContext http, RequestDelegate next)
    {
        var real = http.Response.Body;
        await using var answer = new AnswerStream(http, real);
        http.Response.Body = answer;
        try
        {
            await next(http).ConfigureAwait(false);
        }
        finally
        {
            http.Response.Body = real;
        }

        if (Wrong(http, answer) is { } wrong)
        {
            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await http.Response.WriteAsync(wrong, Encoding.UTF8).ConfigureAwait(false);
        }
        else
        {
            await answer.SendAsync().ConfigureAwait(false);
        }
    }

    private static string? Wrong(HttpContext http, AnswerStream answer)
    {
        var status = http.Response.StatusCode;
        if (http.Response.HasStarted || status is < 200 or > 299 || http.GetEndpoint() is not { } endpoint)
        {
            return null;
        }

        var declared = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Where(m => m.StatusCode is >= 200 and <= 299).ToList();
        if (declared.Count == 0)
        {
            return null;
        }

        var name = $"{http.Request.Method} {(endpoint as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText}";
        if (declared.LastOrDefault(m => m.StatusCode == status) is not { } match)
        {
            return $"{name} answers {status}, but names only {string.Join(", ", declared.Select(m => m.StatusCode))}: add Produces for it.";
        }

        if (match.Type is null || match.Type == typeof(void))
        {
            return answer.Held.Length == 0 ? null : $"{name} answers {status} with JSON, but names no type for it.";
        }

        if (answer.Held.Length == 0)
        {
            return answer.Passed ? null : $"{name} answers {status} without a body, but names {match.Type.Name}.";
        }

        var differences = JsonShape.Differences(answer.Held, match.Type, http.RequestServices.GetServices<ApiTextType>().Select(t => (t.Type, JsonValueKind.String))
            .Concat(http.RequestServices.GetServices<ApiObjectType>().Select(t => (t.Type, JsonValueKind.Object))).DistinctBy(t => t.Type).ToDictionary());
        return differences.Count == 0 ? null : $"{name} does not answer what it names ({match.Type.Name}):\n{string.Join('\n', differences)}";
    }

    private sealed class Filter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, run) => RunAsync(http, run));
            next(app);
        };
    }

    // Every .NET host says that it is being built; the test hosts of ASP.NET Core (WebApplicationFactory) use the same way in.
    private sealed class Listeners : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.Extensions.Hosting")
            {
                value.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == "HostBuilding" && value.Value is IHostBuilder host)
            {
                host.ConfigureServices((_, services) => Add(services));
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
