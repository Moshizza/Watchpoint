using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Api.Internal.Live;

/// <summary>A hub call refused on purpose: a <see cref="HubException"/> whose message is one of our error codes (spec API §8.2).</summary>
internal static class LiveRefusal
{
    public static bool TryGetCode(Exception? exception, [NotNullWhen(true)] out string? code)
    {
        code = exception is HubException refusal && ErrorCode.Parse(refusal.Message).IsSuccess ? refusal.Message : null;
        return code is not null;
    }
}

/// <summary>Writes a refused hub call as event 2037 at Debug; the exception goes on to SignalR, which answers the client.</summary>
internal sealed class LiveRefusalFilter(ILoggerFactory loggers) : IHubFilter
{
    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Api.Live");

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        try
        {
            return await next(invocationContext).ConfigureAwait(false);
        }
        catch (HubException e) when (LiveRefusal.TryGetCode(e, out var code))
        {
            ApiLog.LiveCallRefused(_logger, invocationContext.Context.ConnectionId, invocationContext.HubMethodName, code);
            throw;
        }
    }
}

/// <summary>
/// The loggers of SignalR's connection handler of <see cref="LiveHub"/>, without the error its dispatcher writes for a refused call.
/// A wrapper, because the level filters of the logging framework do not see the exception and the host's Serilog does not use them.
/// </summary>
internal sealed class LiveRefusalLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    private const string DispatcherCategory = "Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher";

    public ILogger CreateLogger(string categoryName)
    {
        var logger = inner.CreateLogger(categoryName);
        return categoryName == DispatcherCategory ? new DispatcherLogger(logger) : logger;
    }

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    // The inner factory belongs to the host.
    public void Dispose()
    {
    }

    private sealed class DispatcherLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!LiveRefusal.TryGetCode(exception, out _))
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }
}
