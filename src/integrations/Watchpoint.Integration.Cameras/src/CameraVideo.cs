using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Cameras;

/// <summary>What a person asks of one camera: its streams, a picture, a move (spec C-RTSP §5.4).</summary>
internal sealed class CameraVideo(CameraSession session, TimeProvider time) : IDisposable
{
    private readonly Lock _lock = new();
    private ITimer? _stopTimer;
    private PtzService? _toStop;
    private bool _mayStop;
    private Task _stopping = Task.CompletedTask;

    /// <summary>What is known, without asking the camera.</summary>
    public VideoCapabilities Capabilities()
    {
        var streams = session.Streams;
        return new VideoCapabilities
        {
            // Before the camera has answered for the first time it is offered: asking for the stream asks the camera.
            Live = streams is null || streams.Main is not null,
            SubStream = streams is null ? session.Camera.SubUrl is not null : streams.Sub is not null,
            Ptz = streams?.Ptz?.Abilities.Features ?? PtzFeatures.None,
            Snapshot = streams?.Snapshot is not null,
            Audio = HasAudio(streams?.MainProfile),
        };
    }

    /// <summary>Where a stream is.</summary>
    public async ValueTask<Result<StreamSource>> LiveAsync(StreamProfile profile, CancellationToken ct)
    {
        if (!await session.LookAsync(ct).ConfigureAwait(false))
        {
            return VideoProviderErrors.OfflineError();
        }

        if (session.StreamRefusal is null && !(Address(session.Streams, profile) is { } known && session.MayHandOver(known)))
        {
            await session.RoundAsync(CommandPriority.Normal, lookAtStream: true, report: true, ct).ConfigureAwait(false);
        }

        // A refused password would be sent by the gateway again and again, and one that the camera wants in clear would go out.
        var streams = session.Streams;
        if (session.StreamRefusal is { } refusal)
        {
            return ErrorOf(refusal);
        }

        if (streams is null || Address(streams, profile) is not { } address || !session.MayHandOver(address))
        {
            return session.Refusal is { } refused ? ErrorOf(refused) : VideoProviderErrors.SourceFailedError();
        }

        var sub = profile == StreamProfile.Sub && streams.Sub is not null;
        var chosen = sub ? streams.SubProfile : streams.MainProfile;
        return new StreamSource(address, session.Credentials is { } user ? new StreamCredentials(user.User, user.Password) : null, null,
            sub ? chosen?.Codec : session.Facts.Codec ?? chosen?.Codec, HasAudio(chosen));
    }

    private static Uri? Address(CameraStreams? streams, StreamProfile profile) => profile == StreamProfile.Sub && streams?.Sub is { } sub ? sub : streams?.Main;

    /// <summary>A picture of now.</summary>
    public async ValueTask<Result<VideoSnapshot>> PictureAsync(CancellationToken ct)
    {
        if (session.Streams?.Snapshot is not { } address)
        {
            return VideoProviderErrors.UnsupportedError("snapshot");
        }

        try
        {
            var (image, _) = await session.AskAsync("onvif.picture", CommandPriority.Normal, token => session.Client!.GetAsync(address, VideoSnapshot.MaxBytes, token), ct).ConfigureAwait(false);

            // What the camera calls it does not count, only what it is.
            var type = image.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
                : image.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png" : null;
            return type is null ? VideoProviderErrors.SourceFailedError() : new VideoSnapshot(image, type, time.GetUtcNow());
        }
        catch (CameraException ex)
        {
            return ex is { Failure: CameraFailure.BadAnswer, Code: "size" } ? VideoProviderErrors.PictureTooLargeError() : ErrorOf(ex);
        }
    }

    /// <summary>The preset positions, as the camera has them now.</summary>
    public async ValueTask<Result<IReadOnlyList<PtzPreset>>> PresetsAsync(CancellationToken ct)
    {
        if (session.Streams?.Ptz is not { Abilities.Presets: true } ptz)
        {
            return Result.Success<IReadOnlyList<PtzPreset>>([]);
        }

        try
        {
            return Result.Success(await session.AskAsync("onvif.presets", CommandPriority.Normal, ptz.GetPresetsAsync, ct).ConfigureAwait(false));
        }
        catch (CameraException ex)
        {
            return ErrorOf(ex);
        }
    }

