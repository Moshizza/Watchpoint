using Watchpoint.Portal;
using Watchpoint.Portal.Storage;

// "migrate" creates or updates the database as its owner and ends; without it the portal serves requests.
if (args is ["migrate", .. var rest])
{
    await DatabaseSetup.RunAsync(new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().AddCommandLine(rest).Build(), CancellationToken.None);
    return;
}

await using var app = PortalApp.Build(args);
await DatabaseSetup.VerifyAsync(app.Services, CancellationToken.None);
await app.RunAsync();
