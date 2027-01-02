using Watchpoint.PushRelay;
using Watchpoint.PushRelay.Storage;

// "migrate" creates or updates the database as its owner and ends; without it the relay serves requests.
if (args is ["migrate", .. var rest])
{
    await DatabaseSetup.RunAsync(new ConfigurationBuilder().AddEnvironmentVariables().AddKeyPerFile(RelayApp.SecretFiles, optional: true).AddCommandLine(rest).Build(), CancellationToken.None);
    return;
}

await using var app = RelayApp.Build(args);
await DatabaseSetup.VerifyAsync(app.Services, CancellationToken.None);
await app.RunAsync();
