using Watchpoint.Portal.Signer;

// "make-key <key id> <file>" makes a key file for tests and for setting up; the three passphrases come from the input, one a line.
if (args is ["make-key", var keyId, var path])
{
    var passphrases = Enumerable.Range(0, 3).Select(_ => Console.ReadLine() ?? "").ToList();
    var (file, publicKey) = KeyFile.Create(keyId, passphrases);
    await using var target = new StreamWriter(new FileStream(path, FileMode.CreateNew));
    await target.WriteAsync(file);
    await Console.Out.WriteLineAsync($"{keyId} {Convert.ToBase64String(publicKey)}");
    return;
}

// "ready" is the question of the container's health check. The signer listens only when its key, its certificate and its file are there,
// so a connection says enough, without a certificate and without a word about keys.
if (args is ["ready"])
{
    using var client = new System.Net.Sockets.TcpClient();
    try
    {
        await client.ConnectAsync("127.0.0.1", new ConfigurationBuilder().AddEnvironmentVariables().Build().GetValue("Signer:Port", new SignerOptions().Port));
    }
    catch (System.Net.Sockets.SocketException)
    {
        Environment.ExitCode = 1;
    }

    return;
}

await using var app = SignerApp.Build(args);
await app.RunAsync();
