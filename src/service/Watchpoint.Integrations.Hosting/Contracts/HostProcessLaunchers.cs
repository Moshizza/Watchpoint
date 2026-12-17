using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Internal.Isolated;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>The launcher of helper processes on this machine: the resource limiter chosen by capability probe (IHO §6.3).</summary>
public static class HostProcessLaunchers
{
    /// <summary>Creates the launcher of this machine.</summary>
    /// <param name="options">The hosting options (cgroup root).</param>
    /// <param name="logger">Logs a limiter fallback and limits that could not be applied.</param>
    /// <returns>The launcher.</returns>
    public static IHostProcessLauncher ForMachine(HostingOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        return new LimitedProcessLauncher(ResourceLimiters.Select(ResourceLimiters.ForPlatform(options), logger), logger);
    }
}
