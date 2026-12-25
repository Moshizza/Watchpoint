using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>
/// Installs a paired remote host as a service (IHO-U-047): a systemd unit on Linux (system user <c>watchpoint-host</c> owning the
/// data folder, restarted always, sandboxed: read-only system, private temp, no new privileges), a Windows service otherwise
/// (virtual account <c>NT SERVICE\WatchpointIntegrationHost</c>, data folder restricted to it, SYSTEM and Administrators, restarted
/// on failure). Uninstalling stops and removes the service and keeps the data folder (the pairing, buffered observations).
/// </summary>
/// <param name="run">Runs a command (program, arguments) and returns its exit code.</param>
/// <param name="files">Writes (path, text) or, with <see langword="null"/> text, deletes a file.</param>
/// <param name="output">Where progress is written.</param>
internal sealed class ServiceInstaller(Func<string, IReadOnlyList<string>, int> run, Action<string, string?> files, TextWriter output)
{
    /// <summary>The systemd unit's name.</summary>
    public const string UnitName = "watchpoint-integration-host";

    /// <summary>The systemd unit's file.</summary>
    public const string UnitFile = "/etc/systemd/system/" + UnitName + ".service";

    /// <summary>The Windows service's name.</summary>
    public const string WindowsName = "WatchpointIntegrationHost";

    /// <summary>The Linux system user the service runs as, by default.</summary>
    public const string DefaultUser = "watchpoint-host";

    /// <summary>The systemd unit of the host.</summary>
    /// <param name="command">The program and its first arguments (the host's executable, or <c>dotnet</c> and its dll).</param>
    /// <param name="dataDirectory">The data folder.</param>
    /// <param name="user">The user it runs as.</param>
    public static string SystemdUnit(IReadOnlyList<string> command, string dataDirectory, string user)
    {
        ArgumentNullException.ThrowIfNull(command);
        var exec = string.Join(' ', command.Concat(["run", ServiceRestart.Flag, "--data", dataDirectory]).Select(SystemdQuote));
        return $"""
            [Unit]
            Description=Watchpoint integration host
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            ExecStart={exec}
            User={user}
            Restart=always
            RestartSec=10
            KillSignal=SIGINT
            TimeoutStopSec=30
            NoNewPrivileges=true
            PrivateTmp=true
            ProtectSystem=strict
            ProtectHome=true
            ReadWritePaths={SystemdQuote(dataDirectory)}
            UMask=0077

            [Install]
            WantedBy=multi-user.target

            """.ReplaceLineEndings("\n");
    }

    /// <summary>The Windows service's <c>binPath</c>: the command line the service control manager runs.</summary>
    public static string WindowsCommandLine(IReadOnlyList<string> command, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(command);
        return string.Join(' ', command.Concat(["run", ServiceRestart.Flag, "--data", dataDirectory]).Select(WindowsQuote));
    }

    /// <summary>The program that runs this host: its executable, or <c>dotnet</c> and its dll.</summary>
    public static IReadOnlyList<string> CurrentCommand()
    {
        var process = Environment.ProcessPath ?? throw new InvalidOperationException("The host's executable is not known.");
        return Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [process, typeof(ServiceInstaller).Assembly.Location]
            : [process];
    }

