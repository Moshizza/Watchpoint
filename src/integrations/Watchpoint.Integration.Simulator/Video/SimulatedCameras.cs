using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine.Video;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Simulator.Video;

/// <summary>
/// The video of the simulated cameras (C-SIM §6.7). Every camera has live video. Those with an odd number can move; every third has no recordings. The
/// recordings go back seven days and are missing in the last five minutes of every hour.
/// </summary>
/// <param name="time">The clock.</param>
/// <param name="isOnline">Whether the camera with a native id answers.</param>
internal sealed class SimulatedCameras(TimeProvider time, Func<string, bool> isOnline) : IVideoProvider, IAsyncDisposable
{
    private const string ExportType = "application/zip";
    private const int MaxKept = 100;
    private const int MaxExports = 10;
    private static readonly TimeSpan _recorded = TimeSpan.FromDays(7);

    /// <summary>How far back nothing is missing: what is done now, on the recording of now, does not depend on the minute.</summary>
    private static readonly TimeSpan _whole = TimeSpan.FromHours(1);
    private static readonly TimeSpan _playbackLife = TimeSpan.FromHours(1);

    /// <summary>The longest export, summed over its cameras: the file is kept in memory.</summary>
    private static readonly TimeSpan _longestExport = TimeSpan.FromHours(1);
    private static readonly TimeSpan _exportTime = TimeSpan.FromSeconds(2);

    private static readonly (PtzPreset Preset, CameraView View)[] _presets =
    [
        (new("1", "Entrance"), CameraView.Home), (new("2", "Gate"), new(90, -10, 2)), (new("3", "Car park"), new(180, -20, 1)),
    ];

    private readonly CameraStreamServer _server = new(time);
    private readonly ConcurrentDictionary<string, CameraMotion> _motions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<VideoBookmark>> _bookmarks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Export> _exports = new(StringComparer.Ordinal);
    private readonly Queue<(string Path, DateTimeOffset Until)> _playbacks = new();
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private int _numbers;

    /// <param name="Asked">When it was asked for.</param>
    /// <param name="File">The file; null when it would have been too long.</param>
    private sealed record Export(DateTimeOffset Asked, Task<byte[]>? File);

    /// <summary>Gets the number of open streams.</summary>
    internal int OpenStreams => _server.OpenStreams;

