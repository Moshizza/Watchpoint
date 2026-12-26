using Watchpoint.Portal;
using Watchpoint.Portal.Storage;

// "migrate" creates or updates the database as its owner and ends; without it the portal serves requests.
if (args is ["migrate", .. var rest])
{
    await DatabaseSetup.RunAsync(new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().AddKeyPerFile(PortalApp.SecretFiles, optional: true).AddCommandLine(rest).Build(), CancellationToken.None);
    return;
}

// "ready" is the question of the container's health check: 0 when the portal in this container works.
if (args is ["ready"])
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    try
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? "8080";
        Environment.ExitCode = (await http.GetAsync($"http://127.0.0.1:{port}/health/ready")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
    {
        Environment.ExitCode = 1;
    }

    return;
}

await using var app = PortalApp.Build(args);
await DatabaseSetup.VerifyAsync(app.Services, CancellationToken.None);
await app.RunAsync();
