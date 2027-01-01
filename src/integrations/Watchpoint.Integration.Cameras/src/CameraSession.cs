using System.Globalization;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Integration.Cameras.Rtsp;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Cameras;

/// <summary>What a camera said of itself and the inventory tells; kept over a restart (spec C-RTSP §5.1).</summary>
internal sealed record CameraFacts(string? Manufacturer = null, string? Model = null, string? Firmware = null, string? Serial = null, string? Codec = null, bool Ptz = false,
    bool Tamper = false);

/// <summary>The streams and the services of a camera, as long as its session is good.</summary>
internal sealed record CameraStreams(CameraServices? Services, MediaProfile? MainProfile, MediaProfile? SubProfile, Uri? Main, Uri? Sub, Uri? Snapshot, PtzService? Ptz);

/// <summary>What is reported of a camera.</summary>
/// <param name="Connectivity">Whether it is there.</param>
/// <param name="Fault">What kind of problem it has.</param>
/// <param name="ClockDrift">Whether its clock is wrong.</param>
/// <param name="Reason">One of <see cref="CameraProblems"/>.</param>
/// <param name="NextTry">When a password that was refused is tried again.</param>
/// <param name="Streaming">Whether the main stream is there.</param>
internal sealed record CameraState(Connectivity Connectivity, string? Fault, bool ClockDrift, string? Reason, DateTimeOffset? NextTry, string Streaming)
{
    /// <summary>Gets the reason as it is reported, with the time.</summary>
    public string? Text => Reason is not null && NextTry is { } next ? string.Create(CultureInfo.InvariantCulture, $"{Reason} (next try {next.UtcDateTime:HH:mm} UTC)") : Reason;
}

/// <summary>What the sessions of a connection have in common.</summary>
internal sealed class CameraSessions(IConnectorContext context, CameraSettings settings, ILogger logger, Action inventoryChanged) : IDisposable
{
    /// <summary>
    /// Requests to cameras that did not answer last time use at most half of the gate: each holds its place for the whole time limit, and the
    /// others must not wait for them.
    /// </summary>
    private readonly SemaphoreSlim _doubtful = new(Math.Max(1, context.Gate.MaxConcurrency / 2));

    public IConnectorContext Context => context;

    public CameraSettings Settings => settings;

    public ILogger Logger => logger;

    public Action InventoryChanged => inventoryChanged;

