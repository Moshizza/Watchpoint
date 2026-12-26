using Microsoft.Extensions.Logging;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Gateway;

/// <summary>
/// Watches the gateway (spec VID §4): whether it answers, and that it sends nothing to a viewer the node has ended. go2rtc has no call to end a viewer, so the
/// last way to do it is to start it again; the other viewers connect again by themselves.
/// </summary>
internal sealed class GatewayMonitor(IGatewayProcess process, IGatewayFiles files, IGatewayClient client, VideoSettings settings, TimeProvider time, ILogger<GatewayMonitor> logger) : IAsyncDisposable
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
    private volatile bool _settled;

    /// <summary>Raised when the gateway answers after it did not: it has forgotten every stream.</summary>
    public event Func<CancellationToken, Task>? Up;

    /// <summary>Gets the user agents of the viewers that may be there.</summary>
    public Func<IReadOnlySet<string>> Viewers { get; set; } = () => new HashSet<string>();

    public bool Installed => files.Installed;

    /// <summary>Gets a value indicating whether the first program has not answered yet, for less than about 10 s.</summary>
    public bool IsStarting => !_settled && _missed <= QuickChecks;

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
            _settled = true;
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
        if (files.Installed)
        {
            _loop = Task.Run(RunAsync);
        }
        else
        {
            VideoLog.GatewayMissing(logger, files.Program);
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
        var started = false;
        try
        {
            while (true)
            {
                var wake = Volatile.Read(ref _wake).Task;
                var failed = false;
                try
                {
                    if (!started)
                    {
                        await process.StartAsync(files.Prepare(), ct).ConfigureAwait(false);
                        started = true;
                    }

                    await CheckAsync(ct).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Whatever went wrong: without the watch nobody ends a viewer that did not end, and the node has no video.
                catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    // The gateway is greeted as new in the next round, so that what was left undone is done.
                    failed = true;
                    _settled = true;
                    _version = null;
                    VideoLog.WatchFailed(logger, ex.GetType().Name);
                }

                using var nap = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await Task.WhenAny(Task.Delay(failed || IsUp || _missed > QuickChecks ? _interval : _startInterval, time, nap.Token), wake).ConfigureAwait(false);
                await nap.CancelAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The node stops.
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
        _settled = true;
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
