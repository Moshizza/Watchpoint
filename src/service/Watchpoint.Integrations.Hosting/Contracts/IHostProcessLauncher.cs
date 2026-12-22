namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>Starts helper processes under the machine's resource limiter (IHO §6.3); tests use in-process fakes.</summary>
public interface IHostProcessLauncher
{
    /// <summary>Starts a process.</summary>
    /// <param name="start">What to start.</param>
    /// <returns>The started process.</returns>
    ISupervisedHostProcess Launch(HostProcessStart start);
}
