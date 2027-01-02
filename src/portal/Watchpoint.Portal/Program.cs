using Watchpoint.Licensing.Format;
using Watchpoint.Portal;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Push;
using Watchpoint.Portal.Storage;

// "migrate" creates or updates the database as its owner and ends; without it the portal serves requests.
if (args is ["migrate", .. var rest])
{
    await DatabaseSetup.RunAsync(new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().AddKeyPerFile(PortalApp.SecretFiles, optional: true).AddCommandLine(rest).Build(), CancellationToken.None);
    return;
}

// "answer-key" prints the public half of the key that signs the answers to check-ins: it goes into a release of the product.
if (args is ["answer-key"])
{
    await using var configured = PortalApp.Build([]);
    await Console.Out.WriteLineAsync(configured.Services.GetRequiredService<AnswerKey>().PublicHalf());
    return;
}

// "push-key" prints the public half of the key for the push relay: it goes into the relay's settings.
if (args is ["push-key"])
{
    await using var configured = PortalApp.Build([]);
    await Console.Out.WriteLineAsync(Convert.ToBase64String(Signatures.PublicKeyOf(configured.Services.GetRequiredService<PushKey>().Value)));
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
_ = app.Services.GetRequiredService<AnswerKey>().IsReady; // What is wrong with it is in the log from the start on.
_ = app.Services.GetRequiredService<PushKey>(); // A key that is none stops the start.
await app.RunAsync();
