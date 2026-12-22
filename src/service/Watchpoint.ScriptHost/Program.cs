using Microsoft.Extensions.Logging;
using Watchpoint.ScriptHost;

var (options, error) = HostOptions.Parse(args, Environment.GetEnvironmentVariable);
if (options is null)
{
    await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
    return HostExitCodes.BadArguments;
}

// The token is read once; nothing started later should see it.
Environment.SetEnvironmentVariable(HostOptions.TokenVariable, null);
using var loggers = LoggerFactory.Create(b => b.AddProvider(new StderrLoggerProvider(TimeProvider.System)).SetMinimumLevel(LogLevel.Information));
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

using var client = new HostLinkClient(options, TimeProvider.System, loggers.CreateLogger("Watchpoint.ScriptHost"));
return await client.RunAsync(LinkChannel.Open(options.Endpoint), stop.Token).ConfigureAwait(false);