    /// <summary>Installs and starts the service.</summary>
    public int Install(IReadOnlyList<string> command, string dataDirectory, string? user, bool linux)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!new RemoteHostStore(dataDirectory).IsPaired)
        {
            output.WriteLine($"Not paired (no configuration in {dataDirectory}); run 'pair <code> <address>' first.");
            return HostExitCodes.NotPaired;
        }

        if (linux)
        {
            user ??= DefaultUser;
            if (run("id", ["-u", user]) != 0
                && Step("useradd", ["--system", "--no-create-home", "--home-dir", dataDirectory, "--shell", "/usr/sbin/nologin", user]) is { } created)
            {
                return created;
            }

            if (Step("chown", ["-R", user, dataDirectory]) is { } owned)
            {
                return owned;
            }

            files(UnitFile, SystemdUnit(command, dataDirectory, user));
            return Step("systemctl", ["daemon-reload"]) ?? Step("systemctl", ["enable", "--now", UnitName]) ?? Done($"Service {UnitName} installed and started (user {user}).");
        }

        var account = @"NT SERVICE\" + WindowsName;
        return Step("sc.exe", ["create", WindowsName, "binPath=", WindowsCommandLine(command, dataDirectory), "start=", "delayed-auto", "obj=", account, "DisplayName=", "Watchpoint integration host"])
            ?? Step("sc.exe", ["description", WindowsName, "Runs Watchpoint connectors on this machine for a Watchpoint site."])
            ?? Step("sc.exe", ["failure", WindowsName, "reset=", "86400", "actions=", "restart/10000/restart/10000/restart/60000"])
            ?? Step("sc.exe", ["failureflag", WindowsName, "1"])
            ?? Step("icacls", [dataDirectory, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", account + ":(OI)(CI)M", "/T"])
            ?? Step("sc.exe", ["start", WindowsName])
            ?? Done($"Service {WindowsName} installed and started.");
    }

    /// <summary>Stops and removes the service; the data folder stays.</summary>
    public int Uninstall(string dataDirectory, bool linux)
    {
        if (linux)
        {
            run("systemctl", ["disable", "--now", UnitName]);
            files(UnitFile, null);
            return Step("systemctl", ["daemon-reload"]) ?? Done($"Service {UnitName} removed; data kept in {dataDirectory}.");
        }

        run("sc.exe", ["stop", WindowsName]);
        return Step("sc.exe", ["delete", WindowsName]) ?? Done($"Service {WindowsName} removed; data kept in {dataDirectory}.");
    }

    /// <summary>Runs a process and waits for it (the real <c>run</c>).</summary>
    public static int RunProcess(string program, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Writes or deletes a file (the real <c>files</c>).</summary>
    public static void WriteFile(string path, string? text)
    {
        if (text is null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private int? Step(string program, IReadOnlyList<string> arguments)
    {
        var code = run(program, arguments);
        if (code == 0)
        {
            return null;
        }

        output.WriteLine($"'{program} {string.Join(' ', arguments)}' failed with exit code {code}.");
        return HostExitCodes.ServiceFailed;
    }

    private int Done(string message)
    {
        output.WriteLine(message);
        return 0;
    }

    private static string SystemdQuote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\"";

    private static string WindowsQuote(string value) =>
        value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"') ? value : "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}

/// <summary>The host as a Windows service: runs <see cref="RemoteHostRunner"/> until the service control manager stops it.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsHostService(string dataDirectory, bool restartedByService, ILoggerFactory loggers) : ServiceBase
{
    private readonly CancellationTokenSource _stop = new();
    private readonly ManualResetEventSlim _ended = new();
    private Task<int>? _running;

    protected override void OnStart(string[] args)
    {
        _running = Task.Run(() => RemoteHostRunner.RunAsync(dataDirectory, restartedByService, loggers, TimeProvider.System, _stop.Token));
        _ = WatchAsync(_running);
    }

    private async Task WatchAsync(Task<int> running)
    {
        int? exit = null;
        try
        {
            exit = await running.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // However it ended, the service stops with an error and is started again.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        _ended.Set();
        if (exit == HostExitCodes.Restart)
        {
            // Gone without reporting "stopped": a failure to the service control manager, which starts it again.
            Environment.Exit(HostExitCodes.Restart);
        }

        // Ended on its own (the node shut it down to restart it): the service stops with an error so that its recovery
        // actions (failure flag set at install) start it again, as systemd's Restart=always does.
        if (!_stop.IsCancellationRequested)
        {
            ExitCode = 1;
            Stop();
        }
    }

    protected override void OnStop()
    {
        _stop.Cancel();
        if (_running is not null)
        {
            // Connections stop within their grace (15 s); the service control manager waits for this method.
            _ended.Wait(TimeSpan.FromSeconds(30));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
            _ended.Dispose();
        }

        base.Dispose(disposing);
    }
}