    /// <summary>Sends a request to a camera when it is its turn.</summary>
    public async ValueTask<T> AskAsync<T>(string operation, bool doubtful, CommandPriority priority, Func<CancellationToken, ValueTask<T>> request, CancellationToken ct)
    {
        if (doubtful)
        {
            await _doubtful.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            return await context.Gate.RunAsync(priority, async token =>
            {
                var start = context.Time.GetTimestamp();
                var success = false;
                try
                {
                    var answer = await request(token).ConfigureAwait(false);
                    success = true;
                    return answer;
                }
                finally
                {
                    context.Metrics.CountRequest(operation, success, context.Time.GetElapsedTime(start));
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (doubtful)
            {
                _doubtful.Release();
            }
        }
    }

    public void Dispose() => _doubtful.Dispose();
}

/// <summary>
/// The supervision of one camera (spec C-RTSP §5.2, §5.3): rounds, one after the other, that ask whether it is there, learn what it has,
/// and look at its stream. Nothing here is shared with another camera but the gate.
/// </summary>
internal sealed class CameraSession : IDisposable
{
    /// <summary>After how many rounds without an answer a camera is offline.</summary>
    public const int OfflineAfter = 3;

    /// <summary>The longest time between two rounds while a camera does not answer.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);

    /// <summary>How soon a camera that did not answer is asked again, until it is offline.</summary>
    public static readonly TimeSpan SoonAgain = TimeSpan.FromSeconds(10);

    /// <summary>How often the main stream is looked at.</summary>
    public static readonly TimeSpan StreamInterval = TimeSpan.FromMinutes(10);

    /// <summary>How long what the camera said of its streams is good.</summary>
    public static readonly TimeSpan StreamsValid = TimeSpan.FromHours(24);

    /// <summary>A clock that is wrong by more is a fault; it ends below <see cref="DriftEnds"/>.</summary>
    public static readonly TimeSpan DriftBegins = TimeSpan.FromSeconds(10);

    /// <summary>See <see cref="DriftBegins"/>.</summary>
    public static readonly TimeSpan DriftEnds = TimeSpan.FromSeconds(8);

    private readonly CameraSessions _shared;
    private readonly SemaphoreSlim _round = new(1);
    private readonly Lock _lock = new();
    private readonly Lock _reporting = new();
    private readonly AccessGuard _soapGuard;
    private readonly AccessGuard _rtspGuard;
    private readonly OnvifClient? _client;
    private readonly DeviceService? _device;
    private readonly CameraAddress? _address;
    private readonly RtspProbe _rtsp;

    private CameraFacts _facts;
    private CameraStreams? _streams;
    private DateTimeOffset _learntAt;
    private DateTimeOffset _learnAgain;
    private DateTimeOffset _nextStreamCheck;
    private int _missed;
    private bool _drift;
    private string? _contactProblem;
    private string? _learnProblem;
    private string? _streamProblem;
    private bool _eventsFail;
    private bool _streamSeen;

    /// <summary>The servers that have described a stream to us.</summary>
    private readonly HashSet<(string Scheme, string Authority)> _seen = [];

    private CameraState? _state;

    /// <summary>Creates the session of a camera.</summary>
    /// <param name="shared">What all sessions share.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="credentials">Its user, if it has one.</param>
    /// <param name="http">The client for its kind of address; <see langword="null"/> for a camera with RTSP only.</param>
    /// <param name="facts">What was known of it before.</param>
    public CameraSession(CameraSessions shared, CameraDefinition camera, CameraCredentials? credentials, HttpClient? http, CameraFacts facts)
    {
        var (time, timeout) = (shared.Context.Time, shared.Settings.RequestTimeout);
        (_shared, Camera, Credentials, _facts) = (shared, camera, credentials, facts);
        (_soapGuard, _rtspGuard) = (new AccessGuard(time), new AccessGuard(time));
        _rtsp = new RtspProbe(credentials, camera.AllowBasic, StreamTrust.Of(camera.PinSha256, shared.Settings.Authorities), _rtspGuard, timeout, time);
        if (camera.DeviceService is { } service)
        {
            _address = new CameraAddress(service);
            _client = new OnvifClient(http!, credentials, new Authenticator(credentials, camera.AllowBasic), _soapGuard, timeout, time);
            _device = new DeviceService(_client, _address, SignIn.Supervision);
        }

        Video = new CameraVideo(this, time);
        Events = camera.Events ? new CameraEvents(this, shared) : null;
    }

    public CameraDefinition Camera { get; }

    /// <summary>Gets what a person can ask of the camera.</summary>
    public CameraVideo Video { get; }

    /// <summary>Gets what the camera tells by itself; <see langword="null"/> when that is not wanted.</summary>
    public CameraEvents? Events { get; }

    /// <summary>Gets what its addresses are; <see langword="null"/> for a camera that has RTSP only.</summary>
    public CameraAddress? Address => _address;

    /// <summary>Gets the client of its services; <see langword="null"/> for a camera that has RTSP only.</summary>
    public OnvifClient? Client => _client;

    /// <summary>Gets a value indicating whether the main stream had sound when it was last looked at.</summary>
    public bool HasAudio { get; private set; }

    /// <summary>Gets why the password is not sent to the ONVIF services now (spec C-RTSP §5.6); <see langword="null"/> while it is.</summary>
    public CameraException? Refusal => _soapGuard.Refusal;

    /// <summary>Gets the same for the streams.</summary>
    public CameraException? StreamRefusal => _rtspGuard.Refusal;

    /// <summary>
    /// Whether the gateway may get this stream. What its server wants to see of the password, and whether it is the right one, is not known before that very server has described a stream.
    /// </summary>
    public bool MayHandOver(Uri stream)
    {
        lock (_lock)
        {
            return _seen.Contains(ServerOf(stream));
        }
    }

    /// <summary>Gets when the password is tried again, when the camera refuses it.</summary>
    public DateTimeOffset? NextTry => (Refusal ?? StreamRefusal)?.NextTry;

    public CameraCredentials? Credentials { get; }

    public DeviceKey Key => new(CamerasConnector.ServerNativeId, Camera.Id);

    public CameraFacts Facts
    {
        get
        {
            lock (_lock)
            {
                return _facts;
            }
        }
    }

    public CameraStreams? Streams
    {
        get
        {
            lock (_lock)
            {
                return _streams;
            }
        }
    }

    /// <summary>What was found last, or <see langword="null"/> while nothing is known.</summary>
    public CameraState? State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>What was wrong in the last round, if something was.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                return _contactProblem ?? _learnProblem ?? _streamProblem ?? (_eventsFail ? CameraProblems.EventsFailed : null);
            }
        }
    }

