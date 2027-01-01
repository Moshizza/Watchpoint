using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Cameras;

/// <summary>What a topic of a camera is for us.</summary>
internal enum CameraSignal
{
    Motion,
    Input,
    Tamper,
}

/// <summary>
/// The events of one camera (spec C-RTSP §5.2): a subscription, and one request after the other that the camera answers when something
/// happens. These wait outside the gate: they would hold all its places.
/// </summary>
internal sealed class CameraEvents(CameraSession session, CameraSessions shared)
{
    /// <summary>How long the camera waits for something to happen.</summary>
    public static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(20);

    /// <summary>How often a camera is asked at most, whatever it answers.</summary>
    public static readonly TimeSpan Pace = TimeSpan.FromSeconds(1);

    /// <summary>The pace for a camera that does not wait but says at once that there is nothing.</summary>
    public static readonly TimeSpan SlowPace = TimeSpan.FromSeconds(5);

    /// <summary>The first wait after a failure, and while the camera is not ready. It doubles with each failure.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromSeconds(10);

    /// <summary>The longest wait after a failure.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);

    /// <summary>A state that is said again after this time is a new event: some cameras never say that a motion has ended.</summary>
    public static readonly TimeSpan NewAfter = TimeSpan.FromMinutes(1);

    /// <summary>How long ending the subscription may take.</summary>
    public static readonly TimeSpan EndWithin = TimeSpan.FromSeconds(5);

    /// <summary>How many topics, and how many sources of them, are kept in mind.</summary>
    public const int MaxKept = 64;

    private readonly Lock _lock = new();
    private readonly Dictionary<(CameraSignal Signal, string Origin), (bool Value, DateTimeOffset At)> _states = [];
    private readonly Dictionary<string, long> _topics = new(StringComparer.Ordinal);

    private DateTimeOffset Now => shared.Context.Time.GetUtcNow();

