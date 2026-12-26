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

await using var app = SignerApp.Build(args);
await app.RunAsync();
