namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>How a supervised helper process is started.</summary>
/// <param name="Name">Its name (logs, cgroup and job names): lowercase letters, digits and <c>-</c>.</param>
/// <param name="Program">The program: an apphost, or a <c>.dll</c> run with the current <c>dotnet</c>.</param>
/// <param name="Arguments">The arguments (no shell interpretation).</param>
/// <param name="Environment">Environment variables added for the process (the one-time token goes here, never on the command line).</param>
/// <param name="Limits">Its resource limits (IHO §6.3).</param>
public sealed record HostProcessStart(string Name, string Program, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, HostResourceLimits Limits);
