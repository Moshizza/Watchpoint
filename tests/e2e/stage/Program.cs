using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Integrations.Testing;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;

// Usage: Watchpoint.E2e.Stage <output folder> <folder of the connector projects>
// Writes <output>/builtin/<connector> (Integrations:BuiltinPath = <output>/builtin) and <output>/dev-keys/<key>.pub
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

if (args is not [var folder, var integrations])
{
    await Console.Error.WriteLineAsync("usage: Watchpoint.E2e.Stage <output folder> <connector projects> | secret <data folder> <name>");
    return 64;
}

var output = Path.GetFullPath(folder);
if (Directory.Exists(output))
{
    Directory.Delete(output, recursive: true);
}

using var key = new TestKey("e2e-dev");
key.WriteDevelopmentKey(Path.Combine(output, "dev-keys"));
Stage("Simulator", SimulatorPackage.Stage);
Stage("Snmp", SnmpPackage.Stage);
Stage("Modbus", ModbusPackage.Stage);
Console.WriteLine(output);
return 0;

// Each connector's own files come from its project: in the build output they would overwrite each other (every package has a manifest.json).
void Stage(string connector, Func<string, string, string, TestKey, string> stage) =>
    stage(Path.Combine(integrations, "Watchpoint.Integration." + connector), AppContext.BaseDirectory, Path.Combine(output, "builtin", connector.ToLowerInvariant()), key);
