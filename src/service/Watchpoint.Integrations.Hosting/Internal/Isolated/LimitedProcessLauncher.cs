using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>Starts a helper process (the script host) under the machine's resource limiter, as integration hosts are (IHO §6.3).</summary>
internal sealed class LimitedProcessLauncher(IResourceLimiter limiter, ILogger logger) : IHostProcessLauncher
{
    /// <summary>Gets the limiter applying the limits.</summary>
    public IResourceLimiter Limiter => limiter;

    public ISupervisedHostProcess Launch(HostProcessStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var info = StartInfo(start);
        limiter.Prepare(info, start.Limits);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {info.FileName}.");
        try
        {
            limiter.Apply(process, start.Name, start.Limits);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            HostingLog.LimitsNotApplied(logger, start.Name, limiter.Name, ex.Message);
        }

        return new LimitedProcess(process, tail => limiter.ExitReason(start.Name, tail), () => limiter.Release(start.Name));
    }

    /// <summary>The start of the process: the apphost, or <c>dotnet &lt;dll&gt;</c>; its environment additions.</summary>
    internal static ProcessStartInfo StartInfo(HostProcessStart start)
    {
        var dll = start.Program.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || (!File.Exists(start.Program) && File.Exists(Path.ChangeExtension(start.Program, ".dll")));
        var info = new ProcessStartInfo(dll ? DotnetPath() : start.Program)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(start.Program) is { Length: > 0 } dir ? dir : AppContext.BaseDirectory,
        };
        if (dll)
        {
            info.ArgumentList.Add(Path.ChangeExtension(start.Program, ".dll"));
        }

        foreach (var arg in start.Arguments)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var (name, value) in start.Environment)
        {
            info.Environment[name] = value;
        }

        return info;
    }

    private static string DotnetPath() =>
        Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? current : "dotnet";
}
