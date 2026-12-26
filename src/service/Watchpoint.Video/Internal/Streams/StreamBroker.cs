using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;

namespace Watchpoint.Video.Internal.Streams;

/// <summary>A stream of a camera in the gateway (spec VID §6): live, shared by everybody who watches it, or a recording, for one viewer.</summary>
/// <param name="camera">The camera.</param>
/// <param name="profile">The profile.</param>
/// <param name="playback">Which part of the recording; <see langword="null"/> for live.</param>
internal sealed class LiveStream(DeviceId camera, StreamProfile profile, Playback? playback = null)
{
    public Playback? Playback { get; } = playback;

    /// <summary>Gets what makes it the same stream for the next one who asks: a recording is nobody else's.</summary>
    public (DeviceId, StreamProfile, Playback?) Key => (Camera, Profile, Playback);

    public DeviceId Camera { get; } = camera;

    public StreamProfile Profile { get; } = profile;

    /// <summary>Gets the name in go2rtc. Random: an address whose path is the name of a stream is that stream for go2rtc.</summary>
    public string Name { get; private set; } = NewName();

    /// <summary>Gets the lock of the source: asking the connector and telling go2rtc are one step.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Gets or sets the address go2rtc has. It holds the password.</summary>
    public string? Address { get; set; }

    public StreamSource? Source { get; set; }

    public int Viewers { get; set; }

    public bool HadViewer { get; set; }

    public DateTimeOffset LastUsed { get; set; }

    /// <summary>Gets or sets a value indicating whether the stream was given up: whoever still holds it asks for a new one.</summary>
    public bool Dropped { get; set; }

    /// <summary>Takes another name: for go2rtc it is another stream.</summary>
    /// <returns>The old name.</returns>
    public string Rename()
    {
        var old = Name;
        Name = NewName();
        return old;
    }

    /// <summary>Returns the camera and the profile only.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{(Playback is null ? "live" : "playback")}-{Camera.Value:N}-{Profile}";

    private static string NewName() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}

/// <summary>
/// The streams of this node (spec VID §6). A connector is asked for the source at every request, so that a camera that was disabled or got another password is
/// noticed; the camera itself is connected once, however many watch.
/// </summary>
internal sealed class StreamBroker : IAsyncDisposable
{
    /// <summary>How long before the end of a source a new one is asked for.</summary>
    private static readonly TimeSpan _refreshBefore = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(1);

    /// <summary>How long a recording stays after its viewer. One that nobody came for stays as long as its ticket is good, and this long for the connection.</summary>
    private static readonly TimeSpan _playbackIdle = TimeSpan.FromSeconds(5);

    private readonly ICameras _cameras;
    private readonly IGatewayClient _gateway;
    private readonly GatewayMonitor _monitor;
    private readonly Tickets _tickets;
    private readonly VideoSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StreamBroker> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<(DeviceId, StreamProfile, Playback?), LiveStream> _streams = [];
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;

