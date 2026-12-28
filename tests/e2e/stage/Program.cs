using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Integrations.Testing;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;

// Usage: Watchpoint.E2e.Stage <output folder>
// Writes <output>/builtin/simulator (Integrations:BuiltinPath = <output>/builtin) and <output>/dev-keys/<key>.pub
// (copied by the harness into each node's <Paths:Packages>/dev-keys).
// Usage: Watchpoint.E2e.Stage secret <data folder of a node> <name>
// Stores a bootstrap secret of a node that never ran; the value is read from the standard input.
if (args is ["secret", var data, var name])
{
    var options = new SecretsOptions { DataDirectory = Path.GetFullPath(data) };
    var keys = new MasterKeyAccessor(options, _ => null, NullLogger<MasterKeyAccessor>.Instance);
    var value = Encoding.UTF8.GetBytes((await Console.In.ReadToEndAsync()).TrimEnd());
    var written = new BootstrapSecretStore(options, keys, NullLogger<BootstrapSecretStore>.Instance).Write(name, value);
    if (written.IsSuccess)
    {
        return 0;
    }

    await Console.Error.WriteLineAsync(written.Error.Code.Value);
    return 1;
}

if (args.Length != 1)
{
    await Console.Error.WriteLineAsync("usage: Watchpoint.E2e.Stage <output folder> | secret <data folder> <name>");
    return 64;
}

var output = Path.GetFullPath(args[0]);
if (Directory.Exists(output))
{
    Directory.Delete(output, recursive: true);
}

using var key = new TestKey("e2e-dev");
key.WriteDevelopmentKey(Path.Combine(output, "dev-keys"));
SimulatorPackage.Stage(AppContext.BaseDirectory, Path.Combine(output, "builtin", "simulator"), key);
Console.WriteLine(output);
return 0;
