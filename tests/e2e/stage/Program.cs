using Watchpoint.Integrations.Testing;

// Usage: Watchpoint.E2e.Stage <output folder>
// Writes <output>/builtin/simulator (Integrations:BuiltinPath = <output>/builtin) and <output>/dev-keys/<key>.pub
// (copied by the harness into each node's <Paths:Packages>/dev-keys).
if (args.Length != 1)
{
    await Console.Error.WriteLineAsync("usage: Watchpoint.E2e.Stage <output folder>");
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