    /// <summary>Gets the topics the camera has used and how often, for the diagnostics.</summary>
    public IReadOnlyList<(string Topic, long Count, CameraSignal? Signal)> Topics
    {
        get
        {
            lock (_lock)
            {
                return [.. _topics.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (t.Key, t.Value, SignalOf(t.Key)))];
            }
        }
    }

    /// <summary>Gets a value indicating whether somebody tampers with the camera; <see langword="null"/> while it has not said.</summary>
    public bool? Tampered
    {
        get
        {
            lock (_lock)
            {
                var said = _states.Where(s => s.Key.Signal == CameraSignal.Tamper).Select(s => s.Value.Value).ToList();
                return said.Count == 0 ? null : said.Contains(true);
            }
        }
    }

    /// <summary>What a topic means, or <see langword="null"/>.</summary>
    public static CameraSignal? SignalOf(string topic) => topic switch
    {
        "VideoSource/MotionAlarm" or "RuleEngine/CellMotionDetector/Motion" or "RuleEngine/MotionRegionDetector/Motion" => CameraSignal.Motion,
        "Device/Trigger/DigitalInput" => CameraSignal.Input,
        _ when topic.StartsWith("VideoSource/GlobalSceneChange/", StringComparison.Ordinal) || topic.StartsWith("RuleEngine/TamperDetector/", StringComparison.Ordinal)
            || topic.StartsWith("Device/Tamper", StringComparison.Ordinal) => CameraSignal.Tamper,
        _ => null,
    };

    /// <summary>Follows the camera until the connection stops; then the subscription is ended.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                var wait = Again;
                try
                {
                    if (Service() is { } service)
                    {
                        await FollowAsync(service, () => failures = 0, ct).ConfigureAwait(false);
                    }
                }
                catch (CameraException ex)
                {
                    wait = TimeSpan.FromTicks(Math.Min(Again.Ticks << Math.Min(failures++, 10), LongestWait.Ticks));
                    if (failures == 2)
                    {
                        // Once is the restart of a camera: that the rounds see.
                        CamerasLog.EventsFailed(shared.Logger, session.Camera.Id, ex.Message);
                        session.EventsWork(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    CamerasLog.RoundFailed(shared.Logger, ex, session.Camera.Id);
                }

                await Task.Delay(wait, shared.Context.Time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>The events service, when the camera may be asked now.</summary>
    private EventsService? Service()
    {
        if (!Ready || session.Streams is not { Services: { } services })
        {
            return null;
        }

        return services.Events is { } address ? new EventsService(session.Client!, session.Address!, address) : throw new CameraException(CameraFailure.NotSupported, "events");
    }

    private bool Ready => session.Refusal is null && session.State is { Connectivity: not Connectivity.Offline } && shared.Context.Devices.TryGet(session.Key, out _);

    private async Task FollowAsync(EventsService service, Action works, CancellationToken ct)
    {
        var subscription = await session.AskAsync("onvif.subscribe", CommandPriority.Background, service.SubscribeAsync, ct).ConfigureAwait(false);
        var there = true;
        try
        {
            var renewAt = RenewAt(subscription);
            while (Ready)
            {
                if (Now >= renewAt)
                {
                    try
                    {
                        subscription = await session.AskAsync("onvif.renew", CommandPriority.Background, t => service.RenewAsync(subscription, t), ct).ConfigureAwait(false);
                        renewAt = RenewAt(subscription);
                    }
                    catch (CameraException ex) when (ex.Answered && ex.Failure != CameraFailure.Refused)
                    {
                        // Not every camera can: it gets a new one instead, which also says all states again.
                        var old = subscription;
                        subscription = await session.AskAsync("onvif.subscribe", CommandPriority.Background, service.SubscribeAsync, ct).ConfigureAwait(false);
                        renewAt = RenewAt(subscription);
                        await EndAsync(service, old).ConfigureAwait(false);
                    }
                }

                var start = shared.Context.Time.GetTimestamp();
                var wait = subscription.Lasts / 4 < LongPoll ? subscription.Lasts / 4 : LongPoll;
                var good = false;
                IReadOnlyList<CameraMessage> messages;
                try
                {
                    messages = await service.PullAsync(subscription, wait, shared.Settings.RequestTimeout, ct).ConfigureAwait(false);
                    good = true;
                }
                finally
                {
                    shared.Context.Metrics.CountRequest("onvif.pull", good, shared.Context.Time.GetElapsedTime(start));
                }

                works();
                session.EventsWork(true);
                foreach (var message in messages)
                {
                    Take(message);
                }

                var took = shared.Context.Time.GetElapsedTime(start);
                if (took < Pace)
                {
                    await Task.Delay((messages.Count == 0 ? SlowPace : Pace) - took, shared.Context.Time, ct).ConfigureAwait(false);
                }
            }
        }
        catch (CameraException ex) when (!ex.Answered)
        {
            there = false;
            throw;
        }
        finally
        {
            if (there)
            {
                await EndAsync(service, subscription).ConfigureAwait(false);
            }
        }
    }

    private DateTimeOffset RenewAt(EventSubscription subscription) => Now + (subscription.Lasts * 0.8) - (subscription.Lasts / 4 < LongPoll ? subscription.Lasts / 4 : LongPoll);

    private async Task EndAsync(EventsService service, EventSubscription subscription)
    {
        // Not with the token of the connection: that one is cancelled when it stops.
        using var limit = new CancellationTokenSource(EndWithin, shared.Context.Time);
        try
        {
            await session.AskAsync("onvif.unsubscribe", CommandPriority.Background, async token =>
            {
                await service.UnsubscribeAsync(subscription, token).ConfigureAwait(false);
                return true;
            }, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CameraException or OperationCanceledException or ObjectDisposedException)
        {
            // It ends by itself (EventsService.Term).
        }
    }

    /// <summary>Takes a message of the camera.</summary>
    internal void Take(CameraMessage message)
    {
        var signal = SignalOf(message.Topic);
        bool? changed = null;
        lock (_lock)
        {
            if (_topics.Count < MaxKept || _topics.ContainsKey(message.Topic))
            {
                _topics[message.Topic] = _topics.GetValueOrDefault(message.Topic) + 1;
            }

            if (signal is not { } which || message.Value is not { } value)
            {
                return;
            }

            var key = (which, message.Origin);
            var known = _states.TryGetValue(key, out var before);
            if (!known && _states.Count >= MaxKept)
            {
                return;
            }

            _states[key] = (value, Now);
            if (known ? before.Value != value || (value && Now - before.At >= NewAfter) : value)
            {
                changed = value;
            }
        }

        if (signal == CameraSignal.Tamper)
        {
            session.HasTamper();
            session.ReportTamper();
        }

        if (changed is { } active)
        {
            var path = (signal, active) switch
            {
                (CameraSignal.Motion, true) => "video.motion",
                (CameraSignal.Motion, false) => "video.motionEnded",
                (CameraSignal.Input, true) => "video.inputActivated",
                (CameraSignal.Input, false) => "video.inputRestored",
                (_, true) => "tamper.tamper",
                _ => "tamper.tamperRestored",
            };
            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
            if (signal != CameraSignal.Tamper)
            {
                // The title of the event names it, so it is always there.
                payload[signal == CameraSignal.Input ? "input" : "source"] = WpValue.String(message.Source ?? "–");
            }

            shared.Context.Sink.ReportEvent(session.Key, path, payload, TimeOf(message));
        }
    }

    /// <summary>When it was, by our clock. A camera that says another day has not said when.</summary>
    private DateTimeOffset? TimeOf(CameraMessage message) =>
        message.At - session.Client!.ClockOffset is { } at && (Now - at).Duration() < TimeSpan.FromMinutes(5) ? at : null;
}
