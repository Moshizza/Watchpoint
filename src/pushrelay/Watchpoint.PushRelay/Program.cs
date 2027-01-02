using Watchpoint.PushRelay;
using Watchpoint.PushRelay.Sites;
using Watchpoint.PushRelay.Storage;

// "migrate" creates or updates the database as its owner and ends; without it the relay serves requests.
if (args is ["migrate", .. var rest])
{
    await DatabaseSetup.RunAsync(new ConfigurationBuilder().AddEnvironmentVariables().AddKeyPerFile(RelayApp.SecretFiles, optional: true).AddCommandLine(rest).Build(), CancellationToken.None);
    return;
}

// "ready" is the question of the container's health check: 0 when the relay in this container works.
if (args is ["ready"])
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    try
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? "8080";
        Environment.ExitCode = (await http.GetAsync($"http://127.0.0.1:{port}/v1/health")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
    {
        Environment.ExitCode = 1;
    }

    return;
}

await using var app = RelayApp.Build(args);
await DatabaseSetup.VerifyAsync(app.Services, CancellationToken.None);

// "site <id> [on|off]" is for the staff: what a site sent, and the switch.
if (args is ["site", .. var site])
{
    Environment.ExitCode = await SiteSwitch.RunAsync(app.Services, site, Console.Out, CancellationToken.None) ? 0 : 1;
    return;
}

await app.RunAsync();