    private bool Disabled => _shared.Context.Devices.Disabled.Contains(Key);

    private DateTimeOffset Now => _shared.Context.Time.GetUtcNow();

    /// <summary>Supervises the camera until the connection stops.</summary>
    /// <param name="offset">When to begin, so that not all cameras are asked in the same moment.</param>
    /// <param name="second">How long after the first round the second one comes, when the camera answers.</param>
    /// <param name="alive">Is told after each round for how long it stands.</param>
    /// <param name="ct">Ends it.</param>
    public async Task RunAsync(TimeSpan offset, TimeSpan second, Action<TimeSpan> alive, CancellationToken ct)
    {
        try
        {
            await Task.Delay(offset, _shared.Context.Time, ct).ConfigureAwait(false);
            for (var first = true; ; first = false)
            {
                try
                {
                    await RoundAsync(CommandPriority.Background, lookAtStream: false, report: true, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Ours, not the camera's. The supervision of this camera goes on.
                    CamerasLog.RoundFailed(_shared.Logger, ex, Camera.Id);
                }

                var next = NextIn();
                next = first && second < next ? second : next;
                alive(next);
                await Task.Delay(next, _shared.Context.Time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>When the next round is due: sooner after a first failure, later and later while the camera is offline.</summary>
    internal TimeSpan NextIn()
    {
        var interval = _shared.Settings.HealthInterval;
        lock (_lock)
        {
            return _missed switch
            {
                0 => interval,
                < OfflineAfter => interval < SoonAgain ? interval : SoonAgain,
                _ => interval >= LongestWait ? interval : TimeSpan.FromTicks(Math.Min(interval.Ticks << Math.Min(_missed - OfflineAfter, 10), LongestWait.Ticks)),
            };
        }
    }

    /// <summary>Asks the camera now.</summary>
    /// <param name="priority">Who waits for it.</param>
    /// <param name="lookAtStream">Whether the stream is looked at although it is not due.</param>
    /// <param name="report">Whether the connection is told; not in a connection test.</param>
    /// <param name="ct">Cancellation.</param>
    public async ValueTask RoundAsync(CommandPriority priority, bool lookAtStream, bool report, CancellationToken ct)
    {
        await _round.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Disabled)
            {
                Forget();
                return;
            }

            if (await ReachAsync(priority, ct).ConfigureAwait(false))
            {
                if (_device is not null)
                {
                    await LearnAsync(priority, ct).ConfigureAwait(false);
                }
                else
                {
                    lock (_lock)
                    {
                        _streams ??= new CameraStreams(null, null, null, Camera.MainUrl, Camera.SubUrl, null, null);
                    }
                }

                await LookAtStreamAsync(lookAtStream, priority, ct).ConfigureAwait(false);
            }

            Conclude(report);
            if (report)
            {
                // Each time: the first one may come before the device is known to have it.
                ReportTamper();
            }
        }
        finally
        {
            _round.Release();
        }
    }

    /// <summary>Says again what is known.</summary>
    public void Report()
    {
        // One report at a time, each of what is known when it is made: an older state never follows a newer one.
        lock (_reporting)
        {
            if (State is { } state)
            {
                List<string> faults = [.. state.Fault is { } fault ? [fault] : Array.Empty<string>(), .. state.ClockDrift ? ["clockDrift"] : Array.Empty<string>()];
                _shared.Context.Sink.ReportDeviceHealth(Key, state.Connectivity, faults.Count == 0 ? null : faults, state.Text);
                _shared.Context.Sink.ReportProperty(Key, "video.streaming", WpValue.Enum(state.Streaming));
            }
        }

        ReportTamper();
    }

    /// <summary>Says whether somebody tampers with the camera, when it has said so itself.</summary>
    public void ReportTamper()
    {
        lock (_reporting)
        {
            if (Events?.Tampered is { } tampered)
            {
                _shared.Context.Sink.ReportProperty(Key, "tamper.tampered", WpValue.Bool(tampered));
            }
        }
    }

    /// <summary>The camera says when somebody tampers with it.</summary>
    public void HasTamper() => Know(f => f with { Tamper = true });

    /// <summary>Whether the events of the camera come.</summary>
    public void EventsWork(bool works)
    {
        lock (_lock)
        {
            if (_eventsFail == !works)
            {
                return;
            }

            _eventsFail = !works;
        }

        Conclude(report: true);
    }

    private bool InDoubt
    {
        get
        {
            lock (_lock)
            {
                return _state is null || _missed > 0;
            }
        }
    }

    /// <summary>Looks at the camera now when it is not known or did not answer last time, since somebody waits for it.</summary>
    /// <returns>Whether it answers.</returns>
    public async ValueTask<bool> LookAsync(CancellationToken ct)
    {
        if (InDoubt)
        {
            await RoundAsync(CommandPriority.Normal, lookAtStream: false, report: true, ct).ConfigureAwait(false);
        }

        lock (_lock)
        {
            return _missed == 0;
        }
    }

    /// <summary>Whether the camera answers at all. That needs no user, so a refused password does not stand in its way.</summary>
    private async ValueTask<bool> ReachAsync(CommandPriority priority, CancellationToken ct)
    {
        try
        {
            if (_device is null)
            {
                await AskAsync("rtsp.options", priority, async token =>
                {
                    await _rtsp.OptionsAsync(Camera.MainUrl!, token).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
            }
            else
            {
                var (start, sent) = (_shared.Context.Time.GetTimestamp(), DateTimeOffset.MinValue);
                var clock = await AskAsync("onvif.time", priority, token =>
                {
                    (start, sent) = (_shared.Context.Time.GetTimestamp(), Now);
                    return _device.GetTimeAsync(token);
                }, ct).ConfigureAwait(false);
                if (clock is { } time)
                {
                    Drift(time - (sent + (_shared.Context.Time.GetElapsedTime(start) / 2)));
                }
            }
        }
        catch (CameraException ex) when (!ex.Answered)
        {
            int missed;
            lock (_lock)
            {
                missed = ++_missed;
                _contactProblem = CameraProblems.Of(ex.Failure, CameraProblems.Unreachable);
            }

            if (missed == OfflineAfter)
            {
                CamerasLog.Unreachable(_shared.Logger, Camera.Id, ex.Message);
            }

            return false;
        }
        catch (CameraException)
        {
            // Whatever it says, it is there.
        }

        bool back;
        lock (_lock)
        {
            back = _missed >= OfflineAfter;
            _missed = 0;
            _contactProblem = null;
            if (back)
            {
                // It may have been started anew, with other addresses, or be another one.
                (_learnAgain, _nextStreamCheck) = (default, default);
                _seen.Clear();
            }
        }

        if (back)
        {
            CamerasLog.Reachable(_shared.Logger, Camera.Id);
        }

        return true;
    }

    private void Drift(TimeSpan drift)
    {
        _client!.ClockOffset = drift;
        bool begins;
        lock (_lock)
        {
            var wrong = drift.Duration() > (_drift ? DriftEnds : DriftBegins);
            begins = wrong && !_drift;
            _drift = wrong;
        }

        if (begins)
        {
            CamerasLog.ClockDrift(_shared.Logger, Camera.Id, drift);
        }
    }

    /// <summary>Learns what the camera has, when that is not known, old, or did not work.</summary>
    private async ValueTask LearnAsync(CommandPriority priority, CancellationToken ct)
    {
        string? before;
        bool first;
        var refusal = _soapGuard.Refusal;
        lock (_lock)
        {
            (before, first) = (_learnProblem, _streams is null);
            if (refusal is null && Now < _learnAgain)
            {
                return;
            }

            if (refusal is not null)
            {
                // It may be a move or the events that was refused. Learning is how the supervision finds out whether the password is good again.
                _learnProblem = CameraProblems.Of(refusal.Failure, CameraProblems.OnvifFailed);
            }
        }

        if (refusal is not null && !_soapGuard.Due)
        {
            if (before is null)
            {
                CamerasLog.SessionFailed(_shared.Logger, Camera.Id, refusal.Message);
            }

            return;
        }

        try
        {
            var services = await AskAsync("onvif.services", priority, _device!.GetServicesAsync, ct).ConfigureAwait(false);
            var information = await InformationAsync(priority, ct).ConfigureAwait(false);
            var media = new MediaService(_client!, _address!, services, SignIn.Supervision);
            var profiles = await AskAsync("onvif.profiles", priority, media.GetProfilesAsync, ct).ConfigureAwait(false);
            var (main, sub, missing) = ProfileSelection.Choose(profiles, Camera.ProfileMain, Camera.ProfileSub);

            async ValueTask<Uri?> StreamAsync(Uri? configured, MediaProfile? profile) => configured is not null || profile is null
                ? configured : await AskAsync("onvif.stream", priority, token => media.GetStreamAsync(profile.Token, token), ct).ConfigureAwait(false);

            var mainUrl = await StreamAsync(Camera.MainUrl, main).ConfigureAwait(false);
            var subUrl = await StreamAsync(Camera.SubUrl, sub).ConfigureAwait(false);
            var snapshot = main is null ? null : await AskAsync("onvif.snapshot", priority, token => media.GetSnapshotAsync(main.Token, token), ct).ConfigureAwait(false);
            var moving = !Camera.Ptz ? null : main?.PtzConfiguration is not null ? main : profiles.FirstOrDefault(p => p.PtzConfiguration is not null);
            var ptz = services.Ptz is { } service && moving is not null ? new PtzService(_client!, service, moving.Token) : null;
            if (ptz is not null && (await AskAsync("onvif.ptzNodes", priority, token => ptz.LearnAsync(moving!.PtzNode, token), ct).ConfigureAwait(false)).Features == 0)
            {
                ptz = null;
            }

            lock (_lock)
            {
                _streams = new CameraStreams(services, main, sub, mainUrl, subUrl, snapshot, ptz);
                _seen.RemoveWhere(server => (mainUrl is null || server != ServerOf(mainUrl)) && (subUrl is null || server != ServerOf(subUrl)));
                _learnProblem = mainUrl is null ? CameraProblems.NoStream : missing ? CameraProblems.ProfileMissing : null;
                (_learntAt, _learnAgain) = (Now, Now + (_learnProblem is null ? StreamsValid : StreamInterval));
            }

            Know(f => new CameraFacts(information?.Manufacturer ?? f.Manufacturer, information?.Model ?? f.Model, information?.Firmware ?? f.Firmware,
                information?.Serial ?? f.Serial, main?.Codec ?? f.Codec, ptz is not null, f.Tamper));
            if (first || before is not null)
            {
                CamerasLog.SessionReady(_shared.Logger, Camera.Id, Facts.Manufacturer, Facts.Model, profiles.Count);
            }
        }
        catch (CameraException ex)
        {
            var problem = CameraProblems.Of(ex.Failure, CameraProblems.OnvifFailed);
            lock (_lock)
            {
                _learnProblem = problem;
            }

            if (before != problem)
            {
                CamerasLog.SessionFailed(_shared.Logger, Camera.Id, ex.Message);
            }
        }
    }

    /// <summary>The make: a camera that does not tell it is as good as another.</summary>
    private async ValueTask<DeviceInformation?> InformationAsync(CommandPriority priority, CancellationToken ct)
    {
        try
        {
            return KnownCameras.Clean(await AskAsync("onvif.information", priority, _device!.GetInformationAsync, ct).ConfigureAwait(false));
        }
        catch (CameraException ex) when (ex.Failure is CameraFailure.NotSupported or CameraFailure.Fault or CameraFailure.BadAnswer)
        {
            return null;
        }
    }

    /// <summary>Whether the main stream is there, when that is due or was not so the last time.</summary>
    private async ValueTask LookAtStreamAsync(bool now, CommandPriority priority, CancellationToken ct)
    {
        string? before;
        Uri? main, sub;
        lock (_lock)
        {
            (before, main, sub) = (_streamProblem, _streams?.Main, _streams?.Sub);
            if (main is null)
            {
                return;
            }

            if (_rtspGuard.Refusal is { } refusal)
            {
                _streamProblem = CameraProblems.Of(refusal.Failure, CameraProblems.StreamFailed);
                if (!_rtspGuard.Due)
                {
                    return;
                }
            }
            else if (!(now || before is not null || Now >= _nextStreamCheck))
            {
                return;
            }
        }

        var (stream, failure) = await SeeAsync(main, priority, ct).ConfigureAwait(false);
        if (sub is not null && ServerOf(sub) != ServerOf(main))
        {
            // It gets the same password. Whether it works is not the state of the camera, that is the main stream; but what is wrong with the password or the certificate is.
            var (_, other) = await SeeAsync(sub, priority, ct).ConfigureAwait(false);
            failure ??= other is not null && IsVerdict(other) ? other : null;
        }

        if (stream is not null)
        {
            HasAudio = stream.Audio;
            if (stream.Codec is { } codec)
            {
                Know(f => f with { Codec = codec });
            }
        }

        var problem = failure is null ? null : CameraProblems.Of(failure.Failure, CameraProblems.StreamFailed);
        if (failure is not null && before != problem)
        {
            CamerasLog.StreamFailed(_shared.Logger, Camera.Id, failure.Message);
        }

        lock (_lock)
        {
            (_streamProblem, _streamSeen, _nextStreamCheck) = (problem, true, Now + StreamInterval);
            if (problem == CameraProblems.StreamFailed)
            {
                // The camera may have another address for it by now.
                var again = _learntAt + StreamInterval;
                _learnAgain = again < _learnAgain ? again : _learnAgain;
            }
        }
    }

    /// <summary>Asks the server of a stream to describe it, and keeps whether it is one that the gateway may be sent to.</summary>
    private async ValueTask<(StreamDescription? Stream, CameraException? Failure)> SeeAsync(Uri stream, CommandPriority priority, CancellationToken ct)
    {
        try
        {
            var description = await AskAsync("rtsp.describe", priority, token => _rtsp.DescribeAsync(stream, SignIn.Supervision, token), ct).ConfigureAwait(false);
            lock (_lock)
            {
                _seen.Add(ServerOf(stream));
            }

            return (description, null);
        }
        catch (CameraException ex)
        {
            if (IsVerdict(ex))
            {
                lock (_lock)
                {
                    _seen.Remove(ServerOf(stream));
                }
            }

            // One that was good and is silent now stays so: it may be back before the next look.
            return (null, ex);
        }
    }

    /// <summary>Whether the server must not get the password, whatever it said before.</summary>
    private static bool IsVerdict(CameraException failure) => failure.Failure is CameraFailure.Refused or CameraFailure.ClearPasswordOnly or CameraFailure.Tls;

    private static (string Scheme, string Authority) ServerOf(Uri stream) => (stream.Scheme, stream.Authority);

    private void Conclude(bool report)
    {
        lock (_lock)
        {
            if (_missed > 0 && _missed < OfflineAfter)
            {
                return;
            }

            var offline = _missed > 0;
            var problem = offline ? _contactProblem : _learnProblem ?? _streamProblem ?? (_eventsFail ? CameraProblems.EventsFailed : null);
            var fault = offline || problem is null ? null : CameraProblems.IsConfiguration(problem) ? "configError" : "commFail";
            var streaming = offline || _streamProblem is not null || (problem is not null && _streams?.Main is null) ? "failed" : _streamSeen ? "available" : "unknown";
            var state = new CameraState(offline ? Connectivity.Offline : fault is null ? Connectivity.Online : Connectivity.Degraded, fault, !offline && _drift, problem,
                offline || problem is not (CameraProblems.PasswordRefused or CameraProblems.PasswordInClear) ? null : NextTry, streaming);
            if (state == _state)
            {
                return;
            }

            _state = state;
        }

        if (report)
        {
            Report();
        }
    }

    /// <summary>A camera that is switched off is not asked; when it is on again, everything is learnt and reported anew.</summary>
    private void Forget()
    {
        lock (_lock)
        {
            (_state, _streams, _missed, _drift, _streamSeen) = (null, null, 0, false, false);
            (_contactProblem, _learnProblem, _streamProblem, _eventsFail) = (null, null, null, false);
            (_learnAgain, _nextStreamCheck) = (default, default);
            _seen.Clear();
        }
    }

    private void Know(Func<CameraFacts, CameraFacts> change)
    {
        lock (_lock)
        {
            var facts = change(_facts);
            if (facts == _facts)
            {
                return;
            }

            _facts = facts;
        }

        _shared.InventoryChanged();
    }

    /// <summary>Looks at a stream for a person.</summary>
    /// <exception cref="CameraException">It is not there, or the password was refused a short time ago.</exception>
    public ValueTask<StreamDescription> DescribeAsync(Uri stream, CancellationToken ct) =>
        AskAsync("rtsp.describe", CommandPriority.Normal, token => _rtsp.DescribeAsync(stream, SignIn.Person, token), ct);

    internal ValueTask<T> AskAsync<T>(string operation, CommandPriority priority, Func<CancellationToken, ValueTask<T>> request, CancellationToken ct)
    {
        bool doubtful;
        lock (_lock)
        {
            // What a person waits for is rare, and must not queue behind a hundred cameras that are switched off.
            doubtful = _missed > 0 && priority == CommandPriority.Background;
        }

        return _shared.AskAsync(operation, doubtful, priority, request, ct);
    }

    public void Dispose()
    {
        Video.Dispose();
        _round.Dispose();
    }
}

/// <summary>Why a camera does not work as it should. Each has a text that says what to do (<see cref="CamerasMessages"/>).</summary>
internal static class CameraProblems
{
    public const string Unreachable = "unreachable";
    public const string CertificateNotTrusted = "certificateNotTrusted";
    public const string PasswordRefused = "passwordRefused";
    public const string PasswordInClear = "passwordInClear";
    public const string OnvifFailed = "onvifFailed";
    public const string NoStream = "noStream";
    public const string ProfileMissing = "profileMissing";
    public const string StreamFailed = "streamFailed";
    public const string EventsFailed = "eventsFailed";

    public static IReadOnlyList<string> All { get; } =
        [Unreachable, CertificateNotTrusted, PasswordRefused, PasswordInClear, OnvifFailed, NoStream, ProfileMissing, StreamFailed, EventsFailed];

    /// <summary>The problem that a failed request shows.</summary>
    /// <param name="failure">Why it failed.</param>
    /// <param name="other">The problem when it is none of the user and the certificate.</param>
    public static string Of(CameraFailure failure, string other) => failure switch
    {
        CameraFailure.Refused => PasswordRefused,
        CameraFailure.ClearPasswordOnly => PasswordInClear,
        CameraFailure.Tls => CertificateNotTrusted,
        _ => other,
    };

    /// <summary>Whether the settings have to change; else the camera or the network.</summary>
    public static bool IsConfiguration(string problem) => problem is CertificateNotTrusted or PasswordRefused or PasswordInClear or ProfileMissing or NoStream;
}