    public StreamBroker(ICameras cameras, IGatewayClient gateway, GatewayMonitor monitor, Tickets tickets, VideoSettings settings, TimeProvider time, ILogger<StreamBroker> logger)
    {
        (_cameras, _gateway, _monitor, _tickets, _settings, _time, _logger) = (cameras, gateway, monitor, tickets, settings, time, logger);
        _monitor.Up += RegisterAgainAsync;
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _streams.Count;
            }
        }
    }

    /// <summary>Gets how many of them are recordings.</summary>
    public int Playbacks
    {
        get
        {
            lock (_lock)
            {
                return _streams.Values.Count(s => s.Playback is not null);
            }
        }
    }

    /// <summary>Starts the clean-up.</summary>
    public void Start() => _loop = Task.Run(RunAsync);

    /// <summary>The stream of a camera, ready in the gateway.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stream.</returns>
    public async Task<Result<LiveStream>> GetAsync(DeviceId camera, StreamProfile profile, CancellationToken ct)
    {
        if (!_monitor.IsUp)
        {
            return VideoErrors.GatewayUnavailableError();
        }

        while (true)
        {
            LiveStream stream;
            lock (_lock)
            {
                if (!_streams.TryGetValue((camera, profile, null), out stream!))
                {
                    stream = new LiveStream(camera, profile);
                    _streams[stream.Key] = stream;
                }

                stream.LastUsed = _time.GetUtcNow();
            }

            await stream.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (stream.Dropped)
                {
                    continue;
                }

                var refreshed = await RefreshAsync(stream, ct).ConfigureAwait(false);
                return refreshed.IsSuccess ? stream : refreshed.Error;
            }
            finally
            {
                stream.Gate.Release();
            }
        }
    }

    /// <summary>A recording of a camera, ready in the gateway for one viewer.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="playback">Which part.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The stream.</returns>
    public async Task<Result<LiveStream>> PlayAsync(DeviceId camera, Playback playback, CancellationToken ct)
    {
        if (!_monitor.IsUp)
        {
            return VideoErrors.GatewayUnavailableError();
        }

        var stream = new LiveStream(camera, StreamProfile.Main, playback) { LastUsed = _time.GetUtcNow() };
        lock (_lock)
        {
            if (_streams.Values.Count(s => s.Playback is not null) >= _settings.MaxPlaybackSessions)
            {
                return VideoErrors.PlaybackLimitReachedError(_settings.MaxPlaybackSessions);
            }

            _streams[stream.Key] = stream;
        }

        await stream.Gate.WaitAsync(ct).ConfigureAwait(false);
        var ready = false;
        try
        {
            var asked = await RefreshAsync(stream, ct).ConfigureAwait(false);
            ready = asked.IsSuccess;
            stream.LastUsed = _time.GetUtcNow();
            return ready ? stream : asked.Error;
        }
        finally
        {
            if (!ready)
            {
                lock (_lock)
                {
                    stream.Dropped = true;
                    _streams.Remove(stream.Key);
                }
            }

            stream.Gate.Release();
        }
    }

    /// <summary>Counts a viewer in or out.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="change">1 or −1.</param>
    /// <returns>Whether the stream is still there.</returns>
    public bool TryCount(LiveStream stream, int change)
    {
        lock (_lock)
        {
            if (stream.Dropped)
            {
                return false;
            }

            stream.Viewers += change;
            stream.HadViewer = true;
            stream.LastUsed = _time.GetUtcNow();
            return true;
        }
    }

    /// <summary>Stops. The node does so before it stops the program, and the container once more at the end.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        _monitor.Up -= RegisterAgainAsync;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stopping.Dispose();
    }

    /// <summary>Drops the streams nobody uses, and asks again for sources that end soon.</summary>
    internal async Task TidyAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        List<LiveStream> all;
        lock (_lock)
        {
            all = [.. _streams.Values];
        }

        foreach (var stream in all)
        {
            // A stream somebody works on is in use.
            if (!await stream.Gate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                if (TryDrop(stream, now))
                {
                    await _gateway.DeleteStreamAsync(stream.Name, ct).ConfigureAwait(false);
                }
                else if (stream.Source?.ExpiresAt is { } end && now >= end - _refreshBefore)
                {
                    await RefreshAsync(stream, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                stream.Gate.Release();
            }
        }
    }

    private bool TryDrop(LiveStream stream, DateTimeOffset now)
    {
        if (_tickets.IsWaitedFor(stream))
        {
            return false;
        }

        lock (_lock)
        {
            if (stream.Viewers > 0 || now - stream.LastUsed < IdleOf(stream))
            {
                return false;
            }

            stream.Dropped = true;
            return _streams.Remove(stream.Key);
        }
    }

    private TimeSpan IdleOf(LiveStream stream) =>
        stream.Playback is null ? _settings.StreamIdleTimeout : stream.HadViewer ? _playbackIdle : Tickets.Life + _playbackIdle;

    private bool IsUnwatched(LiveStream stream)
    {
        lock (_lock)
        {
            return stream.Viewers == 0;
        }
    }

    /// <summary>Asks the connector where the stream is and tells go2rtc, if that changed.</summary>
    private async Task<Result> RefreshAsync(LiveStream stream, CancellationToken ct)
    {
        if (!_cameras.Find(stream.Camera).TryGetValue(out var camera, out var error)
            || !(await AskAsync(camera, stream, ct).ConfigureAwait(false)).TryGetValue(out var source, out error))
        {
            return _cameras.Shown(stream.Camera, error);
        }

        if (StreamSources.For(source) is not { } address)
        {
            VideoLog.SourceFailed(_logger, stream.Camera.Value, "address");
            return VideoProviderErrors.SourceFailedError();
        }

        if (address != stream.Address)
        {
            if (stream.Address is not null && IsUnwatched(stream))
            {
                // go2rtc may still be trying the old address for somebody who has left, and lets nobody else in meanwhile.
                await _gateway.DeleteStreamAsync(stream.Rename(), ct).ConfigureAwait(false);
            }

            var put = await _gateway.PutStreamAsync(stream.Name, address, ct).ConfigureAwait(false);
            if (!put.IsSuccess)
            {
                return put;
            }

            VideoLog.StreamRegistered(_logger, stream.Camera.Value, stream.Profile);
        }

        (stream.Address, stream.Source) = (address, source);
        return Result.Success();
    }

    /// <summary>A recording goes on where the source that ends will have got to: go2rtc takes the new one then.</summary>
    private ValueTask<Result<StreamSource>> AskAsync(CameraProvider camera, LiveStream stream, CancellationToken ct)
    {
        if (stream.Playback is not { } playback)
        {
            return camera.Provider.GetLiveSourceAsync(camera.Handle, stream.Profile, ct);
        }

        var now = _time.GetUtcNow();
        return camera.Provider.GetPlaybackSourceAsync(camera.Handle, playback.PositionAt(stream.Source?.ExpiresAt is { } end && end > now ? end : now), playback.Speed, ct);
    }

    /// <summary>go2rtc was started again and knows nothing.</summary>
    private async Task RegisterAgainAsync(CancellationToken ct)
    {
        List<LiveStream> all;
        lock (_lock)
        {
            all = [.. _streams.Values];
        }

        foreach (var stream in all)
        {
            await stream.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (stream is { Address: { } address, Dropped: false } && !(await _gateway.PutStreamAsync(stream.Name, address, ct).ConfigureAwait(false)).IsSuccess)
                {
                    stream.Address = null;
                }
            }
            finally
            {
                stream.Gate.Release();
            }
        }
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(_interval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                try
                {
                    await TidyAsync(_stopping.Token).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // One stream that cannot be tidied does not stop the others.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    VideoLog.TidyFailed(_logger, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The node stops.
        }
    }
}
