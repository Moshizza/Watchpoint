using System.Collections.Concurrent;
using System.Diagnostics;
using Shouldly;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Logging;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>
/// The real integration host program in remote mode (IHO §8), as an operator runs it on another machine: <c>pair</c>
/// against the node's HTTPS API, then <c>run</c>, each in its own process with its own data folder. The program is the
/// build the test project deploys under <c>integration-host/</c>.
/// </summary>
internal sealed partial class RemoteHostProcess : IAsyncDisposable, INodeLog
{
    private const int TailLines = 200;
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();

    private RemoteHostProcess(Process process, string data)
    {
        _process = process;
        Data = data;
        process.OutputDataReceived += (_, e) => Keep(e.Data);
        process.ErrorDataReceived += (_, e) => Keep(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        NodeLogs.Add(this);
    }

    public string LogName => $"connector host {Path.GetFileName(Data)}";

    /// <summary>Gets the host's data folder (pairing, key, buffer, package cache).</summary>
    public string Data { get; }

    /// <summary>Gets whether the program has exited.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>Gets the last lines the program wrote (stdout and stderr), for diagnostics.</summary>
    public string Output => string.Join(Environment.NewLine, _output);

    public IReadOnlyList<string> LastLines(int count) => [.. _output.TakeLast(count)];

    /// <summary>Pairs a new data folder with a code of a node, the CA fingerprint given on the command line.</summary>
    public static async Task PairAsync(string code, Uri node, string caFingerprint, string data, CancellationToken ct)
    {
        var (exit, output) = await RunToEndAsync(["pair", code, node.ToString(), "--ca-fingerprint", caFingerprint, "--data", data], ct);
        exit.ShouldBe(0, output);
    }

    /// <summary>Starts <c>run</c> on a paired data folder.</summary>
    public static RemoteHostProcess Run(string data)
    {
        var process = Process.Start(Start(["run", "--data", data])) ?? throw new InvalidOperationException("The host program did not start.");
        return new RemoteHostProcess(process, data);
    }

    /// <summary>Runs the program to its end and returns its exit code and output.</summary>
    public static async Task<(int ExitCode, string Output)> RunToEndAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        using var process = Process.Start(Start(args)) ?? throw new InvalidOperationException("The host program did not start.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await stdout + Environment.NewLine + await stderr);
    }

    /// <summary>Kills the program (a crash or a power cut: nothing is flushed beyond what is on disk).</summary>
    public async Task KillAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        await _process.WaitForExitAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await KillAsync();
        _process.Dispose();
    }

    private static ProcessStartInfo Start(IReadOnlyList<string> args)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "integration-host");
        var dll = Path.Combine(folder, "Watchpoint.IntegrationHost.dll");
        var dotnet = Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? current
            : "dotnet";
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = folder,
        };
        start.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }

    private void Keep(string? line)
    {
        if (line is null)
        {
            return;
        }

        _output.Enqueue(line);
        while (_output.Count > TailLines && _output.TryDequeue(out _))
        {
        }
    }
}