    /// <summary>Moves the camera.</summary>
    /// <remarks>The node sends one operation after the other (spec VID §7), and they go before everything the supervision asks.</remarks>
    public async ValueTask<Result> MoveAsync(PtzOperation operation, CancellationToken ct)
    {
        if (session.Streams?.Ptz is not { } ptz)
        {
            return VideoProviderErrors.UnsupportedError("ptz");
        }

        var can = ptz.Abilities;
        Func<CancellationToken, ValueTask>? ask = operation switch
        {
            PtzOperation.ContinuousMove m when can.PanTilt || can.Zoom => token => ptz.MoveAsync(m.Pan, m.Tilt, m.Zoom, m.Limit, token),
            PtzOperation.Stop => token => ptz.StopAsync(EndOfMove(), token),
            PtzOperation.GotoPreset p when can.Presets => token => ptz.GoToPresetAsync(p.PresetId, token),
            PtzOperation.Home when can.Home => ptz.GoHomeAsync,
            PtzOperation.ClickToCentre c when can.PanTiltInPicture => token => ptz.LookAtAsync(c.X, c.Y, c.ZoomFactor, token),
            PtzOperation.AreaZoom a when can.PanTiltInPicture && can.ZoomInPicture =>
                token => ptz.LookAtAsync(a.X + (a.Width / 2), a.Y + (a.Height / 2), 1 / Math.Max(Math.Max(a.Width, a.Height), 0.01), token),
            _ => null,
        };
        if (ask is null)
        {
            return VideoProviderErrors.UnsupportedError("ptz");
        }

        var (taken, sent) = (false, true);
        try
        {
            await session.AskAsync("onvif.ptz", CommandPriority.High, async token =>
            {
                await ask(token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            taken = true;
            return Result.Success();
        }
        catch (CameraException ex)
        {
            sent = ex.Failure is not (CameraFailure.Refused or CameraFailure.ClearPasswordOnly);
            return operation is PtzOperation.GotoPreset preset && ex.Code == "NoToken" ? VideoProviderErrors.PresetNotFoundError(preset.PresetId) : ErrorOf(ex);
        }
        finally
        {
            // Also when no answer came: the camera may move all the same. An operation that it did not carry out does not end the move before it.
            if (operation is PtzOperation.ContinuousMove ? sent : taken)
            {
                StopIn(operation is PtzOperation.ContinuousMove m && !ptz.KnowsLimit ? m.Limit : null, ptz, operation is PtzOperation.ContinuousMove && taken);
            }
        }
    }

    /// <summary>Ends a move that only this class would end, before the connection stops.</summary>
    public async Task EndAsync(CancellationToken ct)
    {
        await StopNowAsync(ct).ConfigureAwait(false);
        await _stopping.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The end of a move that the camera had accepted goes out although it refuses the password by now, once.</summary>
    private SignIn EndOfMove()
    {
        lock (_lock)
        {
            (var may, _mayStop) = (_mayStop, false);
            return may ? SignIn.Stop : SignIn.Person;
        }
    }

    private void StopIn(TimeSpan? limit, PtzService ptz, bool moves)
    {
        lock (_lock)
        {
            _mayStop = moves;
            _toStop = limit is null ? null : ptz;
            if (limit is not null)
            {
                _stopTimer ??= time.CreateTimer(_ => _stopping = StopNowAsync(CancellationToken.None), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            _stopTimer?.Change(limit ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task StopNowAsync(CancellationToken ct)
    {
        PtzService? ptz;
        lock (_lock)
        {
            (ptz, _toStop) = (_toStop, null);
        }

        if (ptz is null)
        {
            return;
        }

        try
        {
            await session.AskAsync("onvif.ptz", CommandPriority.Critical, async token =>
            {
                await ptz.StopAsync(EndOfMove(), token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CameraException or OperationCanceledException or ObjectDisposedException)
        {
            // The node says stop as well, and logs when the camera does not take it.
        }
    }

    private bool HasAudio(MediaProfile? profile) => profile?.Audio ?? session.HasAudio;

    private Error ErrorOf(CameraException ex) => ex.Failure == CameraFailure.Refused
        ? VideoProviderErrors.SignInRefusedError(((ex.NextTry ?? session.NextTry) - time.GetUtcNow()) ?? TimeSpan.Zero)
        : ex.Answered ? VideoProviderErrors.SourceFailedError() : VideoProviderErrors.OfflineError();

    public void Dispose() => _stopTimer?.Dispose();
}