    public ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct)
    {
        var id = camera.Key.NativeId;
        var recorded = CameraFeatures.IsRecorded(id);
        return ValueTask.FromResult<Result<VideoCapabilities>>(new VideoCapabilities
        {
            Live = true,
            SubStream = true,
            Playback = recorded,
            PlaybackSpeeds = recorded ? [0.5, 2, 4, 8] : [],
            Ptz = CameraFeatures.CanMove(id) ? PtzFeatures.ContinuousMove | PtzFeatures.Presets | PtzFeatures.Home | PtzFeatures.ClickToCentre | PtzFeatures.AreaZoom : PtzFeatures.None,
            ExportFormats = recorded ? [ExportType] : [],
            Bookmarks = recorded,
            Snapshot = CameraFeatures.GivesPicture(id),
        });
    }

    public ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct)
    {
        var id = camera.Key.NativeId;
        return ValueTask.FromResult<Result<StreamSource>>(isOnline(id)
            ? _server.Add($"/live/{id}/{(profile == StreamProfile.Sub ? "sub" : "main")}", _ => new(id, MotionOf(id).At(time.GetUtcNow()), time.GetUtcNow()))
            : VideoProviderErrors.OfflineError());
    }

    public ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct)
    {
        var id = camera.Key.NativeId;
        if (!CameraFeatures.IsRecorded(id))
        {
            return ValueTask.FromResult<Result<StreamSource>>(VideoProviderErrors.UnsupportedError("playback"));
        }

        var now = time.GetUtcNow();
        if (!HasRecording(start, now))
        {
            return ValueTask.FromResult<Result<StreamSource>>(VideoProviderErrors.NoRecordingError());
        }

        var path = string.Create(CultureInfo.InvariantCulture, $"/play/{id}/{Interlocked.Increment(ref _numbers)}");
        lock (_lock)
        {
            while (_playbacks.TryPeek(out var oldest) && (oldest.Until <= now || _playbacks.Count >= MaxKept))
            {
                _server.Remove(_playbacks.Dequeue().Path);
            }

            _playbacks.Enqueue((path, now + _playbackLife));
        }

        return ValueTask.FromResult<Result<StreamSource>>(_server.Add(path, n => new(id, CameraView.Home, start + TimeSpan.FromSeconds(n * speed / CameraStreamServer.PicturesPerSecond))));
    }

    public ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var id = camera.Key.NativeId;
        if (!CameraFeatures.IsRecorded(id))
        {
            return ValueTask.FromResult<Result<RecordingTimeline>>(VideoProviderErrors.UnsupportedError("playback"));
        }

        var now = time.GetUtcNow();
        var first = from > now - _recorded ? from : now - _recorded;
        var last = until < now ? until : now;
        List<VideoRange> recordings = [], motion = [];
        var begin = first;
        for (var hour = HourOf(first); hour < last; hour = hour.AddHours(1))
        {
            var (gap, end) = (hour.AddMinutes(55), hour.AddHours(1));
            if (end <= now - _whole)
            {
                AddPart(recordings, begin, gap);
                begin = end;
            }

            for (var minute = 0; minute < 55; minute += 10)
            {
                AddPart(motion, hour.AddMinutes(minute), hour.AddMinutes(minute + 1));
            }
        }

        AddPart(recordings, begin, last);
        lock (_lock)
        {
            return ValueTask.FromResult<Result<RecordingTimeline>>(new RecordingTimeline(recordings, motion,
                [.. (_bookmarks.GetValueOrDefault(id) ?? []).Where(b => b.At >= from && b.At < until).OrderBy(b => b.At)]));
        }

        void AddPart(List<VideoRange> list, DateTimeOffset start, DateTimeOffset end)
        {
            var (a, b) = (start > first ? start : first, end < last ? end : last);
            if (a < b)
            {
                list.Add(new(a, b));
            }
        }
    }

    public ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct) => ValueTask.FromResult(Ptz(camera.Key.NativeId, operation));

    public ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct) =>
        ValueTask.FromResult(CameraFeatures.CanMove(camera.Key.NativeId) ? Result.Success<IReadOnlyList<PtzPreset>>([.. _presets.Select(p => p.Preset)]) : VideoProviderErrors.UnsupportedError("ptz"));

    public ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct)
    {
        var (id, now) = (camera.Key.NativeId, time.GetUtcNow());
        if (!CameraFeatures.GivesPicture(id))
        {
            return ValueTask.FromResult<Result<VideoSnapshot>>(VideoProviderErrors.UnsupportedError("snapshot"));
        }

        if (at is null ? !isOnline(id) : !CameraFeatures.IsRecorded(id) || !HasRecording(at.Value, now))
        {
            return ValueTask.FromResult<Result<VideoSnapshot>>(at is null ? VideoProviderErrors.OfflineError()
                : CameraFeatures.IsRecorded(id) ? VideoProviderErrors.NoRecordingError() : VideoProviderErrors.UnsupportedError("playback"));
        }

        var frame = new VideoFrame(20, 12);
        TestScene.Draw(frame, id, at is null ? MotionOf(id).At(now) : CameraView.Home, at ?? now);
        return ValueTask.FromResult<Result<VideoSnapshot>>(new VideoSnapshot(PngEncoder.Encode(frame), "image/png", at ?? now));
    }

    public ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct)
    {
        var ids = request.Cameras.Select(c => c.Key.NativeId).Distinct(StringComparer.Ordinal).ToList();
        if (request.Format != ExportType || request.Password is not null || !ids.All(CameraFeatures.IsRecorded))
        {
            return ValueTask.FromResult<Result<VideoExportHandle>>(VideoProviderErrors.UnsupportedError("export"));
        }

        var now = time.GetUtcNow();
        if (!HasRecording(request.From, now) || request.To <= request.From)
        {
            return ValueTask.FromResult<Result<VideoExportHandle>>(VideoProviderErrors.NoRecordingError());
        }

        var handle = new VideoExportHandle(Guid.CreateVersion7().ToString("N"));
        var until = request.To < now ? request.To : now;
        var file = (until - request.From) * ids.Count > _longestExport ? null : Task.Run(() => Pack(ids, request.From, until, _stopping.Token), CancellationToken.None);
        lock (_lock)
        {
            if (_exports.Count >= MaxExports)
            {
                _exports.Remove(_exports.MinBy(e => e.Value.Asked).Key);
            }

            _exports[handle.Id] = new(now, file);
        }

        return ValueTask.FromResult<Result<VideoExportHandle>>(handle);
    }

    public async ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct)
    {
        if (Find(handle) is not { } export)
        {
            return new VideoExportStatus(VideoExportState.Failed, Message: ConnectorMessage.Of("errors.exportGone"));
        }

        if (export.File is null)
        {
            return new VideoExportStatus(VideoExportState.Failed, Message: ConnectorMessage.Of("errors.exportTooLong", ("hours", _longestExport.TotalHours)));
        }

        var progress = (time.GetUtcNow() - export.Asked) / _exportTime;
        return progress >= 1 && export.File.IsCompletedSuccessfully
            ? new VideoExportStatus(VideoExportState.Ready, 1, (await export.File).Length, ExportType)
            : new VideoExportStatus(VideoExportState.Running, Math.Clamp(progress, 0, 0.99));
    }

    public async ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct)
    {
        if (Find(handle) is not { File: { IsCompletedSuccessfully: true } done })
        {
            return VideoProviderErrors.SourceFailedError();
        }

        var file = await done;
        var start = (int)Math.Clamp(offset, 0, file.Length);
        return (ReadOnlyMemory<byte>)file.AsMemory(start, Math.Clamp(count, 0, file.Length - start));
    }

    public ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct)
    {
        var id = camera.Key.NativeId;
        if (!CameraFeatures.IsRecorded(id))
        {
            return ValueTask.FromResult<Result>(VideoProviderErrors.UnsupportedError("bookmarks"));
        }

        if (!HasRecording(at, time.GetUtcNow()))
        {
            return ValueTask.FromResult<Result>(VideoProviderErrors.NoRecordingError());
        }

        lock (_lock)
        {
            if (!_bookmarks.TryGetValue(id, out var list))
            {
                _bookmarks[id] = list = [];
            }

            list.Add(new(at, duration, text));
            if (list.Count > MaxKept)
            {
                list.RemoveAt(0);
            }
        }

        return ValueTask.FromResult(Result.Success());
    }

    public async ValueTask DisposeAsync()
    {
        // Not disposed: an export that is being written still looks at it.
        await _stopping.CancelAsync();
        await _server.DisposeAsync();
    }

    /// <summary>Moves a camera; the commands <c>ptz.gotoPreset</c> and <c>ptz.home</c> come here too.</summary>
    /// <param name="id">The camera.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>Success, or why not.</returns>
    internal Result Ptz(string id, PtzOperation operation)
    {
        if (!CameraFeatures.CanMove(id))
        {
            return VideoProviderErrors.UnsupportedError("ptz");
        }

        if (!isOnline(id))
        {
            return VideoProviderErrors.OfflineError();
        }

        var (motion, now) = (MotionOf(id), time.GetUtcNow());
        switch (operation)
        {
            case PtzOperation.ContinuousMove m:
                motion.Move(m.Pan, m.Tilt, m.Zoom, m.Limit, now);
                break;
            case PtzOperation.Stop:
                motion.Stop(now);
                break;
            case PtzOperation.GotoPreset p when _presets.FirstOrDefault(x => x.Preset.Id == p.PresetId) is { Preset: not null } preset:
                motion.Go(_ => preset.View, now);
                break;
            case PtzOperation.GotoPreset p:
                return VideoProviderErrors.PresetNotFoundError(p.PresetId);
            case PtzOperation.Home:
                motion.Go(_ => CameraView.Home, now);
                break;
            case PtzOperation.ClickToCentre c:
                motion.Go(v => Towards(v, c.X, c.Y, c.ZoomFactor ?? 1), now);
                break;
            case PtzOperation.AreaZoom a:
                motion.Go(v => Towards(v, a.X + (a.Width / 2), a.Y + (a.Height / 2), 1 / Math.Max(0.01, Math.Max(a.Width, a.Height))), now);
                break;
            default:
                return VideoProviderErrors.UnsupportedError("ptz");
        }

        return Result.Success();
    }

    /// <summary>Where a camera looks now.</summary>
    /// <param name="id">The camera.</param>
    /// <returns>The view.</returns>
    internal CameraView ViewOf(string id) => MotionOf(id).At(time.GetUtcNow());

    private static CameraView Towards(CameraView view, double x, double y, double zoom) =>
        new(view.Pan + ((x - 0.5) * view.Angle), view.Tilt - ((y - 0.5) * view.Angle * 0.6), view.Zoom * zoom);

    private static bool HasRecording(DateTimeOffset at, DateTimeOffset now) => at < now && at > now - _recorded && (at.UtcDateTime.Minute < 55 || HourOf(at).AddHours(1) > now - _whole);

    private static DateTimeOffset HourOf(DateTimeOffset at) => new(at.UtcDateTime.Date.AddHours(at.UtcDateTime.Hour), TimeSpan.Zero);

    /// <summary>One small picture a second, as a raw H.264 file per camera.</summary>
    private static byte[] Pack(List<string> ids, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        using var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var id in ids)
            {
                using var entry = archive.CreateEntry(id + ".h264", CompressionLevel.Fastest).Open();
                var frame = new VideoFrame(10, 6);
                var encoder = new RawH264Encoder(frame.BlocksWide, frame.BlocksHigh);
                var number = 0;
                for (var at = from; at < until; at = at.AddSeconds(1))
                {
                    ct.ThrowIfCancellationRequested();
                    TestScene.Draw(frame, id, CameraView.Home, at);
                    entry.Write(encoder.Encode(frame, number++ % 60 == 0));
                }
            }
        }

        return file.ToArray();
    }

    private CameraMotion MotionOf(string id) => _motions.GetOrAdd(id, _ => new CameraMotion());

    private Export? Find(VideoExportHandle handle)
    {
        lock (_lock)
        {
            return _exports.GetValueOrDefault(handle.Id);
        }
    }
}
