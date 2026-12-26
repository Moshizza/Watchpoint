using Microsoft.Extensions.Logging;
using Watchpoint.Hosting.Supervision;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Gateway;

/// <summary>Starts go2rtc; a stand-in in tests.</summary>
internal interface IGatewayProcess
{
    bool Installed { get; }

    string Program { get; }

    /// <summary>Raised when the program ended or is being ended; the supervisor starts it again.</summary>
    event Action? Ended;

    Task StartAsync(CancellationToken ct);

    Task RestartAsync(CancellationToken ct);
}

internal sealed class GatewayProcess(GatewayFiles files, ISupervisor supervisor) : IGatewayProcess
{
    private ISupervisedProcessHandle? _handle;

    public bool Installed => files.Installed;

    public string Program => files.Program;

    public event Action? Ended;

    public async Task StartAsync(CancellationToken ct)
    {
        _handle = await supervisor.StartAsync(files.Prepare(), ct).ConfigureAwait(false);
        _handle.StateChanged += (_, state) =>
        {
            if (state != SupervisedProcessState.Running)
            {
                Ended?.Invoke();
            }
        };
    }

    public Task RestartAsync(CancellationToken ct) => _handle?.RestartAsync(ct) ?? Task.CompletedTask;
}

/// <summary>
/// Watches the gateway (spec VID §4): whether it answers, and that it sends nothing to a viewer the node has ended. go2rtc has no call to end a viewer, so the
/// last way to do it is to start it again; the other viewers connect again by themselves.
/// </summary>
internal sealed class GatewayMonitor(IGatewayProcess process, IGatewayClient client, VideoSettings settings, TimeProvider time, ILogger<GatewayMonitor> logger) : IAsyncDisposable
{
    /// <summary>How long go2rtc may still list a viewer that ended: it notices after about 30 s that a WebRTC client is gone (ADR-004).</summary>
    public static readonly TimeSpan EndedGrace = TimeSpan.FromSeconds(45);

    /// <summary>How the user agent of a viewer starts.</summary>
    public const string ViewerAgent = "wp-viewer-";

    private static readonly TimeSpan _startInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(10);
    private const int MissedAnswers = 3;
    private const int QuickChecks = 40;
    private const int SlowChecks = 30;

    private readonly Dictionary<string, DateTimeOffset> _strays = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _generation;
    private int _missed;
    private int _forcedRestarts;
    private volatile string? _version;

    /// <summary>Raised when the gateway answers after it did not: it has forgotten every stream.</summary>
    public event Func<CancellationToken, Task>? Up;

    /// <summary>Gets the user agents of the viewers that may be there.</summary>
    public Func<IReadOnlySet<string>> Viewers { get; set; } = () => new HashSet<string>();

    public bool Installed => process.Installed;

    public bool IsUp => _version is not null;

    public string? Version => _version;

    public int ForcedRestarts => Volatile.Read(ref _forcedRestarts);

    /// <summary>One look at the gateway.</summary>
    internal async Task CheckAsync(CancellationToken ct)
    {
        var generation = Volatile.Read(ref _generation);
        var version = await client.VersionAsync(ct).ConfigureAwait(false);
        if (generation != Volatile.Read(ref _generation))
        {
            // The answer of a program that has ended since.
            return;
        }

        if (version is null)
        {
            // Hung, or given up by the supervisor after too many failures.
            _missed++;
            if (_version is not null ? _missed >= MissedAnswers : _missed > QuickChecks && (_missed - QuickChecks) % SlowChecks == 0)
            {
                _version = null;
                VideoLog.GatewayDown(logger, "no answer");
                await process.RestartAsync(ct).ConfigureAwait(false);
            }

            return;
        }

        _missed = 0;
        if (_version is null)
        {
            _strays.Clear();
            _version = version;
            VideoLog.GatewayUp(logger, version, settings.WebRtcPort);
            if (Up is { } up)
            {
                await up(ct).ConfigureAwait(false);
            }
        }

        await EndStraysAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Starts the gateway and the watch, once the node has cleaned up what an earlier one left.</summary>
    public void Start()
    {
        if (process.Installed)
        {
            _loop = Task.Run(RunAsync);
        }
        else
        {
            VideoLog.GatewayMissing(logger, process.Program);
        }
    }

    /// <summary>Stops. The node does so before it stops the program, and the container once more at the end.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stopping.Dispose();
    }

    private async Task RunAsync()
    {
        var ct = _stopping.Token;
        process.Ended += OnEnded;
        try
        {
            await process.StartAsync(ct).ConfigureAwait(false);
            while (true)
            {
                var wake = Volatile.Read(ref _wake).Task;
                await CheckAsync(ct).ConfigureAwait(false);
                using var nap = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await Task.WhenAny(Task.Delay(IsUp || _missed > QuickChecks ? _interval : _startInterval, time, nap.Token), wake).ConfigureAwait(false);
                await nap.CancelAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The node stops.
        }
#pragma warning disable CA1031 // A node without video is still a node.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            VideoLog.GatewayDown(logger, ex.GetType().Name);
        }
        finally
        {
            process.Ended -= OnEnded;
            _version = null;
        }
    }

    private void OnEnded()
    {
        if (_version is not null && !_stopping.IsCancellationRequested)
        {
            VideoLog.GatewayDown(logger, "the program ended");
        }

        // The next one knows no stream: it has to be greeted as new, however quickly it is there.
        Interlocked.Increment(ref _generation);
        _version = null;
        _missed = 0;
        Interlocked.Exchange(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private async Task EndStraysAsync(CancellationToken ct)
    {
        var known = Viewers();
        if (await client.ConsumersAsync(ct).ConfigureAwait(false) is not { } consumers)
        {
            return;
        }

        var now = time.GetUtcNow();
        var strays = consumers.Where(a => a.StartsWith(ViewerAgent, StringComparison.Ordinal) && !known.Contains(a)).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _strays.Keys.Where(a => !strays.Contains(a)).ToList())
        {
            _strays.Remove(gone);
        }

        foreach (var stray in strays)
        {
            _strays.TryAdd(stray, now);
        }

        var late = _strays.Values.Count(since => now - since >= EndedGrace);
        if (late > 0)
        {
            VideoLog.GatewayForcedRestart(logger, late, (int)EndedGrace.TotalSeconds);
            Interlocked.Increment(ref _forcedRestarts);
            _strays.Clear();
            _version = null;
            await process.RestartAsync(ct).ConfigureAwait(false);
        }
    }
}
